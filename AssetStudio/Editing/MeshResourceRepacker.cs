#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio.Editing;

internal sealed record MeshVertexChannelLayout(
    int Index, byte Stream, byte Offset, byte Format, byte Dimension);

internal sealed record MeshVertexStreamLayout(
    int Index, uint Offset, uint Stride, uint ChannelMask, ulong ByteSize);

internal sealed record MeshVertexLayout(
    uint VertexCount,
    IReadOnlyList<MeshVertexChannelLayout> Channels,
    IReadOnlyList<MeshVertexStreamLayout> Streams,
    int InlineDataSize,
    string StreamPath,
    long StreamOffset,
    uint StreamSize)
{
    internal static MeshVertexLayout From(Mesh mesh)
    {
        var vertexData = mesh.m_VertexData
            ?? throw new InvalidDataException("Mesh has no explicit m_VertexData layout.");
        var channels = vertexData.m_Channels
            .Select((c, i) => new MeshVertexChannelLayout(i, c.stream, c.offset, c.format, c.dimension))
            .ToArray();
        var streams = vertexData.m_Streams
            .Select((s, i) => new MeshVertexStreamLayout(i, s.offset, s.stride, s.channelMask,
                checked((ulong)vertexData.m_VertexCount * s.stride)))
            .ToArray();
        var layout = new MeshVertexLayout(
            vertexData.m_VertexCount,
            channels,
            streams,
            vertexData.m_DeferredDataOffset >= 0 ? vertexData.m_DeferredDataByteSize : vertexData.m_DataSize.Length,
            mesh.m_StreamData?.path ?? string.Empty,
            mesh.m_StreamData?.offset ?? 0,
            mesh.m_StreamData?.size ?? 0);
        layout.Validate(mesh.version);
        return layout;
    }

    internal void Validate(int[] version)
    {
        var occupied = new HashSet<(int Stream, int Offset)>();
        foreach (var channel in Channels.Where(c => c.Dimension > 0))
        {
            if (channel.Stream >= Streams.Count)
                throw new InvalidDataException($"Vertex channel {channel.Index} references missing stream {channel.Stream}.");
            if (channel.Dimension > 4 || channel.Index >= 32 || (Streams[channel.Stream].ChannelMask & (1u << channel.Index)) == 0)
                throw new InvalidDataException($"Invalid vertex channel {channel.Index} in stream {channel.Stream}.");
            uint formatSize;
            try
            {
                formatSize = MeshHelper.GetFormatSize(MeshHelper.ToVertexFormat(channel.Format, version));
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
            {
                throw new InvalidDataException($"Vertex channel {channel.Index} has an invalid format {channel.Format}.", ex);
            }
            ulong end = checked((ulong)channel.Offset + (ulong)channel.Dimension * formatSize);
            if (end > Streams[channel.Stream].Stride)
                throw new InvalidDataException($"Vertex channel {channel.Index} exceeds stream {channel.Stream} stride.");
            for (int offset = channel.Offset; (ulong)offset < end; offset++)
                if (!occupied.Add((channel.Stream, offset)))
                    throw new InvalidDataException($"Vertex channel {channel.Index} overlaps a channel in stream {channel.Stream}.");
        }
        ulong required = 0;
        foreach (var s in Streams)
        {
            if (s.Stride > byte.MaxValue)
                throw new InvalidDataException($"Vertex stream {s.Index} stride {s.Stride} exceeds 255 bytes.");
            if (s.ByteSize == 0) continue;
            if (s.Offset < required || s.Offset % 16 != 0)
                throw new InvalidDataException($"Invalid vertex stream {s.Index} offset {s.Offset}.");
            required = checked((ulong)s.Offset + s.ByteSize);
        }
        if (string.IsNullOrEmpty(StreamPath) != (StreamSize == 0) || StreamOffset < 0 || (StreamSize == 0 && StreamOffset != 0))
            throw new InvalidDataException("Mesh has an inconsistent StreamingInfo descriptor.");
        if (StreamSize != 0 && InlineDataSize != 0)
            throw new InvalidDataException("Mesh contains both inline and streamed vertex data.");
        ulong size = StreamSize != 0 ? StreamSize : checked((ulong)InlineDataSize);
        if (size < required)
            throw new InvalidDataException($"Vertex payload ({size}) is smaller than the declared vertex streams ({required}).");
    }
}

// A UnityFS archive:/ URI names a mounted serialized file followed by a directory
// entry. The mount is not part of the physical node name.
internal sealed class MeshResourceArchive
{
    private readonly Stream _blocks;
    private readonly Dictionary<string, BundleFile.Node> _resources = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, byte[]>? _staged;
    internal readonly Dictionary<string, byte[]> Siblings = new(StringComparer.Ordinal);
    internal readonly List<UnityFsEntryMutation> Relocations = new();

    internal MeshResourceArchive(BundleFile bundle, ReadOnlySpan<byte> payload, string entry,
        IReadOnlyDictionary<string, byte[]>? workingEntries)
    {
        _blocks = bundle.BlocksStream ?? throw new InvalidDataException("UnityFS block stream is unavailable.");
        _staged = workingEntries;
        foreach (var node in bundle.DirectoryNodes)
        {
            if (node.path == entry) continue;
            if ((node.flags & 4) == 0)
            {
                if (node.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
                    _resources.Add(node.path, node);
                continue;
            }
            byte[]? staged = null;
            workingEntries?.TryGetValue(node.path, out staged);
            var source = staged != null ? staged.AsSpan() : payload.Slice(checked((int)node.offset), checked((int)node.size));
            if (source.IndexOf(".resS"u8) >= 0)
                Siblings.Add(node.path, staged ?? source.ToArray());
        }
    }

    internal byte[]? Resolve(string name)
    {
        bool Conflicts(string key) => key != name &&
            string.Equals(Path.GetFileName(key), Path.GetFileName(name), StringComparison.OrdinalIgnoreCase);
        if (_resources.Keys.Any(Conflicts) || _staged?.Keys.Any(Conflicts) == true)
            throw new InvalidDataException($"Ambiguous or mismatched UnityFS .resS node for '{name}'.");
        if (_staged != null && _staged.TryGetValue(name, out var staged)) return staged;
        if (_resources.TryGetValue(name, out var node))
        {
            if (node.size > SerializedFileObjectPatcher.DefaultSizeLimit)
                throw new NotSupportedException($"Resource '{name}' exceeds the editing size limit.");
            var bytes = new byte[checked((int)node.size)];
            _blocks.Position = node.offset;
            _blocks.ReadExactly(bytes);
            return bytes;
        }
        return null;
    }
}

internal sealed record MeshResourcePlan(string? EntryName, byte[]? Bytes, ulong Offset, uint Size, string Path)
{
    // The object splicer may have moved the owning object. Keep field offsets
    // relative to each object and re-read its table entry after splicing.
    internal readonly List<MeshResourceMove> Moves = new();

    internal void ApplyRelocations(byte[] editedSerialized) => ApplyRelocations(editedSerialized, Moves);

    internal static void ApplyRelocations(byte[] editedSerialized, List<MeshResourceMove> moves)
    {
        if (moves.Count == 0) return;
        using var scope = SerializedFileObjectPatcher.OpenAndValidate(editedSerialized, moves[0].PathId, ClassIDType.UnknownType);
        foreach (var move in moves)
        {
            var owner = scope.Context.SerializedFile.ObjectInfoDic[move.PathId];
            var field = editedSerialized.AsSpan(checked((int)owner.byteStart + move.Field), move.Width);
            long original = move.Width == 8 ? BinaryPrimitives.ReadInt64LittleEndian(field) : BinaryPrimitives.ReadUInt32LittleEndian(field);
            if (original != move.Before)
                throw new InvalidDataException($"The stream descriptor for PathID {move.PathId} changed before relocation.");
            if (move.Width == 8) BinaryPrimitives.WriteInt64LittleEndian(field, move.After);
            else BinaryPrimitives.WriteUInt32LittleEndian(field, checked((uint)move.After));
        }
    }
}

internal readonly record struct MeshResourceMove(long PathId, int Field, int Width, long Before, int After);

internal static class MeshResourceRepacker
{
    private sealed record Reference(string? Sibling, long PathId, int Field, int Width, long Offset, uint Size);

    internal static MeshResourceArchive BundleResolver(BundleFile bundle, ReadOnlySpan<byte> payload, string serializedEntryName,
        IReadOnlyDictionary<string, byte[]>? workingEntries = null) =>
        new(bundle, payload, serializedEntryName, workingEntries);

    internal static MeshResourcePlan Plan(SerializedObjectContext context, Mesh mesh, string? bundleEntryName,
        string? requestedName, string defaultName, Func<string, byte[]?> resolve, byte[]? vertices,
        MeshResourceArchive? archive = null)
    {
        var layout = MeshVertexLayout.From(mesh);
        bool existing = layout.StreamSize != 0;
        if (!existing && vertices == null) return new(null, null, 0, 0, string.Empty);
        if (vertices is { Length: 0 }) throw new InvalidDataException("Streamed vertex payload cannot be empty.");

        string prefix = bundleEntryName == null ? string.Empty : $"archive:/{bundleEntryName}/";
        if (existing && !layout.StreamPath.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException($"Mesh stream '{layout.StreamPath}' is not mounted under '{prefix}'.");
        string name = requestedName ?? (existing ? layout.StreamPath[prefix.Length..] : defaultName);
        if (!name.EndsWith(".resS", StringComparison.Ordinal)
            || name.IndexOfAny([':', '\\']) >= 0 || name.Any(char.IsControl)
            || name.Split('/').Any(part => part is "" or "." or "..")
            || (bundleEntryName == null && name.Contains('/')))
            throw new InvalidDataException($"Invalid .resS entry '{name}'.");
        string path = prefix + name;
        if (existing && layout.StreamPath != path)
            throw new InvalidDataException("Moving a streamed mesh to another resource requires editing both sidecars.");

        var original = resolve(name);
        if (existing) ValidateRange(layout.StreamOffset, layout.StreamSize, original, path);
        var references = new List<Reference>();
        CollectReferences(context.FileBytes, context.SerializedFile, name, path, null, mesh.m_PathID, references);
        if (archive != null)
        {
            foreach (var (key, bytes) in archive.Siblings)
            {
                if (bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(name)) < 0) continue;
                using var reader = FileReader.OpenPlain(key, new MemoryStream(bytes, writable: false));
                var file = new SerializedFile(reader, context.SerializedFile.assetsManager, requireKnownFormat: true);
                CollectReferences(bytes, file, name, path, key, null, references);
            }
        }

        // Identical ranges can be shared. Keep a single copy, in original order.
        // A partial overlap is ambiguous and must not be silently reinterpreted.
        var live = references.GroupBy(r => (r.Offset, r.Size)).OrderBy(g => g.Key.Offset).ToArray();
        long length = 0, previousEnd = 0;
        foreach (var group in live)
        {
            var (offset, size) = group.Key;
            ValidateRange(offset, size, original, path);
            if (offset < previousEnd || (existing && offset < layout.StreamOffset + layout.StreamSize && layout.StreamOffset < offset + size
                && (offset != layout.StreamOffset || size != layout.StreamSize)))
                throw new InvalidDataException($"Partially overlapping ranges in '{path}'.");
            previousEnd = offset + size;
            length = checked(SerializedFileObjectPatcher.Align64(length, 16) + size);
        }
        long start = vertices == null ? 0 : SerializedFileObjectPatcher.Align64(length, 16);
        if (vertices != null) length = checked(start + vertices.Length);
        if (length > SerializedFileObjectPatcher.DefaultSizeLimit)
            throw new NotSupportedException("Updated .resS sidecar exceeds the editing size limit.");
        if (length == 0)
        {
            archive?.Relocations.Add(UnityFsEntryMutation.RemoveUnusedResource(name));
            return new(archive == null ? name : null, null, 0, 0, string.Empty);
        }

        var bytesOut = new byte[(int)length];
        var result = new MeshResourcePlan(name, bytesOut, (ulong)start, (uint)(vertices?.Length ?? 0), vertices == null ? string.Empty : path);
        var siblingPlans = new Dictionary<string, List<MeshResourceMove>>(StringComparer.Ordinal);
        int cursor = 0;
        foreach (var group in live)
        {
            var (offset, size) = group.Key;
            cursor = checked((int)SerializedFileObjectPatcher.Align64(cursor, 16));
            original!.AsSpan((int)offset, (int)size).CopyTo(bytesOut.AsSpan(cursor));
            if (cursor != offset)
            {
                foreach (var reference in group)
                {
                    var owner = result.Moves;
                    if (reference.Sibling is { } sibling && !siblingPlans.TryGetValue(sibling, out owner))
                        siblingPlans[sibling] = owner = new();
                    owner.Add(new(reference.PathId, reference.Field, reference.Width, offset, cursor));
                }
            }
            cursor += (int)size;
        }
        foreach (var (key, plan) in siblingPlans)
        {
            byte[] copy = archive!.Siblings[key].ToArray();
            MeshResourcePlan.ApplyRelocations(copy, plan);
            archive.Relocations.Add(new(key, copy));
        }
        vertices?.CopyTo(bytesOut, (int)start);
        return result;
    }

    private static void ValidateRange(long offset, uint size, byte[]? source, string path)
    {
        if (source == null || offset < 0 || size == 0 || offset > source.LongLength - size)
            throw new InvalidDataException($"Missing or invalid .resS range {offset}+{size} in '{path}'.");
    }

    private static void CollectReferences(byte[] bytes, SerializedFile file, string entry, string path, string? sibling,
        long? skipMesh, List<Reference> output)
    {
        if (file.reader.Endian != EndianType.LittleEndian)
            throw new NotSupportedException("Relocation requires little-endian resource owners.");
        var entryBytes = Encoding.UTF8.GetBytes(entry);
        using var fr = FileReader.OpenPlain("resource-owner.assets", new MemoryStream(bytes, writable: false));
        fr.Endian = EndianType.LittleEndian;
        foreach (var info in file.m_Objects)
        {
            if (info.m_PathID == skipMesh) continue;
            var data = bytes.AsSpan(checked((int)info.byteStart), checked((int)info.byteSize));
            // This is only a prefilter. A string occurrence never authorizes a write.
            if (data.IndexOf(entryBytes) < 0) continue;
            var reader = new ObjectReader(fr, file, info);
            reader.Reset();
            var tree = info.serializedType?.m_Type;
            if (tree?.m_Nodes is { Count: > 0 } nodes)
            {
                int[] next = TypeTreeHelper.GetNextSiblingTable(nodes);
                int remaining = nodes.Count(n => n.m_Type == "StreamingInfo");
                if (remaining == 0) continue;
                for (int i = 1; i < nodes.Count; i++)
                {
                    if (nodes[i].m_Type == "StreamingInfo")
                    {
                        remaining--;
                        var descriptor = Texture2D.ReadStreamingInfoStreaming(nodes, next, reader, ref i)
                            ?? throw new InvalidDataException("Invalid StreamingInfo schema.");
                        AddReference(descriptor, info, file, data, entry, path, sibling, output);
                    }
                    else TypeTreeHelper.SkipNode(nodes, next, reader, ref i);
                }
                if (remaining != 0)
                    throw new InvalidDataException($"Cannot relocate nested StreamingInfo in PathID {info.m_PathID}.");
                continue;
            }
            var classId = (ClassIDType)info.classID;
            if (IsBuiltInNonStreamingResSClass(classId)) continue;
            StreamingInfo? stream = classId switch
            {
                ClassIDType.Texture2D or ClassIDType.Cubemap => new Texture2D(reader).m_StreamData,
                ClassIDType.Texture2DArray or ClassIDType.CubemapArray => new Texture2DArray(reader).m_StreamData,
                ClassIDType.Texture3D => new Texture3D(reader).m_StreamData,
                ClassIDType.Mesh => new Mesh(reader).m_StreamData,
                ClassIDType.AnimationClip => new AnimationClip(reader).m_StreamingInfo,
                _ => null
            };
            if (stream == null)
                throw new InvalidDataException($"Cannot identify the .resS owner in stripped PathID {info.m_PathID}.");
            AddReference(stream, info, file, data, entry, path, sibling, output);
        }
    }

    private static bool IsBuiltInNonStreamingResSClass(ClassIDType classId) => classId is
        ClassIDType.TextAsset
        or ClassIDType.AssetBundle
        or ClassIDType.AssetBundleManifest
        or ClassIDType.ResourceManager
        or ClassIDType.PreloadData
        or ClassIDType.GameObject
        or ClassIDType.Transform
        or ClassIDType.RectTransform
        or ClassIDType.Material
        or ClassIDType.Shader
        or ClassIDType.ComputeShader
        or ClassIDType.MonoScript
        or ClassIDType.MeshFilter
        or ClassIDType.MeshRenderer
        or ClassIDType.SkinnedMeshRenderer
        or ClassIDType.PrefabInstance
        or ClassIDType.Animator
        or ClassIDType.AnimatorController
        or ClassIDType.Avatar
        or ClassIDType.Sprite
        or ClassIDType.Font
        or ClassIDType.PlayerSettings
        or ClassIDType.BuildSettings
        or ClassIDType.LightmapSettings
        or ClassIDType.RenderSettings
        or ClassIDType.TagManager
        or ClassIDType.GraphicsSettings
        or ClassIDType.QualitySettings
        or ClassIDType.PhysicsManager
        or ClassIDType.InputManager
        or ClassIDType.AudioClip
        or ClassIDType.VideoClip;

    private static void AddReference(StreamingInfo stream, ObjectInfo owner, SerializedFile file, ReadOnlySpan<byte> data,
        string entry, string path, string? sibling, List<Reference> output)
    {
        if (stream.path != path && (sibling == null || stream.path != $"archive:/{sibling}/{entry}"))
        {
            if (stream.path.EndsWith("/" + entry, StringComparison.OrdinalIgnoreCase)
                || string.Equals(stream.path, entry, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unexpected .resS mount '{stream.path}' for '{path}'.");
            return;
        }
        // Bind the decoded descriptor to its exact bytes before recording a relocation.
        int width = file.EffectiveVersion[0] >= 2020 ? 8 : 4;
        byte[] pathBytes = Encoding.UTF8.GetBytes(stream.path);
        byte[] descriptor = new byte[width + 8 + pathBytes.Length];
        if (width == 8) BinaryPrimitives.WriteInt64LittleEndian(descriptor, stream.offset);
        else BinaryPrimitives.WriteUInt32LittleEndian(descriptor, checked((uint)stream.offset));
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(width), stream.size);
        BinaryPrimitives.WriteInt32LittleEndian(descriptor.AsSpan(width + 4), pathBytes.Length);
        pathBytes.CopyTo(descriptor, width + 8);
        int field = data.IndexOf(descriptor);
        if (field < 0 || field % 4 != 0 || field != data.LastIndexOf(descriptor))
            throw new InvalidDataException($"Cannot bind an unambiguous StreamingInfo for PathID {owner.m_PathID}.");
        output.Add(new(sibling, owner.m_PathID, field, width, stream.offset, stream.size));
    }
}
