using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio.Editing;

public sealed partial class ManagedReferenceEditLayout
{
    public static bool HasRegistry(SerializedFile file, TypeTree host) => FindRegistry(file, host).Index >= 0;

    internal static (int Index, string Name, bool Framed) FindRegistry(SerializedFile file, TypeTree host)
    {
        bool supportsFrames = file.header.m_Version is SerializedFileFormatVersion.SharedTypeTreesFormat26
            or SerializedFileFormatVersion.SharedTypeTrees;
        (int Index, string Name, bool Framed) result = (-1, string.Empty, false);
        for (int i = 1; i < host.m_Nodes.Count; i++)
        {
            var node = host.m_Nodes[i];
            if (node.m_Level != 1) continue;
            bool framed = supportsFrames && (node.m_TypeFlags & TypeTreeHelper.RegistryFrameFlag) != 0;
            if (!framed && node.m_Type != "ManagedReferencesRegistry") continue;
            if (result.Index >= 0)
                throw new InvalidDataException("The host contains ambiguous managed-reference registries.");
            result = (i, framed ? "references" : node.m_Name, framed);
        }
        return result;
    }

    internal static TypeTreeNode WithoutFrameMarker(TypeTreeNode node)
    {
        var field = node.Copy();
        field.m_TypeFlags &= ~TypeTreeHelper.RegistryFrameFlag;
        return field;
    }

    // The schema marks the first ordinary field after the frame. Expose the frame
    // separately to the field walker without modifying the shared source TypeTree.
    private TypeTree BindFrame(TypeTree host, ObjectReader reader, Dictionary<string, GenericSerializedFieldPatch> patches)
    {
        var nodes = host.m_Nodes;
        int marker = FindRegistry(reader.assetsFile, host).Index;
        var result = new TypeTree();
        var bound = result.m_Nodes;
        for (int i = 0; i < marker; i++) bound.Add(nodes[i]);
        bool bindPayloads = patches.Keys.Any(IsRegistryPath) || HasPatchBeforeMarker(nodes, marker, patches);
        if (bindPayloads)
        {
            BindPayloads(nodes, marker, reader, bound);
        }
        else
        {
            // The standard skip walker already understands the length-prefixed
            // frame, so editing a host field needs no per-record schema copies.
            bound.Add(new TypeTreeNode("BoundRawFrame", _registry, 1, false)
            {
                m_TypeFlags = TypeTreeHelper.RegistryFrameFlag
            });
        }
        bound.Add(WithoutFrameMarker(nodes[marker]));
        for (int i = marker + 1; i < nodes.Count; i++) bound.Add(nodes[i]);
        return result;
    }

