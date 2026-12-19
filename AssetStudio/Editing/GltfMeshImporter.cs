#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AssetStudio.Editing;

public sealed record SubMeshReplacementSpec(
    uint FirstIndex,
    uint IndexCount,
    uint FirstVertex,
    uint VertexCount,
    Vector3 LocalAabbCenter,
    Vector3 LocalAabbExtent);

public sealed record BlendShapeReplacementSpec(
    string Name, float[]? Positions, float[]? Normals, float[]? Tangents);

public sealed class MeshReplacementSpec
{
    public string Name { get; init; } = string.Empty;
    public int VertexCount { get; init; }
    public float[] Positions { get; init; } = Array.Empty<float>();
    public float[]? Normals { get; init; }
    public float[]? Tangents { get; init; }
    public float[]? Colors { get; init; }
    public float[]? UV0 { get; init; }
    public float[]? UV1 { get; init; }
    public float[]? UV2 { get; init; }
    public float[]? UV3 { get; init; }
    public float[]? UV4 { get; init; }
    public float[]? UV5 { get; init; }
    public float[]? UV6 { get; init; }
    public float[]? UV7 { get; init; }

    public float[]? GetUV(int channel) => channel switch
    {
        0 => UV0, 1 => UV1, 2 => UV2, 3 => UV3,
        4 => UV4, 5 => UV5, 6 => UV6, 7 => UV7,
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };

    public BlendShapeReplacementSpec[] BlendShapes { get; init; } = [];
    public Matrix4x4[] BindPoses { get; init; } = [];
    public string[] BonePaths { get; init; } = [];
    public string? RootBonePath { get; init; }
    public int InfluencesPerVertex { get; init; } = 4;
    public float[]? BoneWeights { get; init; }
    public uint[]? BoneIndices { get; init; }
    public uint[] Indices { get; init; } = Array.Empty<uint>();
    public SubMeshReplacementSpec[] SubMeshes { get; init; } = Array.Empty<SubMeshReplacementSpec>();
    public Vector3 LocalAabbCenter { get; init; }
    public Vector3 LocalAabbExtent { get; init; }
    public bool? WriteToStreamedResS { get; init; }
    public string? ResSFileName { get; init; }

    public bool Use32BitIndices => VertexCount > ushort.MaxValue;
}

/// <summary>
/// Pure-C# glTF 2.0 (.glb / .gltf) mesh importer converting right-handed glTF geometry back into
/// Unity left-handed space (<c>(-x, y, z)</c>, flipped UV <c>(u, 1-v)</c>, reversed triangle winding)
/// so exported .glb meshes edited in Blender or other DCC tools round-trip accurately back into Unity Mesh assets.
/// </summary>
public static partial class GltfMeshImporter
{
    private const uint GlbMagic = 0x46546C67u;        // "glTF"
    private const uint GlbVersion2 = 2u;
    private const uint GlbChunkJson = 0x4E4F534Au;    // "JSON"
    private const uint GlbChunkBin = 0x004E4942u;     // "BIN\0"

    private const int ComponentByte = 5120;
    private const int ComponentUnsignedByte = 5121;
    private const int ComponentShort = 5122;
    private const int ComponentUnsignedShort = 5123;
    private const int ComponentUnsignedInt = 5125;
    private const int ComponentFloat = 5126;

    public static MeshReplacementSpec LoadFromFile(
        string gltfOrGlbPath,
        int meshIndex = 0,
        bool mergeAllMeshes = false,
        bool? writeToStreamedResS = null,
        string? resSFileName = null)
    {
        if (string.IsNullOrWhiteSpace(gltfOrGlbPath))
        {
            throw new ArgumentException("glTF/GLB path is required.", nameof(gltfOrGlbPath));
        }

        string fullPath = Path.GetFullPath(gltfOrGlbPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"glTF/GLB file not found: '{fullPath}'.", fullPath);
        }

        byte[] fileBytes = File.ReadAllBytes(fullPath);
        string baseDir = Path.GetDirectoryName(fullPath) ?? string.Empty;

        byte[] jsonBytes;
        byte[]? embeddedBin = null;

