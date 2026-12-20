#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio.Editing;

public static partial class MeshEditor
{
    private sealed record SkinPayload(
        Matrix4x4[] Poses, uint[] BoneHashes, uint RootHash, Vector3[] Min, Vector3[] Max,
        uint[] IndexData, uint[] VariableWeights);

    private static uint UnityHash(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        var crc = new SevenZip.CRC();
        crc.Update(bytes, 0, (uint)bytes.Length);
        return crc.GetDigest();
    }

    // Non-optimized Unity rigs store the authoritative slot order on SkinnedMeshRenderer.m_Bones.
    private static uint[] ReadRendererSlots(SerializedObjectContext context, int boneCount)
    {
        var objects = context.Objects.ToDictionary(info => info.m_PathID);
        using var bytes = new MemoryStream(context.FileBytes, writable: false);
        using var file = FileReader.OpenPlain("rig.assets", bytes);
        file.Endian = EndianType.LittleEndian;
        ObjectReader Reader<T>(PPtr<T> pointer, ClassIDType type) where T : AssetStudio.Object
        {
            if (pointer.m_FileID != 0 || !objects.TryGetValue(pointer.m_PathID, out var info)
                || (info.classID != (int)type && !(type == ClassIDType.Transform && info.classID == (int)ClassIDType.RectTransform)))
                throw new InvalidDataException($"Cannot resolve rig {type} reference {pointer.m_FileID}:{pointer.m_PathID} in this file.");
            return new ObjectReader(file, context.SerializedFile, info);
        }
        var names = new Dictionary<long, (string Name, PPtr<Transform> Parent)>();
        uint BoneHash(PPtr<Transform> bone)
        {
            var path = new Stack<string>();
            var visited = new HashSet<long>();
            while (!bone.IsNull)
            {
                if (bone.m_FileID != 0 || !visited.Add(bone.m_PathID))
                    throw new InvalidDataException("Rig transform hierarchy is cyclic or external.");
                if (!names.TryGetValue(bone.m_PathID, out var pair))
                {
                    var transform = new Transform(Reader(bone, ClassIDType.Transform));
                    var go = new GameObject(Reader(transform.m_GameObject, ClassIDType.GameObject));
                    if (string.IsNullOrWhiteSpace(go.m_Name) || go.m_Name.Contains('/'))
                        throw new InvalidDataException("Invalid name in the Unity rig hierarchy.");
                    pair = (go.m_Name, transform.m_Father);
                    names.Add(bone.m_PathID, pair);
                }
                path.Push(pair.Name);
                bone = pair.Parent;
            }
            if (path.Count == 0) throw new InvalidDataException("The renderer has a null bone slot.");
            return UnityHash(string.Join("/", path));
        }
        uint[]? slots = null;
        foreach (var info in context.Objects)
        {
            if (info.classID != (int)ClassIDType.SkinnedMeshRenderer) continue;
            var renderer = new SkinnedMeshRenderer(new ObjectReader(file, context.SerializedFile, info));
            if (renderer.IsTruncated) throw new InvalidDataException("Cannot establish slot order for a truncated skinned renderer.");
            if (renderer.m_Mesh.m_FileID != 0 || renderer.m_Mesh.m_PathID != context.TargetInfo.m_PathID) continue;
            if (renderer.m_Bones.Length != boneCount) throw new InvalidDataException("Renderer bone and bind pose counts differ.");
            var order = renderer.m_Bones.Select(BoneHash).ToArray();
            if (slots != null && !slots.SequenceEqual(order))
                throw new InvalidDataException("Renderers of this mesh have conflicting skeletons.");
            slots = order;
        }
        return slots ?? throw new InvalidDataException("Mesh has no local renderer or bone hashes to establish joint order.");
    }