    private static bool HasPatchBeforeMarker(
        List<TypeTreeNode> nodes,
        int marker,
        Dictionary<string, GenericSerializedFieldPatch> patches)
    {
        if (patches.Count == 0 || marker <= 1)
            return false;

        for (int i = 1; i < marker; i++)
        {
            if (nodes[i].m_Level != 1)
                continue;
            string name = nodes[i].m_Name;
            foreach (string key in patches.Keys)
            {
                if (key == name
                    || key.StartsWith(name + ".", StringComparison.Ordinal)
                    || key.StartsWith(name + "[", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void BindPayloads(List<TypeTreeNode> nodes, int marker, ObjectReader reader, List<TypeTreeNode> bound)
    {
        int[] siblings = TypeTreeHelper.GetNextSiblingTable(nodes);
        reader.Reset();
        for (int i = 1; i < marker; i++)
            TypeTreeHelper.SkipNode(nodes, siblings, reader, ref i);
        var frame = TypeTreeHelper.ReadRegistryFrameDirectory(reader);
        reader.Reset();
        if (frame.Entries.Length != _records.Count)
            throw new InvalidDataException("Managed-reference directory and payload count disagree.");

        bound.Add(new TypeTreeNode("BoundRegistryFrame", _registry, 1, false));
        bound.Add(new TypeTreeNode("int", "version", 2, false) { m_ByteSize = 4 });
        bound.Add(new TypeTreeNode("UInt32", "size", 2, false) { m_ByteSize = 4 });
        bound.Add(new TypeTreeNode("int", "typeCount", 2, false) { m_ByteSize = 4 });
        for (int i = 0; i < frame.Types.Length; i++)
        {
            bound.Add(new TypeTreeNode("string", $"class[{i}]", 2, false));
            bound.Add(new TypeTreeNode("string", $"ns[{i}]", 2, false));
            bound.Add(new TypeTreeNode("string", $"asm[{i}]", 2, false));
        }
        bound.Add(new TypeTreeNode("int", "count", 2, false) { m_ByteSize = 4 });
        for (int i = 0; i < _records.Count; i++)
        {
            bound.Add(new TypeTreeNode("SInt64", $"rid[{i}]", 2, false) { m_ByteSize = 8 });
            bound.Add(new TypeTreeNode("int", $"type[{i}]", 2, false) { m_ByteSize = 4 });
            bound.Add(new TypeTreeNode("UInt32", $"size[{i}]", 2, false) { m_ByteSize = 4 });
        }
        foreach (string record in _records)
        {
            bound.Add(new TypeTreeNode("BoundReference", record, 2, false));
            if (!_entries.TryGetValue($"{_registry}.{record}.data", out var entry)) continue;
            var members = entry.Schema.m_Nodes;
            bound.Add(new TypeTreeNode("BoundPayload", "data", 3, (members[0].m_MetaFlag & 0x4000) != 0));
            for (int j = 1; j < members.Count; j++)
            {
                var child = members[j].Copy();
                child.m_Level += 3;
                bound.Add(child);
            }
        }
    }

    internal static void FinalizeRewrite(
        SerializedObjectContext ctx, TypeTree typeTree, List<TypeTreeNode> nodes, MemoryStream output) =>
        FinalizeRewrite(ctx.SerializedFile, ctx.TargetInfo, typeTree, nodes, output);

    internal static void FinalizeRewrite(
        SerializedFile serializedFile, ObjectInfo targetInfo, TypeTree typeTree, List<TypeTreeNode> nodes, MemoryStream output)
    {
        if (ReferenceEquals(nodes, typeTree.m_Nodes)) return;
        int marker = nodes.FindIndex(n => n.m_Level == 1 && n.m_Type == "BoundRegistryFrame");
        if (marker < 0) return;

        bool bigEndian = ManagedReferenceEditor.IsBigEndian(serializedFile);
        // The generic writer copied the original directory. Recalculate each size
        // from the rewritten schema, including variable fields before the frame.
        var bytes = output.GetBuffer().AsSpan(0, checked((int)output.Length));
        using var stream = new ReadOnlyMemoryStream(output.GetBuffer().AsMemory(0, bytes.Length));
        using var input = new EndianBinaryReader(stream, bigEndian ? EndianType.BigEndian : EndianType.LittleEndian);
        var reader = new ObjectReader(input, serializedFile, new ObjectInfo
        {
            byteSize = (uint)bytes.Length, classID = targetInfo.classID, m_PathID = targetInfo.m_PathID
        });
        var ends = TypeTreeHelper.GetNextSiblingTable(nodes);
        for (int i = 1; i < marker; i++)
            TypeTreeHelper.SkipNode(nodes, ends, reader, ref i);
        int frameStart = checked((int)reader.Position);
        int record = marker + 1;
        List<int> sizeFields = [with(capacity: 8)];
        for (; record < ends[marker] && nodes[record].m_Type != "BoundReference"; record++)
        {
            if (nodes[record].m_Name.StartsWith("size[", StringComparison.Ordinal))
                sizeFields.Add(checked((int)reader.Position));
            TypeTreeHelper.SkipNode(nodes, ends, reader, ref record);
        }
        int sizeIndex = 0;
        for (; record < ends[marker]; record++)
        {
            long start = reader.Position;
            TypeTreeHelper.SkipNode(nodes, ends, reader, ref record);
            EndianWriteHelper.WriteUInt32(bytes[sizeFields[sizeIndex++]..], checked((uint)(reader.Position - start)), bigEndian);
        }
        EndianWriteHelper.WriteUInt32(bytes[(frameStart + 4)..], checked((uint)(reader.Position - frameStart - 8)), bigEndian);
    }
}
