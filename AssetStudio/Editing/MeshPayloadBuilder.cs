#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio.Editing;

// All primitive data is already in Unity coordinates. Only the glTF decoder knows
// about accessors. The mesh writer and importer share the same geometry contract.
internal static class MeshPayloadBuilder
{
    internal sealed record Skin(Matrix4x4[] BindPoses, string[] BonePaths, string? RootPath);

    internal sealed record ExtractedPrimitive(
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

    internal static MeshReplacementSpec Build(List<ExtractedPrimitive> primitives, string meshName,
        Skin? skin, bool? writeToStreamedResS, string? resSFileName)
    {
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

        var payload = new MeshReplacementSpec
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
        Validate(payload, normalizeImportedWeights: true);
        return payload;
    }

    private static BlendShapeReplacementSpec[] MergeShapes(List<ExtractedPrimitive> primitives, int vertices)
    {
        var first = primitives[0].Shapes;
        var result = new BlendShapeReplacementSpec[first.Length];
        if (primitives.Any(p => p.Shapes.Length != first.Length))
            throw new InvalidDataException("Primitive morph target counts do not agree.");
        for (int i = 0; i < result.Length; i++)
        {
            if (primitives.Any(p => p.Shapes[i].Name != first[i].Name))
                throw new InvalidDataException("Primitive morph target order does not agree.");
            float[]? Merge(Func<BlendShapeReplacementSpec, float[]?> select)
            {
                if (!primitives.Any(p => select(p.Shapes[i]) != null)) return null;
                var data = new float[checked(vertices * 3)];
                int offset = 0;
                foreach (var prim in primitives)
                {
                    // A missing delta channel in one primitive leaves that primitive unchanged.
                    select(prim.Shapes[i])?.CopyTo(data, offset);
                    offset += prim.VertexCount * 3;
                }
                return data;
            }
            result[i] = new(first[i].Name, Merge(s => s.Positions), Merge(s => s.Normals), Merge(s => s.Tangents));
        }
        return result;
    }

    private static void CopyAttribute(float[]? from, float[]? to, int start, string name)
    {
        if ((from == null) != (to == null))
            throw new InvalidDataException($"Inconsistent {name} across primitives.");
        if (from != null) from.CopyTo(to!, start);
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

    internal static uint UnityHash(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        var crc = new SevenZip.CRC();
        crc.Update(bytes, 0, (uint)bytes.Length);
        return crc.GetDigest();
    }

    internal static void Validate(MeshReplacementSpec spec) => Validate(spec, normalizeImportedWeights: false);

    private static void Validate(MeshReplacementSpec spec, bool normalizeImportedWeights)
    {
        void Check(float[]? values, int width, string field)
        {
            if (values != null && (values.Length != checked(width * spec.VertexCount) || !values.All(float.IsFinite)))
                throw new InvalidDataException($"Invalid mesh attribute {field}.");
        }
        Check(spec.Positions, 3, "POSITION");
        Check(spec.Normals, 3, "NORMAL");
        Check(spec.Tangents, 4, "TANGENT");
        Check(spec.Colors, 4, "COLOR_0");
        for (int i = 0; i < 8; i++) Check(spec.GetUV(i), 2, $"TEXCOORD_{i}");
        var hashes = new HashSet<uint>();
        foreach (var shape in spec.BlendShapes)
        {
            if (string.IsNullOrWhiteSpace(shape.Name) || !hashes.Add(UnityHash(shape.Name))
                || shape is { Positions: null, Normals: null, Tangents: null })
                throw new InvalidDataException("Invalid or ambiguous morph target.");
            Check(shape.Positions, 3, shape.Name);
            Check(shape.Normals, 3, shape.Name);
            Check(shape.Tangents, 3, shape.Name);
        }
        int end = 0;
        foreach (var sub in spec.SubMeshes)
        {
            if (sub.FirstIndex != end || sub.IndexCount == 0 || sub.IndexCount % 3 != 0
                || (long)sub.FirstIndex + sub.IndexCount > spec.Indices.Length
                || (long)sub.FirstVertex + sub.VertexCount > spec.VertexCount)
                throw new InvalidDataException("Invalid submesh index or vertex range.");
            for (int i = 0; i < sub.IndexCount; i++)
            {
                uint vertex = spec.Indices[end++];
                if (vertex < sub.FirstVertex || vertex >= sub.FirstVertex + sub.VertexCount)
                    throw new InvalidDataException("Vertex index lies outside its submesh.");
            }
        }
        if (end != spec.Indices.Length) throw new InvalidDataException("Submeshes do not cover all indices.");
        int width = spec.InfluencesPerVertex;
        if (spec.BindPoses.Length != spec.BonePaths.Length || spec.BonePaths.Any(string.IsNullOrWhiteSpace)
            || (spec.BindPoses.Length != 0) != (spec.BoneIndices != null)
            || (spec.BoneIndices != null) != (spec.BoneWeights != null)
            || width < 4 || width % 4 != 0)
            throw new InvalidDataException("Inconsistent skin attributes, paths or bind poses.");
        if (spec.BoneIndices == null) return;
        foreach (var pose in spec.BindPoses)
            for (int i = 0; i < 16; i++)
                if (!float.IsFinite(pose[i])) throw new InvalidDataException("Non-finite bind pose.");
        Check(spec.BoneWeights, width, "WEIGHTS");
        if (spec.BoneIndices.Length != checked(spec.VertexCount * width) || spec.BoneIndices.Any(i => i >= spec.BindPoses.Length))
            throw new InvalidDataException("Invalid joint array or joint outside bind pose range.");
        for (int v = 0; v < spec.VertexCount; v++)
        {
            double sum = 0;
            for (int i = 0; i < width; i++)
            {
                float weight = spec.BoneWeights![v * width + i];
                if (weight < 0 || weight > 1) throw new InvalidDataException($"Invalid skin weight at vertex {v}.");
                sum += weight;
            }
            if (sum <= 0) throw new InvalidDataException($"Vertex {v} has no positive bone weights.");
            if (normalizeImportedWeights)
            {
                for (int i = v * width; i < (v + 1) * width; i++)
                    spec.BoneWeights![i] = (float)(spec.BoneWeights[i] / sum);
            }
            else if (Math.Abs(sum - 1) > 1e-5)
                throw new InvalidDataException("Skin weights must sum to one per vertex.");
        }
    }
}