    private static SkinPayload BuildSkin(MeshReplacementSpec spec, Mesh current, SerializedObjectContext? context = null)
    {
        int bones = spec.BindPoses.Length;
        int oldBones = current.m_BindPose?.Length ?? 0;
        if (oldBones > 0 && bones != oldBones)
            throw new InvalidDataException($"The replacement has {bones} joints, but the target renderer expects {oldBones}.");
        if (bones == 0) return new([], [], 0, [], [], [], []);
        var hashes = new uint[bones];
        var poses = new Matrix4x4[bones];
        var destinations = new int[bones];
        var paths = new Dictionary<uint, int>();
        var sourceHashes = current.m_BoneNameHashes;
        if (oldBones > 0 && sourceHashes.Length == 0 && context != null)
            sourceHashes = ReadRendererSlots(context, oldBones);
        for (int i = 0; i < sourceHashes.Length; i++)
            if (!paths.TryAdd(sourceHashes[i], i))
                throw new InvalidDataException("Duplicate Unity bone hashes prevent a unique joint mapping.");
        if (oldBones != 0 && paths.Count != bones)
            throw new InvalidDataException("Cannot reconcile the imported skeleton without a Unity hash for each bone.");

        // Unity hashes paths relative to the animator, while glTF can add one or more ancestor nodes.
        // Resolve the path boundary once for the entire skeleton and keep the existing renderer's slot order.
        var used = new HashSet<int>();
        string? prefix = null;
        for (int i = 0; i < bones; i++)
        {
            string path = spec.BonePaths[i];
            int slot = i;
            uint hash = UnityHash(path);
            if (paths.Count > 0)
            {
                var matches = new List<(int Slot, uint Hash, string Prefix)>();
                for (int start = 0; start < path.Length; )
                {
                    uint candidate = UnityHash(path[start..]);
                    if (paths.TryGetValue(candidate, out int target))
                        matches.Add((target, candidate, path[..start]));
                    int slash = path.IndexOf('/', start);
                    if (slash < 0) break;
                    start = slash + 1;
                }
                if (matches.Count != 1 || (prefix != null && prefix != matches[0].Prefix))
                    throw new InvalidDataException($"Joint '{path}' has no unique, consistent Unity bone path.");
                (slot, hash, prefix) = matches[0];
            }
            if ((uint)slot >= (uint)bones || !used.Add(slot))
                throw new InvalidDataException($"Ambiguous slot mapping for joint '{path}'.");
            destinations[i] = slot;
            poses[slot] = spec.BindPoses[i];
            hashes[slot] = hash;
        }
        if (hashes.Distinct().Count() != bones)
            throw new InvalidDataException("Imported bone paths have colliding Unity hashes.");
        uint rootHash = 0;
        if (spec.RootBonePath is { } root)
        {
            if (!string.IsNullOrEmpty(prefix))
            {
                if (root == prefix.TrimEnd('/')) root = string.Empty;
                else if (root.StartsWith(prefix, StringComparison.Ordinal)) root = root[prefix.Length..];
                else throw new InvalidDataException("Imported skeleton root is outside the resolved animator.");
            }
            rootHash = UnityHash(root);
        }

        bool variable = spec.InfluencesPerVertex > 4;
        var indexData = new uint[checked(spec.VertexCount * 4)];
        // Unity's variable-weight table is a CSR payload. The first
        // vertexCount+1 words are absolute offsets into the same array, followed
        // by one packed (UNorm16 weight, UInt16 joint) word per influence.
        var variableWeights = variable
            ? new List<uint>(new uint[checked(spec.VertexCount + 1)])
            : [];
        var min = new Vector3[bones];
        var max = new Vector3[bones];
        var hasBounds = new bool[bones];
        for (int v = 0; v < spec.VertexCount; v++)
        {
            int row = v * spec.InfluencesPerVertex;
            float x = spec.Positions[v * 3], y = spec.Positions[v * 3 + 1], z = spec.Positions[v * 3 + 2];
            if (variable) variableWeights[v] = checked((uint)variableWeights.Count);
            var positive = variable ? new List<(int Bone, float Weight)>() : null;
            for (int j = row; j < row + spec.InfluencesPerVertex; j++)
            {
                int bone = destinations[spec.BoneIndices![j]];
                float weight = spec.BoneWeights![j];
                if (!variable && j - row < 4) indexData[v * 4 + (j - row)] = (uint)bone;
                if (weight == 0) continue;
                if (variable)
                {
                    positive!.Add((bone, weight));
                }
                var m = poses[bone];
                var point = new Vector3(m.M00 * x + m.M01 * y + m.M02 * z + m.M03,
                    m.M10 * x + m.M11 * y + m.M12 * z + m.M13,
                    m.M20 * x + m.M21 * y + m.M22 * z + m.M23);
                if (!hasBounds[bone])
                {
                    hasBounds[bone] = true;
                    min[bone] = max[bone] = point;
                }
                else
                {
                    min[bone] = new(MathF.Min(point.X, min[bone].X), MathF.Min(point.Y, min[bone].Y), MathF.Min(point.Z, min[bone].Z));
                    max[bone] = new(MathF.Max(point.X, max[bone].X), MathF.Max(point.Y, max[bone].Y), MathF.Max(point.Z, max[bone].Z));
                }
            }
            if (variable)
            {
                foreach (var (bone, weight) in positive!)
                {
                    uint quantized = checked((uint)Math.Clamp((int)MathF.Round(weight * 65535f), 0, 65535));
                    if ((uint)bone > ushort.MaxValue)
                        throw new InvalidDataException($"Bone index {bone} exceeds Unity's UInt16 variable-weight format.");
                    variableWeights.Add((quantized << 16) | (uint)bone);
                }
                variableWeights[v + 1] = checked((uint)variableWeights.Count);
                int topSlot = 0;
                foreach (var (bone, _) in positive!.OrderByDescending(x => x.Weight).Take(4))
                    indexData[v * 4 + topSlot++] = checked((uint)bone);
            }
        }
        return new(poses, hashes, rootHash, min, max, indexData, variableWeights.ToArray());
    }

