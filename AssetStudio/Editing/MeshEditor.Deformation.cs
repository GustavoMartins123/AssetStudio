#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using static AssetStudio.Editing.MeshPayloadBuilder;

namespace AssetStudio.Editing;

public static partial class MeshEditor
{
    private sealed record SkinPayload(
        Matrix4x4[] Poses, uint[] BoneHashes, uint RootHash, Vector3[] Min, Vector3[] Max,
        uint[] IndexData, uint[] VariableWeights, float[] TopWeights);

    private readonly record struct ShapeV41Header(
        string Name,
        uint FirstVertex,
        uint VertexCount,
        Vector3 AabbMinDelta,
        Vector3 AabbMaxDelta,
        bool HasNormals,
        bool HasTangents);

    private readonly record struct ShapeV41Vertex(
        Vector3 Vertex,
        Vector3 Normal,
        Vector3 Tangent,
        uint Index);

    // Non-optimized Unity rigs store the authoritative slot order on SkinnedMeshRenderer.m_Bones.
    private static uint[]? TryReadRendererSlots(
        Stream cabStream,
        SerializedFile serializedFile,
        IReadOnlyList<ObjectInfo> objectList,
        ObjectInfo targetInfo,
        int boneCount)
    {
        var objects = objectList.ToDictionary(info => info.m_PathID);
        using var sub = new SubStream(cabStream, 0, cabStream.Length, leaveOpen: true);
        using var file = FileReader.OpenPlain("rig.assets", sub);
        file.Endian = serializedFile.header.m_Endianess != 0 ? EndianType.BigEndian : EndianType.LittleEndian;
        ObjectReader Reader<T>(PPtr<T> pointer, ClassIDType type) where T : AssetStudio.Object
        {
            if (pointer.m_FileID != 0 || !objects.TryGetValue(pointer.m_PathID, out var info)
                || (info.classID != (int)type && !(type == ClassIDType.Transform && info.classID == (int)ClassIDType.RectTransform)))
                throw new InvalidDataException($"Cannot resolve rig {type} reference {pointer.m_FileID}:{pointer.m_PathID} in this file.");
            return new ObjectReader(file, serializedFile, info);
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
        foreach (var info in objectList)
        {
            if (info.classID != (int)ClassIDType.SkinnedMeshRenderer) continue;
            var renderer = new SkinnedMeshRenderer(new ObjectReader(file, serializedFile, info));
            if (renderer.IsTruncated) throw new InvalidDataException("Cannot establish slot order for a truncated skinned renderer.");
            if (renderer.m_Mesh.m_FileID != 0 || renderer.m_Mesh.m_PathID != targetInfo.m_PathID) continue;
            if (renderer.m_Bones.Length != boneCount) throw new InvalidDataException("Renderer bone and bind pose counts differ.");
            var order = renderer.m_Bones.Select(BoneHash).ToArray();
            if (slots != null && !slots.SequenceEqual(order))
                throw new InvalidDataException("Renderers of this mesh have conflicting skeletons.");
            slots = order;
        }
        return slots;
    }

    private static uint[]? TryReadRendererSlotsFromLoadedFile(Mesh mesh, int boneCount)
    {
        var sf = mesh.assetsFile;
        if (sf == null || sf.Objects == null) return null;
        uint[]? slots = null;
        foreach (var renderer in sf.Objects.OfType<SkinnedMeshRenderer>())
        {
            if (renderer.IsTruncated)
                throw new InvalidDataException("Cannot establish slot order for a truncated skinned renderer.");
            if (renderer.m_Mesh.m_FileID != 0 || renderer.m_Mesh.m_PathID != mesh.m_PathID) continue;
            if (renderer.m_Bones.Length != boneCount)
                throw new InvalidDataException("Renderer bone and bind pose counts differ.");
            var order = new uint[boneCount];
            for (int i = 0; i < boneCount; i++)
            {
                var path = new Stack<string>();
                var visited = new HashSet<long>();
                var bone = renderer.m_Bones[i];
                while (!bone.IsNull)
                {
                    if (bone.m_FileID != 0 || !visited.Add(bone.m_PathID))
                        throw new InvalidDataException("Rig transform hierarchy is cyclic or external.");
                    if (!bone.TryGet(out var transform) || !transform.m_GameObject.TryGet(out var go))
                        throw new InvalidDataException($"Cannot resolve rig Transform/GameObject {bone.m_FileID}:{bone.m_PathID} in this file.");
                    if (string.IsNullOrWhiteSpace(go.m_Name) || go.m_Name.Contains('/'))
                        throw new InvalidDataException("Invalid name in the Unity rig hierarchy.");
                    path.Push(go.m_Name);
                    bone = transform.m_Father;
                }
                if (path.Count == 0) throw new InvalidDataException("The renderer has a null bone slot.");
                order[i] = UnityHash(string.Join("/", path));
            }
            if (slots != null && !slots.SequenceEqual(order))
                throw new InvalidDataException("Renderers of this mesh have conflicting skeletons.");
            slots = order;
        }
        return slots;
    }

    private static SkinPayload BuildSkin(
        MeshReplacementSpec spec,
        Mesh current,
        UnityFormatProfile profile,
        Stream? cabStream = null,
        SerializedFile? serializedFile = null,
        IReadOnlyList<ObjectInfo>? objectList = null,
        ObjectInfo? targetInfo = null,
        uint[]? preResolvedRendererHashes = null)
    {
        int bones = spec.BindPoses.Length;
        int oldBones = current.m_BindPose?.Length ?? 0;
        if (oldBones > 0 && bones != oldBones)
            throw new InvalidDataException($"The replacement has {bones} joints, but the target renderer expects {oldBones}.");
        if (bones == 0) return new([], [], 0, [], [], [], [], []);
        var hashes = new uint[bones];
        var poses = new Matrix4x4[bones];
        var destinations = new int[bones];
        var paths = new Dictionary<uint, int>();
        var sourceHashes = current.m_BoneNameHashes;
        if (oldBones > 0 && sourceHashes.Length == 0)
        {
            if (preResolvedRendererHashes != null)
            {
                sourceHashes = preResolvedRendererHashes;
            }
            else if (cabStream != null && serializedFile != null && objectList != null && targetInfo != null)
            {
                var resolved = TryReadRendererSlots(cabStream, serializedFile, objectList, targetInfo, oldBones);
                if (resolved != null)
                {
                    sourceHashes = resolved;
                }
                else if (profile.HasMeshBindPoseHashes)
                {
                    throw new InvalidDataException("Mesh has no local renderer or bone hashes to establish joint order.");
                }
            }
        }
        for (int i = 0; i < sourceHashes.Length; i++)
            if (!paths.TryAdd(sourceHashes[i], i))
                throw new InvalidDataException("Duplicate Unity bone hashes prevent a unique joint mapping.");
        if (oldBones != 0 && paths.Count != bones && (profile.HasMeshBindPoseHashes || sourceHashes.Length > 0))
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
        var topWeights = variable ? new float[indexData.Length] : spec.BoneWeights!;
        // Unity's variable-weight table is a CSR payload. The first
        // vertexCount+1 words are absolute offsets into the same array, followed
        // by one packed (UNorm16 weight, UInt16 joint) word per influence.
        var variableWeights = variable
            ? new List<uint>(new uint[checked(spec.VertexCount + 1)])
            : [];
        var min = new Vector3[bones];
        var max = new Vector3[bones];
        var hasBounds = new bool[bones];
        Span<float> ranked = stackalloc float[4];
        for (int v = 0; v < spec.VertexCount; v++)
        {
            int row = v * spec.InfluencesPerVertex;
            float x = spec.Positions[v * 3], y = spec.Positions[v * 3 + 1], z = spec.Positions[v * 3 + 2];
            if (variable) variableWeights[v] = checked((uint)variableWeights.Count);
            ranked.Clear();
            for (int j = row; j < row + spec.InfluencesPerVertex; j++)
            {
                int bone = destinations[spec.BoneIndices![j]];
                float weight = spec.BoneWeights![j];
                if (!variable && j - row < 4) indexData[v * 4 + (j - row)] = (uint)bone;
                if (weight == 0) continue;
                if (variable)
                {
                    if ((uint)bone > ushort.MaxValue)
                        throw new InvalidDataException($"Bone index {bone} exceeds Unity's UInt16 variable-weight format.");
                    uint quantized = checked((uint)MathF.Round(weight * 65535f));
                    variableWeights.Add((quantized << 16) | (uint)bone);
                    // Keep stable source order on ties. The variable table is never truncated.
                    int insert = 0;
                    while (insert < 4 && ranked[insert] >= weight) insert++;
                    if (insert < 4)
                    {
                        for (int k = 3; k > insert; k--)
                        {
                            ranked[k] = ranked[k - 1];
                            indexData[v * 4 + k] = indexData[v * 4 + k - 1];
                        }
                        ranked[insert] = weight;
                        indexData[v * 4 + insert] = (uint)bone;
                    }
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
                variableWeights[v + 1] = checked((uint)variableWeights.Count);
                float topTotal = ranked[0] + ranked[1] + ranked[2] + ranked[3];
                for (int slot = 0; slot < 4; slot++)
                    topWeights[v * 4 + slot] = ranked[slot] / topTotal;
            }
        }
        return new(poses, hashes, rootHash, min, max, indexData, variableWeights.ToArray(), topWeights);
    }

    private static void WriteTopLevelSkin(Stream output, MeshReplacementSpec spec, SkinPayload skin, bool isBigEndian)
    {
        if (spec.BoneWeights == null || skin.Poses.Length == 0)
        {
            EndianWriteHelper.WriteInt32(output, 0, isBigEndian);
            return;
        }

        EndianWriteHelper.WriteInt32(output, spec.VertexCount, isBigEndian);
        for (int v = 0; v < spec.VertexCount; v++)
        {
            int baseIdx = v * 4;
            for (int j = 0; j < 4; j++)
            {
                EndianWriteHelper.WriteSingle(output, skin.TopWeights[baseIdx + j], isBigEndian);
            }
            for (int j = 0; j < 4; j++)
            {
                EndianWriteHelper.WriteInt32(output, checked((int)skin.IndexData[baseIdx + j]), isBigEndian);
            }
        }
    }

    private static void WriteGeometryField(
        MemoryStream output,
        string field,
        MeshReplacementSpec spec,
        SkinPayload skin,
        UnityFormatProfile profile,
        bool isBigEndian)
    {
        switch (field)
        {
            case "m_Shapes":
                if (profile.HasMeshBlendShapesV43)
                {
                    WriteShapesV43(output, spec, isBigEndian);
                }
                else
                {
                    WriteShapesV41Combined(output, spec, perElementAlign: false, isBigEndian);
                }
                break;
            case "m_Skin":
                WriteTopLevelSkin(output, spec, skin, isBigEndian);
                break;
            case "m_BindPose":
                EndianWriteHelper.WriteInt32(output, skin.Poses.Length, isBigEndian);
                foreach (var pose in skin.Poses)
                    for (int row = 0; row < 4; row++)
                        for (int column = 0; column < 4; column++)
                            EndianWriteHelper.WriteSingle(output, pose[row, column], isBigEndian);
                break;
            case "m_BoneNameHashes":
            case "m_VariableBoneCountWeights":
                var values = field == "m_BoneNameHashes" ? skin.BoneHashes : skin.VariableWeights;
                EndianWriteHelper.WriteInt32(output, values.Length, isBigEndian);
                foreach (uint value in values) EndianWriteHelper.WriteUInt32(output, value, isBigEndian);
                break;
            case "m_RootBoneNameHash":
                EndianWriteHelper.WriteUInt32(output, skin.RootHash, isBigEndian);
                break;
            case "m_BonesAABB":
                EndianWriteHelper.WriteInt32(output, skin.Poses.Length, isBigEndian);
                for (int i = 0; i < skin.Poses.Length; i++)
                {
                    WriteVector(output, skin.Min[i], isBigEndian);
                    WriteVector(output, skin.Max[i], isBigEndian);
                }
                break;
            case "m_BakedConvexCollisionMesh":
            case "m_BakedTriangleCollisionMesh":
                EndianWriteHelper.WriteInt32(output, 0, isBigEndian);
                break;
            case "m_MeshMetrics[0]":
            case "m_MeshMetrics[1]":
                EndianWriteHelper.WriteSingle(output, UvMetric(spec, field == "m_MeshMetrics[0]" ? spec.UV0 : spec.UV1), isBigEndian);
                break;
            default:
                throw new InvalidDataException($"Unknown geometry field '{field}'.");
        }
    }

    private static void WriteVector(Stream output, Vector3 value, bool isBigEndian)
    {
        EndianWriteHelper.WriteSingle(output, value.X, isBigEndian);
        EndianWriteHelper.WriteSingle(output, value.Y, isBigEndian);
        EndianWriteHelper.WriteSingle(output, value.Z, isBigEndian);
    }

    private static void WriteStreamAlignedString(Stream output, string value, bool isBigEndian)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        EndianWriteHelper.WriteInt32(output, utf8.Length, isBigEndian);
        if (utf8.Length > 0)
        {
            output.Write(utf8);
            EndianWriteHelper.WriteAlign4(output);
        }
    }

    private static Vector3 VectorAt(float[]? data, int v) =>
        data == null ? Vector3.Zero : new Vector3(data[3 * v], data[3 * v + 1], data[3 * v + 2]);

    private static (List<ShapeV41Header> Headers, List<ShapeV41Vertex> Vertices) CollectBlendShapeDataV41(MeshReplacementSpec spec)
    {
        var shapes = spec.BlendShapes;
        var headers = new List<ShapeV41Header>(shapes.Length);
        var vertices = new List<ShapeV41Vertex>();
        for (int s = 0; s < shapes.Length; s++)
        {
            var shape = shapes[s];
            uint firstVertex = checked((uint)vertices.Count);
            Vector3 minDelta = Vector3.Zero;
            Vector3 maxDelta = Vector3.Zero;
            for (int v = 0; v < spec.VertexCount; v++)
            {
                var position = VectorAt(shape.Positions, v);
                var normal = VectorAt(shape.Normals, v);
                var tangent = VectorAt(shape.Tangents, v);
                if (position.Equals(Vector3.Zero) && normal.Equals(Vector3.Zero) && tangent.Equals(Vector3.Zero)) continue;
                minDelta = new Vector3(
                    MathF.Min(minDelta.X, position.X),
                    MathF.Min(minDelta.Y, position.Y),
                    MathF.Min(minDelta.Z, position.Z));
                maxDelta = new Vector3(
                    MathF.Max(maxDelta.X, position.X),
                    MathF.Max(maxDelta.Y, position.Y),
                    MathF.Max(maxDelta.Z, position.Z));
                vertices.Add(new ShapeV41Vertex(position, normal, tangent, checked((uint)v)));
            }
            uint vertexCount = checked((uint)vertices.Count - firstVertex);
            headers.Add(new ShapeV41Header(
                shape.Name,
                firstVertex,
                vertexCount,
                minDelta,
                maxDelta,
                shape.Normals != null,
                shape.Tangents != null));
        }
        return (headers, vertices);
    }

    private static void WriteShapesV41Headers(
        Stream output,
        MeshReplacementSpec spec,
        bool perElementAlign,
        bool isBigEndian,
        bool alignAfterArray = true)
    {
        var (headers, _) = CollectBlendShapeDataV41(spec);
        EndianWriteHelper.WriteInt32(output, headers.Count, isBigEndian);
        foreach (var header in headers)
        {
            WriteStreamAlignedString(output, header.Name, isBigEndian);
            EndianWriteHelper.WriteUInt32(output, header.FirstVertex, isBigEndian);
            EndianWriteHelper.WriteUInt32(output, header.VertexCount, isBigEndian);
            WriteVector(output, header.AabbMinDelta, isBigEndian);
            WriteVector(output, header.AabbMaxDelta, isBigEndian);
            output.WriteByte(header.HasNormals ? (byte)1 : (byte)0);
            output.WriteByte(header.HasTangents ? (byte)1 : (byte)0);
            if (perElementAlign)
            {
                EndianWriteHelper.WriteAlign4(output);
            }
        }
        if (alignAfterArray)
        {
            EndianWriteHelper.WriteAlign4(output);
        }
    }

    private static void WriteShapesV41Vertices(Stream output, MeshReplacementSpec spec, bool isBigEndian)
    {
        var (_, vertices) = CollectBlendShapeDataV41(spec);
        EndianWriteHelper.WriteInt32(output, vertices.Count, isBigEndian);
        foreach (var delta in vertices)
        {
            WriteVector(output, delta.Vertex, isBigEndian);
            WriteVector(output, delta.Normal, isBigEndian);
            WriteVector(output, delta.Tangent, isBigEndian);
            EndianWriteHelper.WriteUInt32(output, delta.Index, isBigEndian);
        }
    }

    private static void WriteShapesV41Combined(
        Stream output,
        MeshReplacementSpec spec,
        bool perElementAlign,
        bool isBigEndian,
        bool alignAfterShapesArray = true)
    {
        WriteShapesV41Headers(output, spec, perElementAlign, isBigEndian, alignAfterShapesArray);
        WriteShapesV41Vertices(output, spec, isBigEndian);
    }

    private static void WriteShapesV43(MemoryStream output, MeshReplacementSpec spec, bool isBigEndian)
    {
        var shapes = spec.BlendShapes;
        long countPosition = output.Position;
        EndianWriteHelper.WriteInt32(output, 0, isBigEndian);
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
                WriteVector(output, position, isBigEndian);
                WriteVector(output, normal, isBigEndian);
                WriteVector(output, tangent, isBigEndian);
                EndianWriteHelper.WriteInt32(output, v, isBigEndian);
                starts[s + 1]++;
            }
        }
        long end = output.Position;
        output.Position = countPosition;
        EndianWriteHelper.WriteInt32(output, starts[^1], isBigEndian);
        output.Position = end;
        EndianWriteHelper.WriteInt32(output, shapes.Length, isBigEndian);
        for (int i = 0; i < shapes.Length; i++)
        {
            EndianWriteHelper.WriteInt32(output, starts[i], isBigEndian);
            EndianWriteHelper.WriteInt32(output, starts[i + 1] - starts[i], isBigEndian);
            output.WriteByte(shapes[i].Normals == null ? (byte)0 : (byte)1);
            output.WriteByte(shapes[i].Tangents == null ? (byte)0 : (byte)1);
            EndianWriteHelper.WriteAlign4(output);
        }
        EndianWriteHelper.WriteInt32(output, shapes.Length, isBigEndian);
        for (int i = 0; i < shapes.Length; i++)
        {
            EndianWriteHelper.WriteAlignedString(output, shapes[i].Name, isBigEndian);
            EndianWriteHelper.WriteUInt32(output, UnityHash(shapes[i].Name), isBigEndian);
            EndianWriteHelper.WriteInt32(output, i, isBigEndian);
            EndianWriteHelper.WriteInt32(output, 1, isBigEndian);
        }
        EndianWriteHelper.WriteInt32(output, shapes.Length, isBigEndian);
        // A unit glTF morph influence is a 100% Unity blend-shape frame.
        foreach (var _ in shapes) EndianWriteHelper.WriteSingle(output, 100f, isBigEndian);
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