        if (fileBytes.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(fileBytes.AsSpan(0, 4)) == GlbMagic)
        {
            ParseGlb(fileBytes, out jsonBytes, out embeddedBin);
        }
        else
        {
            jsonBytes = StripUtf8Bom(fileBytes);
        }

        return ParseGltfMesh(jsonBytes, embeddedBin, baseDir, meshIndex, mergeAllMeshes, writeToStreamedResS, resSFileName);
    }

    public static MeshReplacementSpec LoadFromGlbBytes(
        byte[] glbBytes,
        int meshIndex = 0,
        bool mergeAllMeshes = false,
        bool? writeToStreamedResS = null,
        string? resSFileName = null)
    {
        ArgumentNullException.ThrowIfNull(glbBytes);
        ParseGlb(glbBytes, out var jsonBytes, out var binChunk);
        return ParseGltfMesh(jsonBytes, binChunk, string.Empty, meshIndex, mergeAllMeshes, writeToStreamedResS, resSFileName);
    }

    private static void ParseGlb(byte[] glb, out byte[] jsonBytes, out byte[]? binBytes)
    {
        if (glb.Length < 20)
        {
            throw new InvalidDataException("GLB file is too small to contain a valid header.");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(0, 4));
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(4, 4));
        uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(8, 4));

        if (magic != GlbMagic)
        {
            throw new InvalidDataException($"Invalid GLB magic 0x{magic:X8}.");
        }
        if (version != GlbVersion2)
        {
            throw new NotSupportedException($"Unsupported GLB version {version} (expected version 2).");
        }
        if (declaredLength > (uint)glb.Length || declaredLength < 20)
        {
            throw new InvalidDataException($"GLB declared length {declaredLength} exceeds file size {glb.Length}.");
        }

        jsonBytes = Array.Empty<byte>();
        binBytes = null;

        int cursor = 12;
        int limit = checked((int)declaredLength);
        while (cursor + 8 <= limit)
        {
            int chunkLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(cursor, 4)));
            uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(cursor + 4, 4));
            cursor += 8;
            if (chunkLen < 0 || cursor > limit - chunkLen)
            {
                throw new InvalidDataException($"Truncated GLB chunk at offset {cursor}.");
            }

            if (chunkType == GlbChunkJson && jsonBytes.Length == 0)
            {
                jsonBytes = glb.AsSpan(cursor, chunkLen).ToArray();
            }
            else if (chunkType == GlbChunkBin && binBytes == null)
            {
                binBytes = glb.AsSpan(cursor, chunkLen).ToArray();
            }

            cursor += chunkLen;
        }

        if (jsonBytes.Length == 0)
        {
            throw new InvalidDataException("GLB file does not contain a JSON chunk.");
        }
    }

    private static MeshReplacementSpec ParseGltfMesh(
        byte[] jsonBytes,
        byte[]? embeddedBin,
        string baseDir,
        int meshIndex,
        bool mergeAllMeshes,
        bool? writeToStreamedResS,
        string? resSFileName)
    {
        using var doc = JsonDocument.Parse(jsonBytes);
        var root = doc.RootElement;

        if (!root.TryGetProperty("meshes", out var meshesEl) || meshesEl.ValueKind != JsonValueKind.Array || meshesEl.GetArrayLength() == 0)
        {
            throw new InvalidDataException("glTF document does not contain any meshes.");
        }

        var buffers = ResolveBuffers(root, embeddedBin, baseDir);
        var bufferViews = root.TryGetProperty("bufferViews", out var bvEl) ? bvEl : default;
        var accessors = root.TryGetProperty("accessors", out var accEl) ? accEl : default;
        if (bufferViews.ValueKind != JsonValueKind.Array || accessors.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("glTF document is missing bufferViews or accessors.");
        }

        int meshCount = meshesEl.GetArrayLength();
        if (!mergeAllMeshes && (meshIndex < 0 || meshIndex >= meshCount))
        {
            throw new ArgumentOutOfRangeException(nameof(meshIndex), $"Mesh index {meshIndex} is out of range (document has {meshCount} mesh(es)).");
        }

        int startMesh = mergeAllMeshes ? 0 : meshIndex;
        int endMesh = mergeAllMeshes ? meshCount : meshIndex + 1;
        string meshName = meshesEl[startMesh].TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
            ? (nameEl.GetString() ?? string.Empty)
            : string.Empty;

        var skin = ReadSkin(root, startMesh, endMesh, accessors, bufferViews, buffers);
        var primitives = new List<ExtractedPrimitive>();
        for (int m = startMesh; m < endMesh; m++)
        {
            var meshObj = meshesEl[m];
            if (!meshObj.TryGetProperty("primitives", out var primsEl) || primsEl.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException($"Mesh {m} has no primitive array.");
            }

            foreach (var primEl in primsEl.EnumerateArray())
            {
                int mode = primEl.TryGetProperty("mode", out var modeEl) && modeEl.ValueKind == JsonValueKind.Number
                    ? modeEl.GetInt32()
                    : 4; // TRIANGLES
                if (mode != 4)
                {
                    throw new NotSupportedException($"Only glTF TRIANGLES primitives (mode=4) are supported for Mesh reimport (found mode={mode}).");
                }

                if (!primEl.TryGetProperty("attributes", out var attrsEl) || attrsEl.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("glTF primitive is missing attributes.");
                }

                if (!attrsEl.TryGetProperty("POSITION", out var posAccEl))
                {
                    throw new InvalidDataException("glTF primitive is missing POSITION attribute.");
                }

                float[] gltfPos = ReadFloatAccessor(accessors[posAccEl.GetInt32()], bufferViews, buffers, expectedComponents: 3, out int vCount);
                if (vCount == 0)
                    throw new InvalidDataException("An empty primitive cannot be reimported.");

                float[]? gltfNorm = ReadAttribute(attrsEl, "NORMAL", 3, vCount, accessors, bufferViews, buffers);
                float[]? gltfTan = ReadAttribute(attrsEl, "TANGENT", 4, vCount, accessors, bufferViews, buffers);
                var uvs = new float[]?[8];
                foreach (var attribute in attrsEl.EnumerateObject())
                {
                    if (!attribute.Name.StartsWith("TEXCOORD_", StringComparison.Ordinal)) continue;
                    if (!int.TryParse(attribute.Name.AsSpan(9), out int channel) || (uint)channel >= 8
                        || attribute.Name != $"TEXCOORD_{channel}" || uvs[channel] != null)
                        throw new InvalidDataException($"Unsupported or duplicate Unity UV channel '{attribute.Name}'.");
                    var uv = ReadAttribute(attrsEl, attribute.Name, 2, vCount, accessors, bufferViews, buffers)!;
                    for (int i = 1; i < uv.Length; i += 2) uv[i] = 1f - uv[i];
                    uvs[channel] = uv;
                }
                float[]? gltfColor = attrsEl.TryGetProperty("COLOR_0", out var colAccEl)
                    ? ReadColor4Accessor(accessors[colAccEl.GetInt32()], bufferViews, buffers)
                    : null;
                if (gltfColor != null && (gltfColor.Length != checked(4 * vCount) || !gltfColor.All(float.IsFinite)))
                    throw new InvalidDataException("Invalid COLOR_0 data or vertex count.");
                var (weights, joints, influences) = ReadWeights(attrsEl, vCount, skin, accessors, bufferViews, buffers);
                var shapes = ReadBlendShapes(meshObj, primEl, vCount, accessors, bufferViews, buffers);

                uint[] gltfIndices;
                if (primEl.TryGetProperty("indices", out var idxAccEl))
                {
                    gltfIndices = ReadIndexAccessor(accessors[idxAccEl.GetInt32()], bufferViews, buffers);
                }
                else
                {
                    gltfIndices = new uint[vCount];
                    for (int i = 0; i < vCount; i++) gltfIndices[i] = (uint)i;
                }

                if (gltfIndices.Length < 3 || gltfIndices.Length % 3 != 0)
                {
                    throw new InvalidDataException($"glTF primitive index count {gltfIndices.Length} is not a non-empty multiple of 3.");
                }

                // Convert right-handed glTF -> left-handed Unity coordinates (exact inverse of GltfExporter/ModelConverter)
                var unityPos = new float[vCount * 3];
                for (int v = 0; v < vCount; v++)
                {
                    unityPos[v * 3 + 0] = -gltfPos[v * 3 + 0];
                    unityPos[v * 3 + 1] = gltfPos[v * 3 + 1];
                    unityPos[v * 3 + 2] = gltfPos[v * 3 + 2];
                }

                var unityIndices = new uint[gltfIndices.Length];
                for (int i = 0; i < gltfIndices.Length; i += 3)
                {
                    uint i0 = gltfIndices[i + 0];
                    uint i1 = gltfIndices[i + 1];
                    uint i2 = gltfIndices[i + 2];
                    if (i0 >= (uint)vCount || i1 >= (uint)vCount || i2 >= (uint)vCount)
                    {
                        throw new InvalidDataException("glTF primitive contains an out-of-range vertex index.");
                    }
                    // Swap winding (CCW -> Unity CW)
                    unityIndices[i + 0] = i0;
                    unityIndices[i + 1] = i2;
                    unityIndices[i + 2] = i1;
                }

                float[] unityNorm = gltfNorm != null
                    ? ReflectX(gltfNorm)
                    : ComputeSmoothNormals(unityPos, unityIndices, vCount);
                if (gltfTan != null)
                {
                    for (int v = 0; v < vCount; v++)
                    {
                        gltfTan[v * 4] *= -1;
                        gltfTan[v * 4 + 3] *= -1;
                    }
                }

                primitives.Add(new ExtractedPrimitive(vCount, unityPos, unityNorm, gltfTan, gltfColor, uvs,
                    weights, joints, influences, shapes, unityIndices));
            }
        }

        if (primitives.Count == 0)
        {
            throw new InvalidDataException("Selected glTF mesh contains no valid triangle primitives.");
        }

        var first = primitives[0];
        int totalVertices = primitives.Sum(p => p.VertexCount);
        int totalIndices = primitives.Sum(p => p.Indices.Length);

        var mergedPos = new float[checked(totalVertices * 3)];
        var mergedNorm = new float[mergedPos.Length];
        float[]? mergedTan = first.Tangents != null ? new float[checked(totalVertices * 4)] : null;
        float[]? mergedCol = first.Colors != null ? new float[checked(totalVertices * 4)] : null;
        var mergedUvs = new float[]?[8];
        for (int channel = 0; channel < 8; channel++)
            if (first.Uvs[channel] != null) mergedUvs[channel] = new float[checked(totalVertices * 2)];
        int influenceCount = primitives.Max(p => p.Influences);
        float[]? mergedWeights = skin != null ? new float[checked(totalVertices * influenceCount)] : null;
        uint[]? mergedJoints = skin != null ? new uint[checked(totalVertices * influenceCount)] : null;
        var mergedShapes = MergeShapes(primitives, totalVertices);

        var mergedIndices = new uint[totalIndices];
        var subMeshes = new SubMeshReplacementSpec[primitives.Count];

        int vCursor = 0;
        int iCursor = 0;
        Vector3 globalMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        Vector3 globalMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

        for (int pIdx = 0; pIdx < primitives.Count; pIdx++)
        {
            var prim = primitives[pIdx];
            Array.Copy(prim.Positions, 0, mergedPos, vCursor * 3, prim.VertexCount * 3);

            Vector3 subMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            Vector3 subMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            for (int v = 0; v < prim.VertexCount; v++)
            {
                float x = prim.Positions[v * 3 + 0];
                float y = prim.Positions[v * 3 + 1];
                float z = prim.Positions[v * 3 + 2];
                ExpandBounds(x, y, z, ref subMin, ref subMax);
                ExpandBounds(x, y, z, ref globalMin, ref globalMax);
            }

            Array.Copy(prim.Normals, 0, mergedNorm, vCursor * 3, prim.Normals.Length);
            CopyAttribute(prim.Tangents, mergedTan, vCursor * 4, "TANGENT");
            CopyAttribute(prim.Colors, mergedCol, vCursor * 4, "COLOR_0");
            for (int channel = 0; channel < 8; channel++)
                CopyAttribute(prim.Uvs[channel], mergedUvs[channel], vCursor * 2, $"TEXCOORD_{channel}");
            if (mergedWeights != null && mergedJoints != null)
            {
                for (int v = 0; v < prim.VertexCount; v++)
                {
                    int start = (v + vCursor) * influenceCount;
                    Array.Copy(prim.Weights!, v * prim.Influences, mergedWeights, start, prim.Influences);
                    Array.Copy(prim.Joints!, v * prim.Influences, mergedJoints, start, prim.Influences);
                }
            }

            for (int k = 0; k < prim.Indices.Length; k++)
            {
                mergedIndices[iCursor + k] = (uint)vCursor + prim.Indices[k];
            }

            subMeshes[pIdx] = new SubMeshReplacementSpec(
                FirstIndex: (uint)iCursor,
                IndexCount: (uint)prim.Indices.Length,
                FirstVertex: (uint)vCursor,
                VertexCount: (uint)prim.VertexCount,
                LocalAabbCenter: (subMin + subMax) * 0.5f,
                LocalAabbExtent: (subMax - subMin) * 0.5f);

            vCursor += prim.VertexCount;
            iCursor += prim.Indices.Length;
        }

        return new MeshReplacementSpec
        {
            Name = meshName,
            VertexCount = totalVertices,
            Positions = mergedPos,
            Normals = mergedNorm,
            Tangents = mergedTan,
            Colors = mergedCol,
            UV0 = mergedUvs[0], UV1 = mergedUvs[1], UV2 = mergedUvs[2], UV3 = mergedUvs[3],
            UV4 = mergedUvs[4], UV5 = mergedUvs[5], UV6 = mergedUvs[6], UV7 = mergedUvs[7],
            BlendShapes = mergedShapes,
            BindPoses = skin?.BindPoses ?? [],
            BonePaths = skin?.BonePaths ?? [],
            RootBonePath = skin?.RootPath,
            InfluencesPerVertex = influenceCount,
            BoneWeights = mergedWeights,
            BoneIndices = mergedJoints,
            Indices = mergedIndices,
            SubMeshes = subMeshes,
            LocalAabbCenter = (globalMin + globalMax) * 0.5f,
            LocalAabbExtent = (globalMax - globalMin) * 0.5f,
            WriteToStreamedResS = writeToStreamedResS,
            ResSFileName = resSFileName
        };
    }

    private sealed record ExtractedPrimitive(
        int VertexCount,
        float[] Positions,
        float[] Normals,
        float[]? Tangents,
        float[]? Colors,
        float[]?[] Uvs,
        float[]? Weights,
        uint[]? Joints,
        int Influences,
        BlendShapeReplacementSpec[] Shapes,
        uint[] Indices);

    private static List<byte[]> ResolveBuffers(JsonElement root, byte[]? embeddedBin, string baseDir)
    {
        var result = new List<byte[]>();
        if (!root.TryGetProperty("buffers", out var buffersEl) || buffersEl.ValueKind != JsonValueKind.Array)
        {
            if (embeddedBin != null) result.Add(embeddedBin);
            return result;
        }

        int index = 0;
        foreach (var bufEl in buffersEl.EnumerateArray())
        {
            if (bufEl.TryGetProperty("uri", out var uriEl) && uriEl.ValueKind == JsonValueKind.String)
            {
                string uri = uriEl.GetString() ?? string.Empty;
                if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    int comma = uri.IndexOf(',');
                    if (comma < 0) throw new InvalidDataException("Invalid glTF data URI buffer.");
                    result.Add(Convert.FromBase64String(uri[(comma + 1)..]));
                }
                else
                {
                    string extPath = Path.Combine(baseDir, Uri.UnescapeDataString(uri));
                    if (!File.Exists(extPath))
                    {
                        throw new FileNotFoundException($"Referenced glTF external buffer not found: '{extPath}'.", extPath);
                    }
                    result.Add(File.ReadAllBytes(extPath));
                }
            }
            else if (index == 0 && embeddedBin != null)
            {
                result.Add(embeddedBin);
            }
            else
            {
                throw new InvalidDataException($"glTF buffer[{index}] has no URI and no embedded BIN chunk.");
            }
            index++;
        }

        return result;
    }

    private static float[] ReadFloatAccessor(
        JsonElement accessor,
        JsonElement bufferViews,
        List<byte[]> buffers,
        int expectedComponents,
        out int count)
    {
        GetAccessorSlice(accessor, bufferViews, buffers, out var span, out int stride, out int compType, out bool normalized, out count, out int compCount);
        if (compCount != expectedComponents)
        {
            throw new InvalidDataException($"glTF accessor expected {expectedComponents} components, got {compCount}.");
        }

        int compSize = GetComponentByteSize(compType);
        var values = new float[checked(count * compCount)];
        for (int i = 0; i < count; i++)
        {
            int elemOffset = i * stride;
            for (int c = 0; c < compCount; c++)
            {
                values[i * compCount + c] = ReadComponentAsFloat(span.Slice(elemOffset + c * compSize, compSize), compType, normalized);
            }
        }
        if (!values.All(float.IsFinite)) throw new InvalidDataException("glTF attribute contains non-finite values.");
        return values;
    }

    private static float[] ReadColor4Accessor(JsonElement accessor, JsonElement bufferViews, List<byte[]> buffers)
    {
        GetAccessorSlice(accessor, bufferViews, buffers, out var span, out int stride, out int compType, out bool normalized, out int count, out int compCount);
        if (compCount is not (3 or 4))
        {
            throw new InvalidDataException($"glTF COLOR_0 accessor must be VEC3 or VEC4 (got {compCount}).");
        }

        int compSize = GetComponentByteSize(compType);
        var values = new float[checked(count * 4)];
        for (int i = 0; i < count; i++)
        {
            int elemOffset = i * stride;
            values[i * 4 + 0] = ReadComponentAsFloat(span.Slice(elemOffset + 0 * compSize, compSize), compType, normalized);
            values[i * 4 + 1] = ReadComponentAsFloat(span.Slice(elemOffset + 1 * compSize, compSize), compType, normalized);
            values[i * 4 + 2] = ReadComponentAsFloat(span.Slice(elemOffset + 2 * compSize, compSize), compType, normalized);
            values[i * 4 + 3] = compCount == 4
                ? ReadComponentAsFloat(span.Slice(elemOffset + 3 * compSize, compSize), compType, normalized)
                : 1f;
        }
        return values;
    }

    private static uint[] ReadUIntVec4Accessor(JsonElement accessor, JsonElement bufferViews, List<byte[]> buffers)
    {
        GetAccessorSlice(accessor, bufferViews, buffers, out var span, out int stride, out int compType, out _, out int count, out int compCount);
        if (compCount != 4)
        {
            throw new InvalidDataException($"glTF JOINTS_0 accessor must be VEC4 (got {compCount}).");
        }

        int compSize = GetComponentByteSize(compType);
        var values = new uint[checked(count * 4)];
        for (int i = 0; i < count; i++)
        {
            int elemOffset = i * stride;
            for (int c = 0; c < 4; c++)
            {
                values[i * 4 + c] = ReadComponentAsUInt(span.Slice(elemOffset + c * compSize, compSize), compType);
            }
        }
        return values;
    }

    private static uint[] ReadIndexAccessor(JsonElement accessor, JsonElement bufferViews, List<byte[]> buffers)
    {
        GetAccessorSlice(accessor, bufferViews, buffers, out var span, out int stride, out int compType, out _, out int count, out int compCount);
        if (compCount != 1)
        {
            throw new InvalidDataException("glTF index accessor must be SCALAR.");
        }

        int compSize = GetComponentByteSize(compType);
        var indices = new uint[count];
        for (int i = 0; i < count; i++)
        {
            indices[i] = ReadComponentAsUInt(span.Slice(i * stride, compSize), compType);
        }
        return indices;
    }

    private static void GetAccessorSlice(
        JsonElement accessor,
        JsonElement bufferViews,
        List<byte[]> buffers,
        out ReadOnlySpan<byte> slice,
        out int stride,
        out int componentType,
        out bool normalized,
        out int count,
        out int componentCount)
    {
        componentType = accessor.GetProperty("componentType").GetInt32();
        count = accessor.GetProperty("count").GetInt32();
        if (count <= 0) throw new InvalidDataException("A glTF accessor requires at least one element.");
        normalized = accessor.TryGetProperty("normalized", out var normEl) && normEl.GetBoolean();
        string? type = accessor.GetProperty("type").GetString();
        componentCount = type switch
        {
            "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, "MAT4" => 16,
            _ => throw new InvalidDataException($"Unsupported glTF accessor type '{type}'.")
        };
        int elemBytes = GetComponentByteSize(componentType) * componentCount;
        bool hasBase = accessor.TryGetProperty("bufferView", out _);
        if (hasBase)
            slice = ReadView(accessor, bufferViews, buffers, count, elemBytes, true, out stride);
        else
        {
            stride = elemBytes;
            slice = default;
            if (accessor.TryGetProperty("byteOffset", out _))
                throw new InvalidDataException("Accessor byteOffset requires a buffer view.");
        }
        bool hasSparse = accessor.TryGetProperty("sparse", out var sparse);
        if (hasBase && !hasSparse) return;

        // glTF 2.0 sparse accessors replace selected elements of a strided base, or an implicit zero array.
        int length = checked(count * elemBytes);
        if (length > SerializedFileObjectPatcher.DefaultSizeLimit)
            throw new InvalidDataException("Expanded glTF accessor exceeds the mesh edit size limit.");
        var dense = new byte[length];
        if (hasBase)
            for (int i = 0; i < count; i++)
                slice.Slice(i * stride, elemBytes).CopyTo(dense.AsSpan(i * elemBytes));
        if (hasSparse)
        {
            int n = sparse.GetProperty("count").GetInt32();
            if (n <= 0 || n > count) throw new InvalidDataException("Invalid sparse glTF element count.");
            var indexInfo = sparse.GetProperty("indices");
            int indexType = indexInfo.GetProperty("componentType").GetInt32();
            int indexBytes = GetComponentByteSize(indexType);
            var indices = ReadView(indexInfo, bufferViews, buffers, n, indexBytes, false, out _);
            var values = ReadView(sparse.GetProperty("values"), bufferViews, buffers, n, elemBytes, false, out _);
            int previous = -1;
            for (int i = 0; i < n; i++)
            {
                uint index = ReadComponentAsUInt(indices.Slice(i * indexBytes, indexBytes), indexType);
                if (index >= count || index <= previous) throw new InvalidDataException("Invalid sparse glTF index order or range.");
                previous = (int)index;
                values.Slice(i * elemBytes, elemBytes).CopyTo(dense.AsSpan(previous * elemBytes));
            }
        }
        slice = dense;
        stride = elemBytes;
    }

    private static ReadOnlySpan<byte> ReadView(JsonElement descriptor, JsonElement views, List<byte[]> buffers,
        int count, int elementBytes, bool allowStride, out int stride)
    {
        int viewIndex = descriptor.GetProperty("bufferView").GetInt32();
        if ((uint)viewIndex >= (uint)views.GetArrayLength()) throw new InvalidDataException("Invalid glTF buffer view index.");
        var view = views[viewIndex];
        int bufferIndex = view.GetProperty("buffer").GetInt32();
        if ((uint)bufferIndex >= (uint)buffers.Count) throw new InvalidDataException("Invalid glTF buffer index.");
        byte[] buffer = buffers[bufferIndex];
        int offset = view.TryGetProperty("byteOffset", out var vo) ? vo.GetInt32() : 0;
        int length = view.GetProperty("byteLength").GetInt32();
        int relative = descriptor.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
        bool strided = view.TryGetProperty("byteStride", out var st);
        stride = strided ? st.GetInt32() : elementBytes;
        if (stride < elementBytes || (strided && !allowStride))
            throw new InvalidDataException("Invalid glTF buffer view stride.");
        long needed = (long)(count - 1) * stride + elementBytes;
        if (offset < 0 || relative < 0 || length < 0 || (long)offset + length > buffer.Length || relative + needed > length)
            throw new InvalidDataException("glTF accessor range exceeds buffer bounds.");
        return buffer.AsSpan(offset + relative, (int)needed);
    }

    private static int GetComponentByteSize(int componentType) => componentType switch
    {
        ComponentByte or ComponentUnsignedByte => 1,
        ComponentShort or ComponentUnsignedShort => 2,
        ComponentUnsignedInt or ComponentFloat => 4,
        _ => throw new NotSupportedException($"Unsupported glTF componentType {componentType}.")
    };

    private static float ReadComponentAsFloat(ReadOnlySpan<byte> bytes, int componentType, bool normalized) => componentType switch
    {
        ComponentFloat => BinaryPrimitives.ReadSingleLittleEndian(bytes),
        ComponentUnsignedByte => normalized ? bytes[0] / 255f : bytes[0],
        ComponentByte => normalized ? Math.Max((sbyte)bytes[0] / 127f, -1f) : (sbyte)bytes[0],
        ComponentUnsignedShort => normalized ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) / 65535f : BinaryPrimitives.ReadUInt16LittleEndian(bytes),
        ComponentShort => normalized ? Math.Max(BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32767f, -1f) : BinaryPrimitives.ReadInt16LittleEndian(bytes),
        ComponentUnsignedInt => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        _ => throw new NotSupportedException($"Unsupported glTF componentType {componentType}.")
    };

    private static uint ReadComponentAsUInt(ReadOnlySpan<byte> bytes, int componentType) => componentType switch
    {
        ComponentUnsignedByte => bytes[0],
        ComponentUnsignedShort => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
        ComponentUnsignedInt => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        _ => throw new NotSupportedException($"Unsupported glTF integer componentType {componentType}.")
    };

    private static float[] ComputeSmoothNormals(float[] positions, uint[] indices, int vertexCount)
    {
        var normals = new float[vertexCount * 3];
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            int i0 = (int)indices[i + 0];
            int i1 = (int)indices[i + 1];
            int i2 = (int)indices[i + 2];

            float ax = positions[i1 * 3 + 0] - positions[i0 * 3 + 0];
            float ay = positions[i1 * 3 + 1] - positions[i0 * 3 + 1];
            float az = positions[i1 * 3 + 2] - positions[i0 * 3 + 2];

            float bx = positions[i2 * 3 + 0] - positions[i0 * 3 + 0];
            float by = positions[i2 * 3 + 1] - positions[i0 * 3 + 1];
            float bz = positions[i2 * 3 + 2] - positions[i0 * 3 + 2];

            // Unity CW left-handed cross product for outward normal
            float nx = ay * bz - az * by;
            float ny = az * bx - ax * bz;
            float nz = ax * by - ay * bx;

            normals[i0 * 3 + 0] += nx; normals[i0 * 3 + 1] += ny; normals[i0 * 3 + 2] += nz;
            normals[i1 * 3 + 0] += nx; normals[i1 * 3 + 1] += ny; normals[i1 * 3 + 2] += nz;
            normals[i2 * 3 + 0] += nx; normals[i2 * 3 + 1] += ny; normals[i2 * 3 + 2] += nz;
        }

        for (int v = 0; v < vertexCount; v++)
        {
            float x = normals[v * 3 + 0];
            float y = normals[v * 3 + 1];
            float z = normals[v * 3 + 2];
            float len = MathF.Sqrt(x * x + y * y + z * z);
            if (len > 1e-6f)
            {
                normals[v * 3 + 0] = x / len;
                normals[v * 3 + 1] = y / len;
                normals[v * 3 + 2] = z / len;
            }
            else
            {
                throw new InvalidDataException($"Cannot derive a normal for isolated or degenerate vertex {v}.");
            }
        }
        return normals;
    }

    private static void ExpandBounds(float x, float y, float z, ref Vector3 min, ref Vector3 max)
    {
        if (x < min.X) min.X = x;
        if (y < min.Y) min.Y = y;
        if (z < min.Z) min.Z = z;
        if (x > max.X) max.X = x;
        if (y > max.Y) max.Y = y;
        if (z > max.Z) max.Z = z;
    }

    private static byte[] StripUtf8Bom(byte[] data) =>
        data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF
            ? data.AsSpan(3).ToArray()
            : data;
}