    private static void WriteGeometryField(MemoryStream output, string field, MeshReplacementSpec spec, SkinPayload skin)
    {
        switch (field)
        {
            case "m_Shapes":
                WriteShapes(output, spec);
                break;
            case "m_BindPose":
                WriteInt32LE(output, skin.Poses.Length);
                foreach (var pose in skin.Poses)
                    for (int row = 0; row < 4; row++)
                        for (int column = 0; column < 4; column++)
                            WriteFloatLE(output, pose[row, column]);
                break;
            case "m_BoneNameHashes":
            case "m_VariableBoneCountWeights":
                var values = field == "m_BoneNameHashes" ? skin.BoneHashes : skin.VariableWeights;
                WriteInt32LE(output, values.Length);
                foreach (uint value in values) WriteUInt32LE(output, value);
                break;
            case "m_RootBoneNameHash":
                WriteUInt32LE(output, skin.RootHash);
                break;
            case "m_BonesAABB":
                WriteInt32LE(output, skin.Poses.Length);
                for (int i = 0; i < skin.Poses.Length; i++)
                {
                    WriteVector(output, skin.Min[i]);
                    WriteVector(output, skin.Max[i]);
                }
                break;
            case "m_BakedConvexCollisionMesh":
            case "m_BakedTriangleCollisionMesh":
                WriteInt32LE(output, 0);
                break;
            case "m_MeshMetrics[0]":
            case "m_MeshMetrics[1]":
                WriteFloatLE(output, UvMetric(spec, field == "m_MeshMetrics[0]" ? spec.UV0 : spec.UV1));
                break;
            default:
                throw new InvalidDataException($"Unknown geometry field '{field}'.");
        }
    }