    private static void VerifyDeformation(Mesh mesh, MeshReplacementSpec expected, UnityFormatProfile profile)
    {
        uint[]? preResolvedRendererHashes = !profile.HasMeshBindPoseHashes && (mesh.m_BindPose?.Length ?? 0) > 0
            ? TryReadRendererSlotsFromLoadedFile(mesh, mesh.m_BindPose!.Length)
            : null;
        var skin = BuildSkin(expected, mesh, profile, preResolvedRendererHashes: preResolvedRendererHashes);

        bool bindPosesMatch = skin.Poses.Length == 0
            ? (mesh.m_BindPose?.Length ?? 0) == 0
            : mesh.m_BindPose != null && skin.Poses.AsSpan().SequenceEqual(mesh.m_BindPose);
        if (!bindPosesMatch
            || (profile.HasMeshBindPoseHashes && !skin.BoneHashes.AsSpan().SequenceEqual(mesh.m_BoneNameHashes))
            || (profile.HasMeshBonesAabb && !skin.VariableWeights.AsSpan().SequenceEqual(mesh.m_VariableBoneCountWeights)))
            throw new InvalidDataException("Edited bind poses, joint hashes or variable weights changed on read-back.");

        if (expected.BoneWeights != null)
        {
            if (mesh.m_Skin?.Length != expected.VertexCount) throw new InvalidDataException("Edited skin vertex count changed on read-back.");
            var weightFormat = profile.HasMeshTopLevelSkin
                ? MeshHelper.VertexFormat.Float
                : MeshHelper.ToVertexFormat(mesh.m_VertexData!.m_Channels[12].format, mesh.version);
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
                    if (actual.boneIndex[j] != joint || !float.IsFinite(actual.weight[j])
                        || actual.weight[j] != (variable ? weight : StoredValue(weight, weightFormat)))
                        throw new InvalidDataException($"Edited skin weight changed at vertex {v}.");
                }
            }
        }
        else if ((mesh.m_Skin?.Length ?? 0) != 0)
        {
            throw new InvalidDataException("Unexpected skin weights present on unskinned mesh read-back.");
        }

        if (!profile.HasMeshBlendShapes)
        {
            if (expected.BlendShapes.Length != 0 || mesh.m_Shapes != null)
                throw new InvalidDataException("Unexpected blend shape data on Unity < 4.1 mesh.");
            return;
        }

        if (!profile.HasMeshBlendShapesV43)
        {
            VerifyShapesV41(mesh, expected, profile);
            return;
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

    private static void VerifyShapesV41(Mesh mesh, MeshReplacementSpec expected, UnityFormatProfile profile)
    {
        var (expectedHeaders, expectedVertices) = CollectBlendShapeDataV41(expected);
        if (mesh.assetsFile?.reader == null)
        {
            if (expectedHeaders.Count != 0)
                throw new InvalidDataException("Cannot verify Unity 4.1-4.2 blend shapes without raw serialized data.");
            return;
        }

        byte[] raw = mesh.GetRawData();
        var typeTree = mesh.serializedType?.m_Type;
        List<ShapeV41Header> actualHeaders;
        List<ShapeV41Vertex> actualVertices;

        if (typeTree?.m_Nodes is { Count: > 0 })
        {
            ReadShapesV41FromTypeTree(mesh, raw, typeTree, profile, out actualHeaders, out actualVertices);
        }
        else
        {
            ReadShapesV41FromBinary(raw, profile, out actualHeaders, out actualVertices);
        }

        if (actualHeaders.Count != expectedHeaders.Count || actualVertices.Count != expectedVertices.Count)
            throw new InvalidDataException("Edited Unity 4.1-4.2 blend shape count changed on read-back.");
        for (int i = 0; i < expectedHeaders.Count; i++)
        {
            if (actualHeaders[i] != expectedHeaders[i])
                throw new InvalidDataException($"Edited Unity 4.1-4.2 blend shape '{expectedHeaders[i].Name}' changed on read-back.");
        }
        for (int i = 0; i < expectedVertices.Count; i++)
        {
            if (actualVertices[i] != expectedVertices[i])
                throw new InvalidDataException($"Edited Unity 4.1-4.2 blend shape delta {i} changed on read-back.");
        }
    }

    private static void ReadShapesV41FromBinary(
        byte[] raw,
        UnityFormatProfile profile,
        out List<ShapeV41Header> headers,
        out List<ShapeV41Vertex> vertices)
    {
        using var ms = new ReadOnlyMemoryStream(raw);
        using var br = new EndianBinaryReader(ms, profile.IsBigEndian ? EndianType.BigEndian : EndianType.LittleEndian);
        int editorPrefix = GetBinaryEditorExtensionPrefixByteSize(profile);
        if (editorPrefix > 0) SkipChecked(ms, editorPrefix);
        int nameLen = br.ReadInt32();
        SkipChecked(ms, nameLen);
        AlignReader4(ms);
        int subCount = br.ReadInt32();
        SkipChecked(ms, checked((long)subCount * 44));

        int shapeCount = br.ReadInt32();
        if (shapeCount < 0 || (long)shapeCount * 38L > ms.Length - ms.Position)
            throw new InvalidDataException($"Invalid Unity 4.1-4.2 blend shape count {shapeCount}.");
        headers = new List<ShapeV41Header>(shapeCount);
        for (int i = 0; i < shapeCount; i++)
        {
            string name = br.ReadAlignedString();
            uint firstVertex = br.ReadUInt32();
            uint vertexCount = br.ReadUInt32();
            var minDelta = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            var maxDelta = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            bool hasNormals = br.ReadBoolean();
            bool hasTangents = br.ReadBoolean();
            headers.Add(new ShapeV41Header(name, firstVertex, vertexCount, minDelta, maxDelta, hasNormals, hasTangents));
        }
        AlignReader4(ms);

        int vertexDeltaCount = br.ReadInt32();
        if (vertexDeltaCount < 0 || (long)vertexDeltaCount * 40L > ms.Length - ms.Position)
            throw new InvalidDataException($"Invalid Unity 4.1-4.2 blend shape vertex count {vertexDeltaCount}.");
        vertices = new List<ShapeV41Vertex>(vertexDeltaCount);
        for (int i = 0; i < vertexDeltaCount; i++)
        {
            var vertex = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            var normal = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            var tangent = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            uint index = br.ReadUInt32();
            vertices.Add(new ShapeV41Vertex(vertex, normal, tangent, index));
        }
    }

    private static void ReadShapesV41FromTypeTree(
        Mesh mesh,
        byte[] raw,
        TypeTree typeTree,
        UnityFormatProfile profile,
        out List<ShapeV41Header> headers,
        out List<ShapeV41Vertex> vertices)
    {
        headers = new List<ShapeV41Header>();
        vertices = new List<ShapeV41Vertex>();
        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
        var localInfo = new ObjectInfo
        {
            byteStart = 0,
            byteSize = checked((uint)raw.Length),
            classID = (int)ClassIDType.Mesh,
            m_PathID = mesh.m_PathID,
            serializedType = mesh.serializedType
        };

        using var ms = new ReadOnlyMemoryStream(raw);
        using var fr = FileReader.OpenPlain("verify-shapes.assets", ms);
        fr.Endian = profile.IsBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        var reader = new ObjectReader(fr, mesh.assetsFile, localInfo);
        reader.Reset();

        for (int i = 1; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.m_Name == "m_Shapes")
            {
                if (i + 1 < nodes.Count && nodes[i + 1].m_Type == "Array")
                {
                    ReadV41ShapeHeaderArrayFromTypeTree(nodes, nextSibling, reader, ref i, headers);
                }
                else
                {
                    int end = nextSibling[i];
                    for (int c = i + 1; c < end; c++)
                    {
                        var child = nodes[c];
                        if (child.m_Name is "shapes" or "m_Shapes")
                        {
                            ReadV41ShapeHeaderArrayFromTypeTree(nodes, nextSibling, reader, ref c, headers);
                        }
                        else if (child.m_Name is "vertices" or "m_ShapeVertices")
                        {
                            ReadV41ShapeVertexArrayFromTypeTree(nodes, nextSibling, reader, ref c, vertices);
                        }
                        else
                        {
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        }
                    }
                    if ((node.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                    i = end - 1;
                }
            }
            else if (node.m_Name == "m_ShapeVertices")
            {
                ReadV41ShapeVertexArrayFromTypeTree(nodes, nextSibling, reader, ref i, vertices);
            }
            else
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
            }
        }
    }

    private static void ReadV41ShapeHeaderArrayFromTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int index,
        List<ShapeV41Header> output)
    {
        var root = nodes[index];
        int arrayIdx = index + 1;
        int elemIdx = arrayIdx + 2;
        bool rootAlign = (root.m_MetaFlag & 0x4000) != 0;
        bool arrayAlign = arrayIdx < nextSibling[index] && (nodes[arrayIdx].m_MetaFlag & 0x4000) != 0;
        bool elemAlign = elemIdx < nextSibling[index] && (nodes[elemIdx].m_MetaFlag & 0x4000) != 0;
        int elemEnd = elemIdx < nextSibling[index] ? nextSibling[elemIdx] : nextSibling[index];

        int count = reader.ReadInt32();
        reader.CheckArrayLength(count, 38);
        for (int n = 0; n < count; n++)
        {
            string name = string.Empty;
            uint firstVertex = 0, vertexCount = 0;
            Vector3 minDelta = Vector3.Zero, maxDelta = Vector3.Zero;
            bool hasNormals = false, hasTangents = false;
            for (int c = elemIdx + 1; c < elemEnd; c++)
            {
                var field = nodes[c];
                switch (field.m_Name)
                {
                    case "name":
                        name = reader.ReadAlignedString();
                        c = nextSibling[c] - 1;
                        break;
                    case "firstVertex":
                        firstVertex = reader.ReadUInt32();
                        if ((field.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        c = nextSibling[c] - 1;
                        break;
                    case "vertexCount":
                        vertexCount = reader.ReadUInt32();
                        if ((field.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        c = nextSibling[c] - 1;
                        break;
                    case "aabbMinDelta":
                        minDelta = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                        if ((field.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        c = nextSibling[c] - 1;
                        break;
                    case "aabbMaxDelta":
                        maxDelta = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                        if ((field.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        c = nextSibling[c] - 1;
                        break;
                    case "hasNormals":
                        hasNormals = reader.ReadBoolean();
                        if ((field.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        c = nextSibling[c] - 1;
                        break;
                    case "hasTangents":
                        hasTangents = reader.ReadBoolean();
                        if ((field.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        c = nextSibling[c] - 1;
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        break;
                }
            }
            if (elemAlign) reader.AlignStream();
            output.Add(new ShapeV41Header(name, firstVertex, vertexCount, minDelta, maxDelta, hasNormals, hasTangents));
        }
        if (arrayAlign || rootAlign) reader.AlignStream();
        index = nextSibling[index] - 1;
    }

    private static void ReadV41ShapeVertexArrayFromTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int index,
        List<ShapeV41Vertex> output)
    {
        var root = nodes[index];
        int arrayIdx = index + 1;
        int elemIdx = arrayIdx + 2;
        bool rootAlign = (root.m_MetaFlag & 0x4000) != 0;
        bool arrayAlign = arrayIdx < nextSibling[index] && (nodes[arrayIdx].m_MetaFlag & 0x4000) != 0;
        bool elemAlign = elemIdx < nextSibling[index] && (nodes[elemIdx].m_MetaFlag & 0x4000) != 0;
        int elemEnd = elemIdx < nextSibling[index] ? nextSibling[elemIdx] : nextSibling[index];

        int count = reader.ReadInt32();
        reader.CheckArrayLength(count, 40);
        for (int n = 0; n < count; n++)
        {
            Vector3 vertex = Vector3.Zero, normal = Vector3.Zero, tangent = Vector3.Zero;
            uint vertIndex = 0;
            for (int c = elemIdx + 1; c < elemEnd; c++)
            {
                var field = nodes[c];
                switch (field.m_Name)
                {
                    case "vertex":
                        vertex = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                        if ((field.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        c = nextSibling[c] - 1;
                        break;
                    case "normal":
                        normal = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                        if ((field.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        c = nextSibling[c] - 1;
                        break;
                    case "tangent":
                        tangent = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                        if ((field.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        c = nextSibling[c] - 1;
                        break;
                    case "index":
                        vertIndex = reader.ReadUInt32();
                        if ((field.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        c = nextSibling[c] - 1;
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        break;
                }
            }
            if (elemAlign) reader.AlignStream();
            output.Add(new ShapeV41Vertex(vertex, normal, tangent, vertIndex));
        }
        if (arrayAlign || rootAlign) reader.AlignStream();
        index = nextSibling[index] - 1;
    }
}
