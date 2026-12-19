#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AssetStudio.Editing;

public static partial class GltfMeshImporter
{
    private sealed record Skin(Matrix4x4[] BindPoses, string[] BonePaths, string? RootPath);

    private static Skin? ReadSkin(JsonElement root, int first, int end,
        JsonElement accessors, JsonElement views, List<byte[]> buffers)
    {
        if (!root.TryGetProperty("nodes", out var nodes)) return null;
        int nodeCount = nodes.GetArrayLength();
        int? skinId = null;
        foreach (var node in nodes.EnumerateArray())
        {
            if (!node.TryGetProperty("mesh", out var mesh) || mesh.GetInt32() < first || mesh.GetInt32() >= end)
                continue;
            int id = node.TryGetProperty("skin", out var skin) ? skin.GetInt32() : -1;
            if (skin.ValueKind != JsonValueKind.Undefined && id < 0)
                throw new InvalidDataException("Invalid glTF skin index.");
            if (skinId.HasValue && id != skinId)
                throw new InvalidDataException("Selected mesh nodes do not share a single skin.");
            skinId = id;
        }
        if (skinId is null or -1) return null;
        if (!root.TryGetProperty("skins", out var skins) || skinId >= skins.GetArrayLength())
            throw new InvalidDataException("Selected mesh references a missing skin.");
        var selected = skins[skinId.Value];
        var joints = selected.GetProperty("joints").EnumerateArray().Select(j => j.GetInt32()).ToArray();
        if (joints.Length == 0 || joints.Distinct().Count() != joints.Length)
            throw new InvalidDataException("Skin joints must be nonempty and unique.");

        var parents = new int[nodeCount];
        Array.Fill(parents, -1);
        for (int i = 0; i < nodeCount; i++)
        {
            if (!nodes[i].TryGetProperty("children", out var children)) continue;
            foreach (var child in children.EnumerateArray())
            {
                int index = child.GetInt32();
                if ((uint)index >= (uint)nodeCount || parents[index] != -1)
                    throw new InvalidDataException("Invalid or multiply parented glTF node.");
                parents[index] = i;
            }
        }

        string PathOf(int index)
        {
            if ((uint)index >= (uint)nodeCount) throw new InvalidDataException("Joint node is out of range.");
            var path = new Stack<string>();
            while (index != -1)
            {
                if (path.Count >= nodeCount) throw new InvalidDataException("Cycle in glTF joint hierarchy.");
                if (!nodes[index].TryGetProperty("name", out var name) || string.IsNullOrWhiteSpace(name.GetString())
                    || name.GetString()!.Contains('/'))
                    throw new InvalidDataException($"Joint hierarchy node {index} needs an unambiguous name.");
                path.Push(name.GetString()!);
                index = parents[index];
            }
            return string.Join("/", path);
        }

        string[] paths = joints.Select(PathOf).ToArray();
        if (paths.Distinct(StringComparer.Ordinal).Count() != paths.Length)
            throw new InvalidDataException("Skin contains indistinguishable joint paths.");
        string? rootPath = selected.TryGetProperty("skeleton", out var skeleton) ? PathOf(skeleton.GetInt32()) : null;
        if (rootPath != null && paths.Any(p => p != rootPath && !p.StartsWith(rootPath + "/", StringComparison.Ordinal)))
            throw new InvalidDataException("glTF skeleton is not an ancestor of each joint.");

        var poses = new Matrix4x4[joints.Length];
        if (selected.TryGetProperty("inverseBindMatrices", out var ibm))
        {
            var acc = accessors[ibm.GetInt32()];
            if (acc.GetProperty("componentType").GetInt32() != ComponentFloat || acc.GetProperty("count").GetInt32() != joints.Length)
                throw new InvalidDataException("Skin requires one FLOAT MAT4 inverse bind matrix per joint.");
            float[] values = ReadFloatAccessor(acc, views, buffers, 16, out _);
            for (int i = 0; i < poses.Length; i++)
            {
                // Both formats are column-major. Reflect the basis on both sides, S * IBM * S.
                for (int c = 0; c < 16; c++)
                    poses[i][c] = ((c / 4 == 0) != (c % 4 == 0) ? -1f : 1f) * values[i * 16 + c];
            }
        }
        else
        {
            // glTF 2.0 defines omitted inverseBindMatrices as identity for every joint.
            for (int i = 0; i < poses.Length; i++)
                poses[i].M00 = poses[i].M11 = poses[i].M22 = poses[i].M33 = 1f;
        }
        return new Skin(poses, paths, rootPath);
    }