    private static void WriteVector(Stream output, Vector3 value)
    {
        WriteFloatLE(output, value.X);
        WriteFloatLE(output, value.Y);
        WriteFloatLE(output, value.Z);
    }

    private static Vector3 VectorAt(float[]? data, int v) =>
        data == null ? Vector3.Zero : new Vector3(data[3 * v], data[3 * v + 1], data[3 * v + 2]);

    private static void WriteShapes(MemoryStream output, MeshReplacementSpec spec)
    {
        var shapes = spec.BlendShapes;
        long countPosition = output.Position;
        WriteInt32LE(output, 0);
        var starts = new int[shapes.Length + 1];
        for (int s = 0; s < shapes.Length; s++)
        {
            var shape = shapes[s];
            starts[s + 1] = starts[s];
            for (int v = 0; v < spec.VertexCount; v++)
            {
                var position = VectorAt(shape.Positions, v);
                var normal = VectorAt(shape.Normals, v);
                var tangent = VectorAt(shape.Tangents, v);
                if (position.Equals(Vector3.Zero) && normal.Equals(Vector3.Zero) && tangent.Equals(Vector3.Zero)) continue;
                WriteVector(output, position);
                WriteVector(output, normal);
                WriteVector(output, tangent);
                WriteInt32LE(output, v);
                starts[s + 1]++;
            }
        }
        long end = output.Position;
        output.Position = countPosition;
        WriteInt32LE(output, starts[^1]);
        output.Position = end;
        WriteInt32LE(output, shapes.Length);
        for (int i = 0; i < shapes.Length; i++)
        {
            WriteInt32LE(output, starts[i]);
            WriteInt32LE(output, starts[i + 1] - starts[i]);
            output.WriteByte(shapes[i].Normals == null ? (byte)0 : (byte)1);
            output.WriteByte(shapes[i].Tangents == null ? (byte)0 : (byte)1);
            AlignStream4(output);
        }
        WriteInt32LE(output, shapes.Length);
        for (int i = 0; i < shapes.Length; i++)
        {
            WriteAlignedStringLE(output, shapes[i].Name);
            WriteUInt32LE(output, UnityHash(shapes[i].Name));
            WriteInt32LE(output, i);
            WriteInt32LE(output, 1);
        }
        WriteInt32LE(output, shapes.Length);
        // A unit glTF morph influence is a 100% Unity blend-shape frame.
        foreach (var _ in shapes) WriteFloatLE(output, 100f);
    }

    private static float UvMetric(MeshReplacementSpec spec, float[]? uv)
    {
        if (uv == null) return 0;
        double surface = 0, area = 0;
        for (int i = 0; i < spec.Indices.Length; i += 3)
        {
            int a = (int)spec.Indices[i], b = (int)spec.Indices[i + 1], c = (int)spec.Indices[i + 2];
            var origin = VectorAt(spec.Positions, a);
            var ab = VectorAt(spec.Positions, b) - origin;
            var ac = VectorAt(spec.Positions, c) - origin;
            double x = ab.Y * ac.Z - ab.Z * ac.Y, y = ab.Z * ac.X - ab.X * ac.Z, z = ab.X * ac.Y - ab.Y * ac.X;
            surface += Math.Sqrt(x * x + y * y + z * z);
            area += Math.Abs((uv[2*b] - uv[2*a]) * (uv[2*c+1] - uv[2*a+1]) - (uv[2*c] - uv[2*a]) * (uv[2*b+1] - uv[2*a+1]));
        }
        return area > 0 ? (float)Math.Sqrt(surface / area) : 0;
    }

