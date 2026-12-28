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
        ObjectInfo? info = null;
        var nodes = file.ObjectInfoDic != null
            && file.ObjectInfoDic.TryGetValue(asset.m_PathID, out info)
            ? TryReadNodes(info, ClassIDType.TerrainData)
            : null;
        if (nodes == null)
        {
            if (asset is not TerrainData strippedTerrainData)
            {
                throw new NotSupportedException($"The {ClassIDType.TerrainData} asset has no serialized field layout.");
            }
            return PrepareFromDecodedTerrainData(strippedTerrainData, pass, values, textures, resolveObject, resolveTexture, token, out vectorArrays);
        }
        var next = TypeTreeHelper.GetNextSiblingTable(nodes);
        using var source = file.reader.Clone();
        var reader = new ObjectReader(source, file, info!);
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
                ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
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
            ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
        values["_Control_ST"] = new(1, 1, 0, 0);
        if (holesMask != null && resolution >= 2)
        {
            int holesSide = resolution - 1;
            if ((long)holesSide * holesSide <= holesMask.Length)
            {
                var holePixels = new byte[checked(holesSide * holesSide * 4)];
                for (int h = 0; h < holesSide * holesSide; h++)
                {
                    byte v = holesMask[h] != 0 ? (byte)255 : (byte)0;
                    int o = h * 4;
                    holePixels[o] = v;
                    holePixels[o + 1] = v;
                    holePixels[o + 2] = v;
                    holePixels[o + 3] = 255;
                }
                textures["_TerrainHolesTexture"] = new ShaderPreviewTexture(
                    holesSide, holesSide, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, holePixels, 0, 1, 1, 0)
                {
                    AssetCacheKey = $"__terrain_preview_holes:{file.fileName}:{asset.m_PathID}"
                };
                values["_TerrainHolesTexture_TexelSize"] = new(1f / holesSide, 1f / holesSide, holesSide, holesSide);
            }
        }
        int normalMaps = 0;
        int maskMaps = 0;
        var hasNormalBySlot = new bool[layerCount];
        var hasMaskBySlot = new bool[layerCount];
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
                float specR = 0f, specG = 0f, specB = 0f;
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
                            specR = ReadFinite(reader);
                            specG = ReadFinite(reader);
                            specB = ReadFinite(reader);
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
                values[$"_Specular{slot}"] = new(specR, specG, specB, 1f);
                values[$"_DiffuseRemapOffset{slot}"] = NumericsVector4.Zero;
                values[$"_DiffuseRemapScale{slot}"] = NumericsVector4.One;
                values[$"_MaskMapRemapOffset{slot}"] = NumericsVector4.Zero;
                values[$"_MaskMapRemapScale{slot}"] = NumericsVector4.One;
                values[$"_Splat{slot}_ST"] = new(width / tileWidth, length / tileLength, offsetX / tileWidth, offsetY / tileLength);
                textures.Add($"_Splat{slot}", ShaderPreviewService.ReadTexture(resolveTexture(file, diffuse),
                    ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
                if (mesh && !normal.IsNull)
                {
                    values[$"_NormalScale{slot}"] = new(1f);
                    textures.Add($"_Normal{slot}", ShaderPreviewService.ReadTexture(resolveTexture(file, normal),
                        ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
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
                ObjectInfo? layerInfo = null;
                var layerNodes = layerFile.ObjectInfoDic != null
                    && layerFile.ObjectInfoDic.TryGetValue(layer.m_PathID, out layerInfo)
                    ? TryReadNodes(layerInfo, ClassIDType.TerrainLayer)
                    : null;
                PPtr<Texture> diffuse;
                PPtr<Texture> normal;
                PPtr<Texture> mask;
                float tileWidth, tileLength, offsetX, offsetY;
                NumericsVector4 specular;
                float metallicValue, smoothnessValue, normalScale;
                NumericsVector4 diffuseMin, diffuseMax, maskMin, maskMax;
                bool smoothnessFromAlpha;
                if (layerNodes == null)
                {
                    if (layer is not TerrainLayer strippedLayer)
                    {
                        throw new NotSupportedException($"The {ClassIDType.TerrainLayer} asset has no serialized field layout.");
                    }
                    diffuse = ToBaseTexturePtr(layerFile, strippedLayer.m_DiffuseTexture);
                    normal = ToBaseTexturePtr(layerFile, strippedLayer.m_NormalMapTexture);
                    mask = ToBaseTexturePtr(layerFile, strippedLayer.m_MaskMapTexture);
                    tileWidth = RequireFinite(strippedLayer.m_TileSize.X);
                    tileLength = RequireFinite(strippedLayer.m_TileSize.Y);
                    offsetX = RequireFinite(strippedLayer.m_TileOffset.X);
                    offsetY = RequireFinite(strippedLayer.m_TileOffset.Y);
                    if (tileWidth <= 0 || tileLength <= 0)
                    {
                        throw new InvalidDataException("A terrain layer has a non-positive tile size.");
                    }
                    specular = new NumericsVector4(
                        RequireFinite(strippedLayer.m_Specular.R),
                        RequireFinite(strippedLayer.m_Specular.G),
                        RequireFinite(strippedLayer.m_Specular.B),
                        RequireFinite(strippedLayer.m_Specular.A));
                    metallicValue = RequireFinite(strippedLayer.m_Metallic);
                    smoothnessValue = RequireFinite(strippedLayer.m_Smoothness);
                    normalScale = RequireFinite(strippedLayer.m_NormalScale);
                    diffuseMin = ToFiniteVector4(strippedLayer.m_DiffuseRemapMin);
                    diffuseMax = ToFiniteVector4(strippedLayer.m_DiffuseRemapMax);
                    maskMin = ToFiniteVector4(strippedLayer.m_MaskMapRemapMin);
                    maskMax = ToFiniteVector4(strippedLayer.m_MaskMapRemapMax);
                    smoothnessFromAlpha = strippedLayer.m_SmoothnessFromDiffuseAlpha;
                }
                else
                {
                    var layerNext = TypeTreeHelper.GetNextSiblingTable(layerNodes);
                    using var layerStream = layerFile.reader.Clone();
                    var layerReader = new ObjectReader(layerStream, layerFile, layerInfo!);
                    layerReader.Reset();
                    int diffuseField = SeekField(layerReader, layerNodes, layerNext, 0, 1, "m_DiffuseTexture");
                    diffuse = new PPtr<Texture>(layerReader);
                    int normalField = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[diffuseField], "m_NormalMapTexture");
                    normal = new PPtr<Texture>(layerReader);
                    int searchCursor = layerNext[normalField];
                    mask = new(0, 0, layerFile);
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_MaskMapTexture", out int maskField))
                    {
                        mask = new PPtr<Texture>(layerReader);
                        searchCursor = layerNext[maskField];
                    }
                    int tileSizeField = SeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_TileSize");
                    tileWidth = ReadFinite(layerReader);
                    tileLength = ReadFinite(layerReader);
                    int tileOffsetField = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[tileSizeField], "m_TileOffset");
                    offsetX = ReadFinite(layerReader);
                    offsetY = ReadFinite(layerReader);
                    if (tileWidth <= 0 || tileLength <= 0)
                    {
                        throw new InvalidDataException("A terrain layer has a non-positive tile size.");
                    }
                    searchCursor = layerNext[tileOffsetField];
                    specular = new(0f, 0f, 0f, 1f);
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_Specular", out int specField))
                    {
                        specular = new NumericsVector4(ReadFinite(layerReader), ReadFinite(layerReader), ReadFinite(layerReader), ReadFinite(layerReader));
                        searchCursor = layerNext[specField];
                    }
                    int metallicField = SeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_Metallic");
                    metallicValue = ReadFinite(layerReader);
                    int smoothnessField = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[metallicField], "m_Smoothness");
                    smoothnessValue = ReadFinite(layerReader);
                    searchCursor = layerNext[smoothnessField];

                    normalScale = 1f;
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_NormalScale", out int nScaleField))
                    {
                        normalScale = ReadFinite(layerReader);
                        searchCursor = layerNext[nScaleField];
                    }
                    diffuseMin = NumericsVector4.Zero;
                    diffuseMax = NumericsVector4.One;
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_DiffuseRemapMin", out int dMinField))
                    {
                        diffuseMin = ReadVector4(layerReader);
                        searchCursor = layerNext[dMinField];
                    }
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_DiffuseRemapMax", out int dMaxField))
                    {
                        diffuseMax = ReadVector4(layerReader);
                        searchCursor = layerNext[dMaxField];
                    }
                    maskMin = NumericsVector4.Zero;
                    maskMax = NumericsVector4.One;
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_MaskMapRemapMin", out int mMinField))
                    {
                        maskMin = ReadVector4(layerReader);
                        searchCursor = layerNext[mMinField];
                    }
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_MaskMapRemapMax", out int mMaxField))
                    {
                        maskMax = ReadVector4(layerReader);
                        searchCursor = layerNext[mMaxField];
                    }
                    smoothnessFromAlpha = false;
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_SmoothnessFromDiffuseAlpha", out _))
                    {
                        smoothnessFromAlpha = layerReader.ReadBoolean();
                    }
                }

                values[$"_Metallic{i}"] = new(metallicValue);
                values[$"_Smoothness{i}"] = new(smoothnessValue);
                values[$"_Specular{i}"] = specular;
                values[$"_DiffuseRemapOffset{i}"] = diffuseMin;
                values[$"_DiffuseRemapScale{i}"] = diffuseMax - diffuseMin;
                values[$"_MaskMapRemapOffset{i}"] = maskMin;
                values[$"_MaskMapRemapScale{i}"] = maskMax - maskMin;
                values[$"_SmoothnessFromDiffuseAlpha{i}"] = new(smoothnessFromAlpha ? 1f : 0f);
                values[$"_Splat{i}_ST"] = new(width / tileWidth, length / tileLength, offsetX / tileWidth, offsetY / tileLength);
                textures.Add($"_Splat{i}", ShaderPreviewService.ReadTexture(resolveTexture(layerFile, diffuse),
                    ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
                if (mesh && !normal.IsNull)
                {
                    values[$"_NormalScale{i}"] = new(normalScale);
                    textures.Add($"_Normal{i}", ShaderPreviewService.ReadTexture(resolveTexture(layerFile, normal),
                        ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
                    hasNormalBySlot[i] = true;
                    normalMaps++;
                }
                if (!mask.IsNull)
                {
                    textures.Add($"_Mask{i}", ShaderPreviewService.ReadTexture(resolveTexture(layerFile, mask),
                        ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
                    values[$"_LayerHasMask{i}"] = NumericsVector4.One;
                    hasMaskBySlot[i] = true;
                    maskMaps++;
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
        var inactiveLayer = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[4], 1, 0, 1, 0);
        if (maskMaps > 0 && maskMaps != layerCount)
        {
            for (int i = 0; i < layerCount; i++)
            {
                if (!hasMaskBySlot[i])
                {
                    values[$"_LayerHasMask{i}"] = NumericsVector4.Zero;
                    textures[$"_Mask{i}"] = inactiveLayer;
                }
            }
        }
        // Shader variants always bind a group of four slots. Absent layers have zero control-map weight.
        for (int i = layerCount; i < LayersPerPass; i++)
        {
            values[$"_Metallic{i}"] = NumericsVector4.Zero;
            values[$"_Smoothness{i}"] = NumericsVector4.Zero;
            values[$"_Specular{i}"] = NumericsVector4.Zero;
            values[$"_SmoothnessFromDiffuseAlpha{i}"] = NumericsVector4.Zero;
            values[$"_DiffuseRemapOffset{i}"] = NumericsVector4.Zero;
            values[$"_DiffuseRemapScale{i}"] = NumericsVector4.Zero;
            values[$"_MaskMapRemapOffset{i}"] = NumericsVector4.Zero;
            values[$"_MaskMapRemapScale{i}"] = NumericsVector4.Zero;
            values[$"_Splat{i}_ST"] = new(1, 1, 0, 0);
            textures.Add($"_Splat{i}", inactiveLayer);
            if (normalMaps > 0)
            {
                values[$"_NormalScale{i}"] = NumericsVector4.Zero;
                textures.Add($"_Normal{i}", flatNormal);
            }
            if (maskMaps > 0)
            {
                values[$"_LayerHasMask{i}"] = NumericsVector4.Zero;
                textures.Add($"_Mask{i}", inactiveLayer);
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

                    // Unity left-handed CW winding facing +Y along diagonal 00-11.
                    indicesList.Add((uint)vertex);
                    indicesList.Add((uint)(vertex + stride));
                    indicesList.Add((uint)(vertex + stride + 1));
                    indicesList.Add((uint)vertex);
                    indicesList.Add((uint)(vertex + stride + 1));
                    indicesList.Add((uint)(vertex + 1));
                }
            }
        }
        return new TerrainPreviewMesh(positions, normals, uvs, indicesList.ToArray());

        float Height(int x, int y) => (ushort)heights[y * resolution + x] * heightScale;
    }

    private static TerrainPreviewMesh? PrepareFromDecodedTerrainData(
        TerrainData td,
        TerrainPreviewPass pass,
        IDictionary<string, NumericsVector4> values,
        IDictionary<string, ShaderPreviewTexture> textures,
        Func<SerializedFile, PPtr<AssetStudio.Object>, AssetStudio.Object> resolveObject,
        Func<SerializedFile, PPtr<Texture>, Texture> resolveTexture,
        CancellationToken token,
        out IReadOnlyDictionary<string, NumericsVector4[]>? vectorArrays)
    {
        vectorArrays = null;
        var file = td.assetsFile;
        var splatDb = td.m_SplatDatabase;
        var heightmap = td.m_Heightmap;

        bool useLegacySplats = splatDb.m_TerrainLayers.Count == 0 && splatDb.m_Splats.Count > 0;
        int totalLayerCount = useLegacySplats ? splatDb.m_Splats.Count : splatDb.m_TerrainLayers.Count;
        int layerStart = pass == TerrainPreviewPass.AdditionalLayers ? LayersPerPass : 0;
        int layerCount = Math.Min(LayersPerPass, totalLayerCount - layerStart);
        bool heightBlit = pass is TerrainPreviewPass.Normalmap or TerrainPreviewPass.HeightCopy;
        if (!heightBlit && (layerCount <= 0 || splatDb.m_AlphaTextures.Count <= layerStart / LayersPerPass))
        {
            throw new NotSupportedException($"The terrain has no layer group for its {pass} pass.");
        }
        if (pass == TerrainPreviewPass.LayerChannel)
        {
            values["_LayerMask"] = new(1, 0, 0, 0);
            textures.Add(MainTexture, ShaderPreviewService.ReadTexture(
                resolveTexture(file, ToBaseTexturePtr(file, splatDb.m_AlphaTextures[0])),
                ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
            return null;
        }

        var heights = heightmap.m_Heights;
        int sampleCount = heights.Length;
        if (sampleCount < 4)
        {
            throw new InvalidDataException("The terrain has an invalid height array.");
        }
        int resolution = heightmap.EffectiveWidth;
        if (resolution < 2 || resolution != heightmap.EffectiveHeight || (long)resolution * resolution != sampleCount)
        {
            throw new InvalidDataException("The terrain heightmap resolution or scale is invalid.");
        }
        var scale = new NumericsVector3(
            RequireFinite(heightmap.m_Scale.X),
            RequireFinite(heightmap.m_Scale.Y),
            RequireFinite(heightmap.m_Scale.Z));
        if (scale.X <= 0 || scale.Y <= 0 || scale.Z <= 0)
        {
            throw new InvalidDataException("The terrain heightmap resolution or scale is invalid.");
        }

        if (heightBlit)
        {
            if (pass == TerrainPreviewPass.Normalmap)
            {
                var offsets = new NumericsVector4[9];
                Array.Fill(offsets, new NumericsVector4((65535f / MaxHeight) * scale.Y, 0, 0, 0));
                vectorArrays = new Dictionary<string, NumericsVector4[]> { ["_TerrainTilesScaleOffsets"] = offsets };
                values["_TerrainNormalmapGenSize"] = new(1f / resolution, 1f / resolution, 1f / scale.X, 1f / scale.Z);
            }
            else
            {
                values["_Height_Scale"] = NumericsVector4.One;
                values["_Height_Offset"] = NumericsVector4.Zero;
            }
            textures.Add(MainTexture, new ShaderPreviewTexture(resolution, resolution, 1, PreviewTextureFormat.R16Unorm, sizeof(short),
                false, MemoryMarshal.AsBytes(heights.AsSpan()).ToArray(), 0, 1, 1, 0));
            return null;
        }

        bool mesh = pass is TerrainPreviewPass.Surface or TerrainPreviewPass.AdditionalLayers;
        byte[]? holesMask = mesh && heightmap.m_Holes.Length > 0 ? heightmap.m_Holes : null;
        float width = (resolution - 1) * scale.X, length = (resolution - 1) * scale.Z;
        textures.Add("_Control", ShaderPreviewService.ReadTexture(
            resolveTexture(file, ToBaseTexturePtr(file, splatDb.m_AlphaTextures[layerStart / LayersPerPass])),
            ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
        values["_Control_ST"] = new(1, 1, 0, 0);
        if (holesMask != null && resolution >= 2)
        {
            int holesSide = resolution - 1;
            if ((long)holesSide * holesSide <= holesMask.Length)
            {
                var holePixels = new byte[checked(holesSide * holesSide * 4)];
                for (int h = 0; h < holesSide * holesSide; h++)
                {
                    byte v = holesMask[h] != 0 ? (byte)255 : (byte)0;
                    int o = h * 4;
                    holePixels[o] = v;
                    holePixels[o + 1] = v;
                    holePixels[o + 2] = v;
                    holePixels[o + 3] = 255;
                }
                textures["_TerrainHolesTexture"] = new ShaderPreviewTexture(
                    holesSide, holesSide, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, holePixels, 0, 1, 1, 0)
                {
                    AssetCacheKey = $"__terrain_preview_holes:{file.fileName}:{td.m_PathID}"
                };
                values["_TerrainHolesTexture_TexelSize"] = new(1f / holesSide, 1f / holesSide, holesSide, holesSide);
            }
        }

        int normalMaps = 0;
        int maskMaps = 0;
        var hasNormalBySlot = new bool[layerCount];
        var hasMaskBySlot = new bool[layerCount];

        if (useLegacySplats)
        {
            for (int slot = 0; slot < layerCount; slot++)
            {
                token.ThrowIfCancellationRequested();
                var splat = splatDb.m_Splats[layerStart + slot];
                float tileWidth = RequireFinite(splat.tileSize.X);
                float tileLength = RequireFinite(splat.tileSize.Y);
                float offsetX = RequireFinite(splat.tileOffset.X);
                float offsetY = RequireFinite(splat.tileOffset.Y);
                if (tileWidth <= 0 || tileLength <= 0)
                {
                    throw new InvalidDataException("A terrain layer has a non-positive tile size.");
                }
                values[$"_Metallic{slot}"] = new(RequireFinite(splat.specularMetallic.W));
                values[$"_Smoothness{slot}"] = new(RequireFinite(splat.smoothness));
                values[$"_Specular{slot}"] = new(
                    RequireFinite(splat.specularMetallic.X),
                    RequireFinite(splat.specularMetallic.Y),
                    RequireFinite(splat.specularMetallic.Z),
                    1f);
                values[$"_DiffuseRemapOffset{slot}"] = NumericsVector4.Zero;
                values[$"_DiffuseRemapScale{slot}"] = NumericsVector4.One;
                values[$"_MaskMapRemapOffset{slot}"] = NumericsVector4.Zero;
                values[$"_MaskMapRemapScale{slot}"] = NumericsVector4.One;
                values[$"_Splat{slot}_ST"] = new(width / tileWidth, length / tileLength, offsetX / tileWidth, offsetY / tileLength);
                textures.Add($"_Splat{slot}", ShaderPreviewService.ReadTexture(
                    resolveTexture(file, ToBaseTexturePtr(file, splat.texture)),
                    ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
                var normalPtr = ToBaseTexturePtr(file, splat.normalMap);
                if (mesh && !normalPtr.IsNull)
                {
                    values[$"_NormalScale{slot}"] = new(1f);
                    textures.Add($"_Normal{slot}", ShaderPreviewService.ReadTexture(resolveTexture(file, normalPtr),
                        ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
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
                var layerPtr = splatDb.m_TerrainLayers[layerStart + i];
                var layer = resolveObject(file, new PPtr<AssetStudio.Object>(layerPtr.m_FileID, layerPtr.m_PathID, file));
                var layerFile = layer.assetsFile;
                ObjectInfo? layerInfo = null;
                var layerNodes = layerFile.ObjectInfoDic != null
                    && layerFile.ObjectInfoDic.TryGetValue(layer.m_PathID, out layerInfo)
                    ? TryReadNodes(layerInfo, ClassIDType.TerrainLayer)
                    : null;

                PPtr<Texture> diffuse, normal, mask;
                float tileWidth, tileLength, offsetX, offsetY, metallicValue, smoothnessValue, normalScale;
                NumericsVector4 specular, diffuseMin, diffuseMax, maskMin, maskMax;
                bool smoothnessFromAlpha;

                if (layerNodes == null)
                {
                    if (layer is not TerrainLayer strippedLayer)
                    {
                        throw new NotSupportedException($"The {ClassIDType.TerrainLayer} asset has no serialized field layout.");
                    }
                    diffuse = ToBaseTexturePtr(layerFile, strippedLayer.m_DiffuseTexture);
                    normal = ToBaseTexturePtr(layerFile, strippedLayer.m_NormalMapTexture);
                    mask = ToBaseTexturePtr(layerFile, strippedLayer.m_MaskMapTexture);
                    tileWidth = RequireFinite(strippedLayer.m_TileSize.X);
                    tileLength = RequireFinite(strippedLayer.m_TileSize.Y);
                    offsetX = RequireFinite(strippedLayer.m_TileOffset.X);
                    offsetY = RequireFinite(strippedLayer.m_TileOffset.Y);
                    if (tileWidth <= 0 || tileLength <= 0)
                    {
                        throw new InvalidDataException("A terrain layer has a non-positive tile size.");
                    }
                    specular = new NumericsVector4(
                        RequireFinite(strippedLayer.m_Specular.R),
                        RequireFinite(strippedLayer.m_Specular.G),
                        RequireFinite(strippedLayer.m_Specular.B),
                        RequireFinite(strippedLayer.m_Specular.A));
                    metallicValue = RequireFinite(strippedLayer.m_Metallic);
                    smoothnessValue = RequireFinite(strippedLayer.m_Smoothness);
                    normalScale = RequireFinite(strippedLayer.m_NormalScale);
                    diffuseMin = ToFiniteVector4(strippedLayer.m_DiffuseRemapMin);
                    diffuseMax = ToFiniteVector4(strippedLayer.m_DiffuseRemapMax);
                    maskMin = ToFiniteVector4(strippedLayer.m_MaskMapRemapMin);
                    maskMax = ToFiniteVector4(strippedLayer.m_MaskMapRemapMax);
                    smoothnessFromAlpha = strippedLayer.m_SmoothnessFromDiffuseAlpha;
                }
                else
                {
                    var layerNext = TypeTreeHelper.GetNextSiblingTable(layerNodes);
                    using var layerStream = layerFile.reader.Clone();
                    var layerReader = new ObjectReader(layerStream, layerFile, layerInfo!);
                    layerReader.Reset();
                    int diffuseField = SeekField(layerReader, layerNodes, layerNext, 0, 1, "m_DiffuseTexture");
                    diffuse = new PPtr<Texture>(layerReader);
                    int normalField = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[diffuseField], "m_NormalMapTexture");
                    normal = new PPtr<Texture>(layerReader);
                    int searchCursor = layerNext[normalField];
                    mask = new(0, 0, layerFile);
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_MaskMapTexture", out int maskField))
                    {
                        mask = new PPtr<Texture>(layerReader);
                        searchCursor = layerNext[maskField];
                    }
                    int tileSizeField = SeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_TileSize");
                    tileWidth = ReadFinite(layerReader);
                    tileLength = ReadFinite(layerReader);
                    int tileOffsetField = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[tileSizeField], "m_TileOffset");
                    offsetX = ReadFinite(layerReader);
                    offsetY = ReadFinite(layerReader);
                    if (tileWidth <= 0 || tileLength <= 0)
                    {
                        throw new InvalidDataException("A terrain layer has a non-positive tile size.");
                    }
                    searchCursor = layerNext[tileOffsetField];
                    specular = new(0f, 0f, 0f, 1f);
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_Specular", out int specField))
                    {
                        specular = new NumericsVector4(ReadFinite(layerReader), ReadFinite(layerReader), ReadFinite(layerReader), ReadFinite(layerReader));
                        searchCursor = layerNext[specField];
                    }
                    int metallicField = SeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_Metallic");
                    metallicValue = ReadFinite(layerReader);
                    int smoothnessField = SeekField(layerReader, layerNodes, layerNext, 0, layerNext[metallicField], "m_Smoothness");
                    smoothnessValue = ReadFinite(layerReader);
                    searchCursor = layerNext[smoothnessField];

                    normalScale = 1f;
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_NormalScale", out int nScaleField))
                    {
                        normalScale = ReadFinite(layerReader);
                        searchCursor = layerNext[nScaleField];
                    }
                    diffuseMin = NumericsVector4.Zero;
                    diffuseMax = NumericsVector4.One;
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_DiffuseRemapMin", out int dMinField))
                    {
                        diffuseMin = ReadVector4(layerReader);
                        searchCursor = layerNext[dMinField];
                    }
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_DiffuseRemapMax", out int dMaxField))
                    {
                        diffuseMax = ReadVector4(layerReader);
                        searchCursor = layerNext[dMaxField];
                    }
                    maskMin = NumericsVector4.Zero;
                    maskMax = NumericsVector4.One;
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_MaskMapRemapMin", out int mMinField))
                    {
                        maskMin = ReadVector4(layerReader);
                        searchCursor = layerNext[mMinField];
                    }
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_MaskMapRemapMax", out int mMaxField))
                    {
                        maskMax = ReadVector4(layerReader);
                        searchCursor = layerNext[mMaxField];
                    }
                    smoothnessFromAlpha = false;
                    if (TrySeekField(layerReader, layerNodes, layerNext, 0, searchCursor, "m_SmoothnessFromDiffuseAlpha", out _))
                    {
                        smoothnessFromAlpha = layerReader.ReadBoolean();
                    }
                }

                values[$"_Metallic{i}"] = new(metallicValue);
                values[$"_Smoothness{i}"] = new(smoothnessValue);
                values[$"_Specular{i}"] = specular;
                values[$"_DiffuseRemapOffset{i}"] = diffuseMin;
                values[$"_DiffuseRemapScale{i}"] = diffuseMax - diffuseMin;
                values[$"_MaskMapRemapOffset{i}"] = maskMin;
                values[$"_MaskMapRemapScale{i}"] = maskMax - maskMin;
                values[$"_SmoothnessFromDiffuseAlpha{i}"] = new(smoothnessFromAlpha ? 1f : 0f);
                values[$"_Splat{i}_ST"] = new(width / tileWidth, length / tileLength, offsetX / tileWidth, offsetY / tileLength);
                textures.Add($"_Splat{i}", ShaderPreviewService.ReadTexture(resolveTexture(layerFile, diffuse),
                    ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
                if (mesh && !normal.IsNull)
                {
                    values[$"_NormalScale{i}"] = new(normalScale);
                    textures.Add($"_Normal{i}", ShaderPreviewService.ReadTexture(resolveTexture(layerFile, normal),
                        ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
                    hasNormalBySlot[i] = true;
                    normalMaps++;
                }
                if (!mask.IsNull)
                {
                    textures.Add($"_Mask{i}", ShaderPreviewService.ReadTexture(resolveTexture(layerFile, mask),
                        ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false));
                    values[$"_LayerHasMask{i}"] = NumericsVector4.One;
                    hasMaskBySlot[i] = true;
                    maskMaps++;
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
        var inactiveLayer = new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[4], 1, 0, 1, 0);
        if (maskMaps > 0 && maskMaps != layerCount)
        {
            for (int i = 0; i < layerCount; i++)
            {
                if (!hasMaskBySlot[i])
                {
                    values[$"_LayerHasMask{i}"] = NumericsVector4.Zero;
                    textures[$"_Mask{i}"] = inactiveLayer;
                }
            }
        }
        for (int i = layerCount; i < LayersPerPass; i++)
        {
            values[$"_Metallic{i}"] = NumericsVector4.Zero;
            values[$"_Smoothness{i}"] = NumericsVector4.Zero;
            values[$"_Specular{i}"] = NumericsVector4.Zero;
            values[$"_SmoothnessFromDiffuseAlpha{i}"] = NumericsVector4.Zero;
            values[$"_DiffuseRemapOffset{i}"] = NumericsVector4.Zero;
            values[$"_DiffuseRemapScale{i}"] = NumericsVector4.Zero;
            values[$"_MaskMapRemapOffset{i}"] = NumericsVector4.Zero;
            values[$"_MaskMapRemapScale{i}"] = NumericsVector4.Zero;
            values[$"_Splat{i}_ST"] = new(1, 1, 0, 0);
            textures.Add($"_Splat{i}", inactiveLayer);
            if (normalMaps > 0)
            {
                values[$"_NormalScale{i}"] = NumericsVector4.Zero;
                textures.Add($"_Normal{i}", flatNormal);
            }
            if (maskMaps > 0)
            {
                values[$"_LayerHasMask{i}"] = NumericsVector4.Zero;
                textures.Add($"_Mask{i}", inactiveLayer);
            }
        }
        return mesh ? CreateMesh(heights, resolution, scale, holesMask, token) : null;
    }

    private static List<TypeTreeNode>? TryReadNodes(ObjectInfo info, ClassIDType type) =>
        info.classID == (int)type && info.serializedType?.m_Type?.m_Nodes is { Count: > 1 } nodes ? nodes : null;

    private static PPtr<Texture> ToBaseTexturePtr(SerializedFile file, PPtr<Texture2D>? ptr) =>
        ptr != null ? new PPtr<Texture>(ptr.m_FileID, ptr.m_PathID, file) : new PPtr<Texture>(0, 0, file);

    private static float RequireFinite(float value) =>
        float.IsFinite(value) ? value : throw new InvalidDataException("The terrain has a non-finite setting.");

    private static NumericsVector4 ToFiniteVector4(Vector4 v) =>
        new(RequireFinite(v.X), RequireFinite(v.Y), RequireFinite(v.Z), RequireFinite(v.W));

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

    private static NumericsVector4 ReadVector4(ObjectReader reader) =>
        new(ReadFinite(reader), ReadFinite(reader), ReadFinite(reader), ReadFinite(reader));
}