    private static (float[]? Weights, uint[]? Joints, int Influences) ReadWeights(
        JsonElement attrs, int vertices, Skin? skin, JsonElement accessors, JsonElement views, List<byte[]> buffers)
    {
        int sets = attrs.EnumerateObject().Count(p => p.Name.StartsWith("JOINTS_", StringComparison.Ordinal));
        int weightSets = attrs.EnumerateObject().Count(p => p.Name.StartsWith("WEIGHTS_", StringComparison.Ordinal));
        if (weightSets != sets || (sets > 0) != (skin != null))
            throw new InvalidDataException("A skinned primitive requires matching JOINTS_n, WEIGHTS_n and a node skin.");
        if (skin == null) return (null, null, 4);
        int width = checked(sets * 4);
        int size = checked(vertices * width);
        if ((long)size * sizeof(float) > SerializedFileObjectPatcher.DefaultSizeLimit)
            throw new InvalidDataException("glTF skin exceeds the mesh edit size limit.");
        var weights = new float[size];
        var joints = new uint[size];
        for (int n = 0; n < sets; n++)
        {
            if (!attrs.TryGetProperty($"JOINTS_{n}", out var j) || !attrs.TryGetProperty($"WEIGHTS_{n}", out var w))
                throw new InvalidDataException("Skin attribute sets must be contiguous.");
            var jointAcc = accessors[j.GetInt32()];
            var weightAcc = accessors[w.GetInt32()];
            if (jointAcc.GetProperty("componentType").GetInt32() is not (ComponentUnsignedByte or ComponentUnsignedShort)
                || (jointAcc.TryGetProperty("normalized", out var norm) && norm.GetBoolean())
                || jointAcc.GetProperty("count").GetInt32() != vertices)
                throw new InvalidDataException($"Invalid JOINTS_{n} accessor.");
            int weightType = weightAcc.GetProperty("componentType").GetInt32();
            if (weightType != ComponentFloat && (weightType is not (ComponentUnsignedByte or ComponentUnsignedShort)
                || !weightAcc.TryGetProperty("normalized", out var wn) || !wn.GetBoolean()))
                throw new InvalidDataException($"Invalid WEIGHTS_{n} accessor.");
            var group = ReadUIntVec4Accessor(jointAcc, views, buffers);
            var values = ReadAttribute(attrs, $"WEIGHTS_{n}", 4, vertices, accessors, views, buffers)!;
            for (int v = 0; v < vertices; v++)
            {
                Array.Copy(group, v * 4, joints, v * width + n * 4, 4);
                Array.Copy(values, v * 4, weights, v * width + n * 4, 4);
            }
        }
        for (int v = 0; v < vertices; v++)
        {
            int first = v * width;
            double total = 0;
            for (int i = first; i < first + width; i++)
            {
                if (joints[i] >= skin.BindPoses.Length || weights[i] < 0 || weights[i] > 1)
                    throw new InvalidDataException($"Invalid bone weight or joint index at vertex {v}.");
                total += weights[i];
            }
            if (total <= 0) throw new InvalidDataException($"Vertex {v} has no positive bone weights.");
            for (int i = first; i < first + width; i++)
                weights[i] = (float)(weights[i] / total);
        }
        return (weights, joints, width);
    }

    private static BlendShapeReplacementSpec[] ReadBlendShapes(JsonElement mesh, JsonElement prim, int count,
        JsonElement accessors, JsonElement views, List<byte[]> buffers)
    {
        if (!prim.TryGetProperty("targets", out var targets)) return [];
        if (!mesh.TryGetProperty("extras", out var extras) || !extras.TryGetProperty("targetNames", out var names)
            || names.GetArrayLength() != targets.GetArrayLength())
            throw new InvalidDataException("Blender morph targets require one extras.targetNames entry per shape.");
        var shapes = new BlendShapeReplacementSpec[targets.GetArrayLength()];
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < shapes.Length; i++)
        {
            string? name = names[i].GetString();
            if (string.IsNullOrWhiteSpace(name) || !used.Add(name))
                throw new InvalidDataException("Morph target names must be nonempty and unique.");
            var target = targets[i];
            if (target.EnumerateObject().Any(p => p.Name is not ("POSITION" or "NORMAL" or "TANGENT")))
                throw new InvalidDataException($"Shape '{name}' has an unsupported morph channel.");
            float[]? Delta(string field)
            {
                var data = ReadAttribute(target, field, 3, count, accessors, views, buffers);
                return data == null ? null : ReflectX(data);
            }
            shapes[i] = new(name, Delta("POSITION"), Delta("NORMAL"), Delta("TANGENT"));
            if (shapes[i] is { Positions: null, Normals: null, Tangents: null })
                throw new InvalidDataException($"Empty morph target '{name}'.");
        }
        return shapes;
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

    private static float[]? ReadAttribute(JsonElement attrs, string semantic, int dimensions, int vertices,
        JsonElement accessors, JsonElement views, List<byte[]> buffers)
    {
        if (!attrs.TryGetProperty(semantic, out var index)) return null;
        var acc = accessors[index.GetInt32()];
        if (acc.GetProperty("count").GetInt32() != vertices)
            throw new InvalidDataException($"{semantic} vertex count does not match POSITION.");
        return ReadFloatAccessor(acc, views, buffers, dimensions, out _);
    }

    private static void CopyAttribute(float[]? from, float[]? to, int start, string name)
    {
        if ((from == null) != (to == null))
            throw new InvalidDataException($"Inconsistent {name} across primitives.");
        if (from != null) from.CopyTo(to!, start);
    }

    private static float[] ReflectX(float[] vectors)
    {
        for (int i = 0; i < vectors.Length; i += 3) vectors[i] *= -1f;
        return vectors;
    }
}