    private static void ValidateGeometry(MeshReplacementSpec spec)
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
                if (weight < 0) throw new InvalidDataException("Negative skin weight.");
                sum += weight;
            }
            if (Math.Abs(sum - 1) > 1e-5) throw new InvalidDataException("Skin weights must sum to one per vertex.");
        }
    }

    private static void VerifyDeformation(Mesh mesh, MeshReplacementSpec expected)
    {
        for (int i = 0; i < 8; i++)
            if (!mesh.GetUV(i).AsSpan().SequenceEqual(expected.GetUV(i)))
                throw new InvalidDataException($"Edited UV{i} failed read-back verification.");
        var skin = BuildSkin(expected, mesh);
        if (!skin.Poses.AsSpan().SequenceEqual(mesh.m_BindPose) || !skin.BoneHashes.AsSpan().SequenceEqual(mesh.m_BoneNameHashes)
            || !skin.VariableWeights.AsSpan().SequenceEqual(mesh.m_VariableBoneCountWeights))
            throw new InvalidDataException("Edited bind poses, joint hashes or variable weights changed on read-back.");
        if (expected.BoneWeights != null)
        {
            if (mesh.m_Skin?.Length != expected.VertexCount) throw new InvalidDataException("Edited skin vertex count changed on read-back.");
            for (int v = 0; v < expected.VertexCount; v++)
            {
                var actual = mesh.m_Skin[v];
                bool variable = skin.VariableWeights.Length != 0;
                int count = variable
                    ? checked((int)(skin.VariableWeights[v + 1] - skin.VariableWeights[v]))
                    : 4;
                for (int j = 0; j < count; j++)
                {
                    int start = variable ? checked((int)skin.VariableWeights[v] + j) : v * 4 + j;
                    uint joint = variable ? skin.VariableWeights[start] & 0xFFFFu : skin.IndexData[start];
                    float weight = variable ? (skin.VariableWeights[start] >> 16) / 65535f : expected.BoneWeights[start];
                    if (actual.boneIndex[j] != joint || MathF.Abs(actual.weight[j] - weight) > 1e-5f)
                        throw new InvalidDataException($"Edited skin weight changed at vertex {v}.");
                }
            }
        }
        var shapes = mesh.m_Shapes;
        if (shapes == null || shapes.channels.Length != expected.BlendShapes.Length
            || shapes.shapes.Length != shapes.channels.Length || shapes.fullWeights.Length != shapes.channels.Length)
            throw new InvalidDataException("Edited blend shape count changed on read-back.");
        int cursor = 0;
        for (int i = 0; i < shapes.channels.Length; i++)
        {
            var channel = shapes.channels[i];
            var frame = shapes.shapes[i];
            var shape = expected.BlendShapes[i];
            if (channel.name != shape.Name || channel.nameHash != UnityHash(shape.Name)
                || channel.frameIndex != i || channel.frameCount != 1 || shapes.fullWeights[i] != 100f
                || frame.firstVertex != cursor || frame.hasNormals != (shape.Normals != null) || frame.hasTangents != (shape.Tangents != null))
                throw new InvalidDataException($"Edited blend shape '{shape.Name}' changed on read-back.");
            for (int v = 0; v < expected.VertexCount; v++)
            {
                var p = VectorAt(shape.Positions, v);
                var n = VectorAt(shape.Normals, v);
                var t = VectorAt(shape.Tangents, v);
                if (p.Equals(Vector3.Zero) && n.Equals(Vector3.Zero) && t.Equals(Vector3.Zero)) continue;
                if (cursor >= shapes.vertices.Length) throw new InvalidDataException("Missing blend shape delta.");
                var delta = shapes.vertices[cursor++];
                if (delta.index != v || !delta.vertex.Equals(p) || !delta.normal.Equals(n) || !delta.tangent.Equals(t))
                    throw new InvalidDataException($"Edited blend shape '{shape.Name}' has an invalid delta at vertex {v}.");
            }
            if (frame.firstVertex + frame.vertexCount != cursor) throw new InvalidDataException("Blend shape range mismatch.");
        }
        if (cursor != shapes.vertices.Length) throw new InvalidDataException("Unreferenced blend shape deltas.");
    }
}
