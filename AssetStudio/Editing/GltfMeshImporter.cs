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
public static class GltfMeshImporter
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

        var primitives = new List<ExtractedPrimitive>();
        for (int m = startMesh; m < endMesh; m++)
        {
            var meshObj = meshesEl[m];
            if (!meshObj.TryGetProperty("primitives", out var primsEl) || primsEl.ValueKind != JsonValueKind.Array)
            {
                continue;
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
                {
                    continue;
                }

                float[]? gltfNorm = attrsEl.TryGetProperty("NORMAL", out var normAccEl)
                    ? ReadFloatAccessor(accessors[normAccEl.GetInt32()], bufferViews, buffers, expectedComponents: 3, out _)
                    : null;
                float[]? gltfTan = attrsEl.TryGetProperty("TANGENT", out var tanAccEl)
                    ? ReadFloatAccessor(accessors[tanAccEl.GetInt32()], bufferViews, buffers, expectedComponents: 4, out _)
                    : null;
                float[]? gltfUv0 = attrsEl.TryGetProperty("TEXCOORD_0", out var uv0AccEl)
                    ? ReadFloatAccessor(accessors[uv0AccEl.GetInt32()], bufferViews, buffers, expectedComponents: 2, out _)
                    : null;
                float[]? gltfUv1 = attrsEl.TryGetProperty("TEXCOORD_1", out var uv1AccEl)
                    ? ReadFloatAccessor(accessors[uv1AccEl.GetInt32()], bufferViews, buffers, expectedComponents: 2, out _)
                    : null;
                float[]? gltfColor = attrsEl.TryGetProperty("COLOR_0", out var colAccEl)
                    ? ReadColor4Accessor(accessors[colAccEl.GetInt32()], bufferViews, buffers)
                    : null;
                float[]? gltfWeights = attrsEl.TryGetProperty("WEIGHTS_0", out var wAccEl)
                    ? ReadFloatAccessor(accessors[wAccEl.GetInt32()], bufferViews, buffers, expectedComponents: 4, out _)
                    : null;
                uint[]? gltfJoints = attrsEl.TryGetProperty("JOINTS_0", out var jAccEl)
                    ? ReadUIntVec4Accessor(accessors[jAccEl.GetInt32()], bufferViews, buffers)
                    : null;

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

                float[]? unityNorm = null;
                if (gltfNorm != null && gltfNorm.Length >= vCount * 3)
                {
                    unityNorm = new float[vCount * 3];
                    for (int v = 0; v < vCount; v++)
                    {
                        unityNorm[v * 3 + 0] = -gltfNorm[v * 3 + 0];
                        unityNorm[v * 3 + 1] = gltfNorm[v * 3 + 1];
                        unityNorm[v * 3 + 2] = gltfNorm[v * 3 + 2];
                    }
                }
                else
                {
                    unityNorm = ComputeSmoothNormals(unityPos, unityIndices, vCount);
                }

                float[]? unityTan = null;
                if (gltfTan != null && gltfTan.Length >= vCount * 4)
                {
                    unityTan = new float[vCount * 4];
                    for (int v = 0; v < vCount; v++)
                    {
                        unityTan[v * 4 + 0] = -gltfTan[v * 4 + 0];
                        unityTan[v * 4 + 1] = gltfTan[v * 4 + 1];
                        unityTan[v * 4 + 2] = gltfTan[v * 4 + 2];
                        unityTan[v * 4 + 3] = -gltfTan[v * 4 + 3];
                    }
                }

                float[]? unityUv0 = FlipUvVertical(gltfUv0, vCount);
                float[]? unityUv1 = FlipUvVertical(gltfUv1, vCount);

                primitives.Add(new ExtractedPrimitive(
                    vCount,
                    unityPos,
                    unityNorm,
                    unityTan,
                    gltfColor,
                    unityUv0,
                    unityUv1,
                    gltfWeights,
                    gltfJoints,
                    unityIndices));
            }
        }

        if (primitives.Count == 0)
        {
            throw new InvalidDataException("Selected glTF mesh contains no valid triangle primitives.");
        }

        bool anyNormals = primitives.Any(p => p.Normals != null);
        bool anyTangents = primitives.Any(p => p.Tangents != null);
        bool anyColors = primitives.Any(p => p.Colors != null);
        bool anyUv0 = primitives.Any(p => p.UV0 != null);
        bool anyUv1 = primitives.Any(p => p.UV1 != null);
        bool anySkin = primitives.Any(p => p.Weights != null && p.Joints != null);

        int totalVertices = primitives.Sum(p => p.VertexCount);
        int totalIndices = primitives.Sum(p => p.Indices.Length);

        var mergedPos = new float[checked(totalVertices * 3)];
        float[]? mergedNorm = anyNormals ? new float[checked(totalVertices * 3)] : null;
        float[]? mergedTan = anyTangents ? new float[checked(totalVertices * 4)] : null;
        float[]? mergedCol = anyColors ? new float[checked(totalVertices * 4)] : null;
        float[]? mergedUv0 = anyUv0 ? new float[checked(totalVertices * 2)] : null;
        float[]? mergedUv1 = anyUv1 ? new float[checked(totalVertices * 2)] : null;
        float[]? mergedWeights = anySkin ? new float[checked(totalVertices * 4)] : null;
        uint[]? mergedJoints = anySkin ? new uint[checked(totalVertices * 4)] : null;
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

            if (mergedNorm != null)
            {
                if (prim.Normals != null)
                    Array.Copy(prim.Normals, 0, mergedNorm, vCursor * 3, prim.VertexCount * 3);
                else
                    for (int v = 0; v < prim.VertexCount; v++) mergedNorm[(vCursor + v) * 3 + 1] = 1f;
            }
            if (mergedTan != null)
            {
                if (prim.Tangents != null)
                    Array.Copy(prim.Tangents, 0, mergedTan, vCursor * 4, prim.VertexCount * 4);
                else
                    for (int v = 0; v < prim.VertexCount; v++)
                    {
                        mergedTan[(vCursor + v) * 4 + 0] = 1f;
                        mergedTan[(vCursor + v) * 4 + 3] = 1f;
                    }
            }
            if (mergedCol != null)
            {
                if (prim.Colors != null)
                    Array.Copy(prim.Colors, 0, mergedCol, vCursor * 4, prim.VertexCount * 4);
                else
                    for (int v = 0; v < prim.VertexCount * 4; v++) mergedCol[vCursor * 4 + v] = 1f;
            }
            if (mergedUv0 != null && prim.UV0 != null)
                Array.Copy(prim.UV0, 0, mergedUv0, vCursor * 2, prim.VertexCount * 2);
            if (mergedUv1 != null && prim.UV1 != null)
                Array.Copy(prim.UV1, 0, mergedUv1, vCursor * 2, prim.VertexCount * 2);
            if (mergedWeights != null && mergedJoints != null)
            {
                if (prim.Weights != null && prim.Joints != null)
                {
                    Array.Copy(prim.Weights, 0, mergedWeights, vCursor * 4, prim.VertexCount * 4);
                    Array.Copy(prim.Joints, 0, mergedJoints, vCursor * 4, prim.VertexCount * 4);
                }
                else
                {
                    for (int v = 0; v < prim.VertexCount; v++) mergedWeights[(vCursor + v) * 4] = 1f;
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
            UV0 = mergedUv0,
            UV1 = mergedUv1,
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
        float[]? Normals,
        float[]? Tangents,
        float[]? Colors,
        float[]? UV0,
        float[]? UV1,
        float[]? Weights,
        uint[]? Joints,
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
        int bvIdx = accessor.GetProperty("bufferView").GetInt32();
        var bv = bufferViews[bvIdx];
        int bufIdx = bv.GetProperty("buffer").GetInt32();
        byte[] buffer = buffers[bufIdx];

        int bvOffset = bv.TryGetProperty("byteOffset", out var bvo) ? bvo.GetInt32() : 0;
        int bvLength = bv.GetProperty("byteLength").GetInt32();
        int accOffset = accessor.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
        componentType = accessor.GetProperty("componentType").GetInt32();
        count = accessor.GetProperty("count").GetInt32();
        normalized = accessor.TryGetProperty("normalized", out var normEl) && normEl.ValueKind == JsonValueKind.True;
        string typeStr = accessor.GetProperty("type").GetString() ?? "SCALAR";
        componentCount = typeStr switch
        {
            "SCALAR" => 1,
            "VEC2" => 2,
            "VEC3" => 3,
            "VEC4" => 4,
            _ => throw new NotSupportedException($"Unsupported glTF accessor type '{typeStr}'.")
        };

        int elemBytes = GetComponentByteSize(componentType) * componentCount;
        stride = bv.TryGetProperty("byteStride", out var strideEl) ? strideEl.GetInt32() : elemBytes;
        if (stride < elemBytes)
        {
            throw new InvalidDataException($"Invalid glTF byteStride {stride} (< {elemBytes}).");
        }

        int start = checked(bvOffset + accOffset);
        long needed = count == 0 ? 0 : checked((long)(count - 1) * stride + elemBytes);
        if (start < 0 || start + needed > buffer.LongLength || accOffset + needed > bvLength)
        {
            throw new InvalidDataException("glTF accessor range exceeds buffer bounds.");
        }

        slice = buffer.AsSpan(start, checked((int)needed));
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

    private static float[]? FlipUvVertical(float[]? uv, int vertexCount)
    {
        if (uv == null || uv.Length < vertexCount * 2) return null;
        var flipped = new float[vertexCount * 2];
        for (int v = 0; v < vertexCount; v++)
        {
            flipped[v * 2 + 0] = uv[v * 2 + 0];
            flipped[v * 2 + 1] = 1f - uv[v * 2 + 1];
        }
        return flipped;
    }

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
                normals[v * 3 + 1] = 1f;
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
