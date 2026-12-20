#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio.Editing;

/// <summary>One atomic update to a SerializeReference registry record.</summary>
/// <remarks>
/// A null type member keeps the existing value. A null DataJson keeps the
/// existing payload. Supplying a type for a new RID requires DataJson.
/// Remove is fail-closed when any serialized link still points at the RID.
/// </remarks>
public sealed record ManagedReferenceRecordEdit(
    long Rid,
    string? ClassName = null,
    string? NamespaceName = null,
    string? AssemblyName = null,
    string? DataJson = null,
    bool Remove = false);

public sealed record ManagedReferenceHostLinkEdit(string FieldPath, long TargetRid);

public sealed record ManagedReferenceEditSpec(
    IReadOnlyList<ManagedReferenceRecordEdit> Records,
    IReadOnlyList<ManagedReferenceHostLinkEdit>? HostLinks = null);

/// <summary>
/// Writes Unity's v1/v2 registries and v3 SerializeReference frames while preserving the
/// ordinary fields of the owning object byte-for-byte. Dynamic payloads are
/// encoded from the exact referenced TypeTree, so type switches cannot invent
/// an incompatible binary shape.
/// </summary>
public static partial class ManagedReferenceEditor
{
    private readonly record struct RawPayloadSlice(byte[] Bytes, long OriginalStartOffset);

    public static ManagedReferenceEditLayout Preview(SerializedFile file, TypeTree tree,
        OrderedDictionary parsed, ManagedReferenceEditSpec spec)
    {
        ValidateSpec(spec);
        var node = ManagedReferenceEditLayout.FindRegistry(file, tree);
        if (node.Index < 0 || parsed[node.Name] is not OrderedDictionary registry || registry["version"] is not int version
            || node.Framed != (version == 3))
            throw new InvalidDataException("Missing managed reference registry.");
        var records = BuildRecords(file, tree, registry, new Dictionary<long, RawPayloadSlice>(), spec);
        return new ManagedReferenceEditLayout(file, tree, parsed, node.Name, version, records, spec.HostLinks);
    }

    private static void ValidateSpec(ManagedReferenceEditSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(spec.Records);
        if (spec.Records.Count == 0 && spec.HostLinks is not { Count: > 0 })
            throw new ArgumentException("At least one managed-reference edit is required.", nameof(spec));
        var duplicate = spec.Records.GroupBy(x => x.Rid).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
            throw new InvalidDataException($"Managed reference RID {duplicate.Key} is edited more than once.");
        if (spec.HostLinks != null)
        {
            var seenLinks = new HashSet<string>(StringComparer.Ordinal);
            foreach (var link in spec.HostLinks)
            {
                if (link == null || string.IsNullOrWhiteSpace(link.FieldPath))
                    throw new InvalidDataException("Every managed host link edit requires a non-empty FieldPath.");
                if (!seenLinks.Add(link.FieldPath))
                    throw new InvalidDataException($"Managed host link '{link.FieldPath}' is edited more than once.");
            }
        }
    }

    public static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        ClassIDType expectedClassId,
        ManagedReferenceEditSpec spec,
        TypeTree? externalTypeTree = null)
    {
        ArgumentNullException.ThrowIfNull(originalSerializedBytes);
        ValidateSpec(spec);
        bool allowBigEndian = AllowBigEndianForHeader(originalSerializedBytes);
        return SerializedFileObjectPatcher.PatchSingleObject(
            originalSerializedBytes,
            pathId,
            expectedClassId,
            ctx => RewriteObject(ctx, spec, externalTypeTree),
            (ctx, _) => VerifyObject(ctx, spec, externalTypeTree),
            allowBigEndian: allowBigEndian);
    }

    private static bool AllowBigEndianForHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 12)
            return false;
        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        return EditFormatCapabilities.SupportsBigEndianSerializedFile(format);
    }

    private static byte[] RewriteObject(
        SerializedObjectContext ctx,
        ManagedReferenceEditSpec spec,
        TypeTree? externalTypeTree)
    {
        bool bigEndian = IsBigEndian(ctx.SerializedFile);

        var tree = externalTypeTree ?? ctx.TargetInfo.serializedType?.m_Type
            ?? throw new NotSupportedException("SerializeReference editing requires a complete TypeTree.");
        var nodes = tree.m_Nodes;
        if (nodes.Count == 0)
            throw new InvalidDataException("SerializeReference TypeTree is empty.");

        var descriptor = ManagedReferenceEditLayout.FindRegistry(ctx.SerializedFile, tree);
        int registryIndex = descriptor.Index;
        if (registryIndex < 0)
            throw new InvalidDataException("The object has no level-one ManagedReferencesRegistry.");

        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
        var layoutInfo = descriptor.Framed ? null : ReadRegistryLayoutInfo(nodes, nextSibling, registryIndex);
        TypeTreeHelper.RegistryFrameDirectory? frame = null;
        if (descriptor.Framed)
        {
            nodes = new List<TypeTreeNode>(nodes);
            nodes[registryIndex] = ManagedReferenceEditLayout.WithoutFrameMarker(nodes[registryIndex]);
        }
        bool hasHostLinks = spec.HostLinks is { Count: > 0 };
        bool[]? containsLink = null;
        Dictionary<string, (long Offset, int ByteSize)>? hostLinkLocations = null;
        if (hasHostLinks)
        {
            containsLink = new bool[nodes.Count];
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                if (nodes[i].m_Type == "ManagedReferencesRegistry") continue;
                containsLink[i] = ManagedReferenceEditLayout.IsLink(nodes[i].m_Type);
                for (int j = i + 1; !containsLink[i] && j < nextSibling[i]; j = nextSibling[j])
                    containsLink[i] = containsLink[j];
            }
            hostLinkLocations = new Dictionary<string, (long Offset, int ByteSize)>(StringComparer.Ordinal);
        }

        using var input = new ReadOnlyMemoryStream(ctx.FileBytes);
        using var readerFile = FileReader.OpenPlain("managed_reference_edit.assets", input);
        readerFile.Endian = bigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        var reader = new ObjectReader(readerFile, ctx.SerializedFile, ctx.TargetInfo);
        reader.Reset();

        long objectStart = ctx.TargetInfo.byteStart;
        long objectEnd = checked(objectStart + ctx.TargetInfo.byteSize);
        long registryStart = -1;
        long registryEnd = -1;
        Dictionary<long, RawPayloadSlice>? rawPayloads = null;
        for (int i = 1; i < nodes.Count; i++)
        {
            if (i == registryIndex)
            {
                registryStart = reader.Position;
                if (descriptor.Framed)
                {
                    frame = TypeTreeHelper.ReadRegistryFrameDirectory(reader);
                    rawPayloads = CaptureFramePayloads(ctx.FileBytes, frame);
                    reader.Position = frame.End;
                }
                else
                {
                    rawPayloads = CaptureRawPayloads(ctx, tree, reader, layoutInfo!, registryStart);
                }
                registryEnd = reader.Position;
                if (!hasHostLinks)
                    break;
                if (!descriptor.Framed)
                {
                    i = nextSibling[i] - 1;
                    continue;
                }
                // In v3 the marked field itself follows the frame and is still part of the host.
            }
            if (hasHostLinks && containsLink![i])
            {
                LocateHostLinks(
                    nodes,
                    nextSibling,
                    containsLink,
                    reader,
                    objectEnd,
                    ref i,
                    nodes[i].m_Name,
                    hostLinkLocations!,
                    depth: 0);
                continue;
            }
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
        }
        if (registryStart < 0 || registryEnd < registryStart || rawPayloads == null)
            throw new InvalidDataException("Could not locate the serialized managed-reference registry.");
        if (hasHostLinks && reader.Position != objectEnd)
            throw new InvalidDataException($"Host TypeTree walk consumed {reader.Position - objectStart} bytes, expected {ctx.TargetInfo.byteSize}.");

        reader.Reset();
        var parsed = TypeTreeHelper.ReadType(tree, reader);
        if (parsed[descriptor.Name] is not OrderedDictionary registry)
            throw new InvalidDataException("ManagedReferencesRegistry payload is malformed.");
        int version = registry["version"] is int v
            ? v
            : throw new InvalidDataException("ManagedReferencesRegistry version is missing.");

        var records = BuildRecords(ctx.SerializedFile, tree, registry, rawPayloads, spec);

        // Resolve links against the final registry once. Edits can introduce forward
        // references, rewire cycles and remove a formerly shared node atomically.
        _ = new ManagedReferenceEditLayout(ctx.SerializedFile, tree, parsed, descriptor.Name,
            version, records, spec.HostLinks);

        byte[] replacement = spec.Records.Count == 0
            ? CopySlice(ctx.FileBytes, registryStart, registryEnd)
            : frame != null
                ? WriteFrame(ctx.SerializedFile, tree, ctx.FileBytes, frame, records, registryStart, bigEndian)
                : WriteRegistry(ctx.SerializedFile, tree, layoutInfo!, registry, records, registryStart, bigEndian);

        using var output = new MemoryStream(checked((int)Math.Min(int.MaxValue,
            ctx.TargetInfo.byteSize + replacement.Length + 64L)));
        output.Write(ctx.FileBytes, checked((int)objectStart), checked((int)(registryStart - objectStart)));
        output.Write(replacement);

        bool trailingShifted = ((registryStart + replacement.Length) & 3L) != (registryEnd & 3L);
        if (!trailingShifted || registryEnd == objectEnd)
        {
            output.Write(ctx.FileBytes, checked((int)registryEnd), checked((int)(objectEnd - registryEnd)));
        }
        else
        {
            reader.Position = registryEnd;
            int trailingStartNode = descriptor.Framed ? registryIndex : nextSibling[registryIndex];
            for (int i = trailingStartNode; i < nodes.Count; i++)
            {
                RealignNode(nodes, nextSibling, reader, ctx.FileBytes, output, objectStart, ref i, depth: 0);
            }
            if (reader.Position != objectEnd)
            {
                throw new InvalidDataException($"Trailing host re-alignment consumed {reader.Position - registryEnd} bytes, expected {objectEnd - registryEnd}.");
            }
        }
        byte[] result = output.ToArray();

        if (hasHostLinks)
        {
            int expectedWidth = version == 1 ? 4 : 8;
            if (trailingShifted)
            {
                var relocatedLinks = RelocateHostLinks(
                    result,
                    ctx.SerializedFile,
                    ctx.TargetInfo,
                    nodes,
                    nextSibling,
                    containsLink!,
                    registryIndex,
                    descriptor.Framed,
                    bigEndian);
                foreach (var edit in spec.HostLinks!)
                {
                    if (!relocatedLinks.TryGetValue(edit.FieldPath, out var loc))
                        throw new InvalidDataException($"Could not locate serialized managed host link '{edit.FieldPath}'.");
                    if (loc.ByteSize != expectedWidth)
                        throw new InvalidDataException($"Managed host link '{edit.FieldPath}' byte size {loc.ByteSize} does not match registry v{version}.");

                    int targetOffset = checked((int)loc.Offset);
                    if (expectedWidth == 4)
                        EndianWriteHelper.WriteInt32(result.AsSpan(targetOffset, 4), checked((int)edit.TargetRid), bigEndian);
                    else
                        EndianWriteHelper.WriteInt64(result.AsSpan(targetOffset, 8), edit.TargetRid, bigEndian);
                }
            }
            else
            {
                long delta = replacement.Length - (registryEnd - registryStart);
                foreach (var edit in spec.HostLinks!)
                {
                    if (!hostLinkLocations!.TryGetValue(edit.FieldPath, out var loc))
                        throw new InvalidDataException($"Could not locate serialized managed host link '{edit.FieldPath}'.");
                    if (loc.ByteSize != expectedWidth)
                        throw new InvalidDataException($"Managed host link '{edit.FieldPath}' byte size {loc.ByteSize} does not match registry v{version}.");

                    long targetLong;
                    if (loc.Offset >= objectStart && loc.Offset + loc.ByteSize <= registryStart)
                        targetLong = loc.Offset - objectStart;
                    else if (loc.Offset >= registryEnd && loc.Offset + loc.ByteSize <= objectEnd)
                        targetLong = loc.Offset - objectStart + delta;
                    else
                        throw new InvalidDataException($"Managed host link '{edit.FieldPath}' overlaps the managed registry.");

                    int targetOffset = checked((int)targetLong);
                    if (expectedWidth == 4)
                        EndianWriteHelper.WriteInt32(result.AsSpan(targetOffset, 4), checked((int)edit.TargetRid), bigEndian);
                    else
                        EndianWriteHelper.WriteInt64(result.AsSpan(targetOffset, 8), edit.TargetRid, bigEndian);
                }
            }
        }

        return result;
    }

    private static Dictionary<string, (long Offset, int ByteSize)> RelocateHostLinks(
        byte[] objectBytes,
        SerializedFile serializedFile,
        ObjectInfo targetInfo,
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        bool[] containsLink,
        int registryIndex,
        bool framed,
        bool bigEndian)
    {
        var locations = new Dictionary<string, (long Offset, int ByteSize)>(StringComparer.Ordinal);
        using var ms = new ReadOnlyMemoryStream(objectBytes);
        using var fr = FileReader.OpenPlain("managed_reference_relocate.assets", ms);
        fr.Endian = bigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        var syntheticInfo = new ObjectInfo
        {
            byteStart = 0,
            byteSize = checked((uint)objectBytes.Length),
            classID = targetInfo.classID,
            typeID = targetInfo.typeID,
            m_PathID = targetInfo.m_PathID,
            serializedType = targetInfo.serializedType
        };
        var reader = new ObjectReader(fr, serializedFile, syntheticInfo);
        reader.Reset();

        for (int i = 1; i < nodes.Count; i++)
        {
            if (i == registryIndex)
            {
                if (framed)
                {
                    var relocatedFrame = TypeTreeHelper.ReadRegistryFrameDirectory(reader);
                    reader.Position = relocatedFrame.End;
                }
                else
                {
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    continue;
                }
            }

            if (containsLink[i])
            {
                LocateHostLinks(
                    nodes,
                    nextSibling,
                    containsLink,
                    reader,
                    objectBytes.Length,
                    ref i,
                    nodes[i].m_Name,
                    locations,
                    depth: 0);
                continue;
            }

            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
        }

        if (reader.Position != objectBytes.Length)
            throw new InvalidDataException($"Relocated host TypeTree walk consumed {reader.Position} bytes, expected {objectBytes.Length}.");

        return locations;
    }

    private static void LocateHostLinks(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        bool[] containsLink,
        ObjectReader reader,
        long objectEnd,
        ref int index,
        string path,
        Dictionary<string, (long Offset, int ByteSize)> locations,
        int depth)
    {
        TypeTreeHelper.ValidateDepth(depth);
        var node = nodes[index];
        int end = nextSibling[index];
        if (!containsLink[index])
        {
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
            return;
        }

        if (ManagedReferenceEditLayout.IsLink(node.m_Type))
        {
            if (end != index + 2 || !ManagedReferenceEditLayout.IsLinkMember(nodes[index + 1]))
                throw new InvalidDataException($"Malformed managed link '{path}'.");
            int width = nodes[index + 1].m_Type is "int" or "SInt32" ? 4 : 8;
            if (!locations.TryAdd(path, (reader.Position, width)))
                throw new InvalidDataException($"Duplicate managed host link path '{path}'.");
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
            return;
        }

        bool align = (node.m_MetaFlag & 0x4000) != 0;
        if (node.m_Type == "map")
        {
            if (index + 1 < end && (nodes[index + 1].m_MetaFlag & 0x4000) != 0)
                align = true;
            bool pairAlign = index + 3 < end && (nodes[index + 3].m_MetaFlag & 0x4000) != 0;
            int firstIndex = index + 4;
            int secondIndex = firstIndex < end ? nextSibling[firstIndex] : end;
            if (reader.Position + 4 > objectEnd)
                throw new EndOfStreamException($"Unexpected end of object while reading map size for '{path}'.");
            int size = reader.ReadInt32();
            reader.CheckArrayLength(size);
            if (size > 0 && (firstIndex >= end || secondIndex >= end))
                throw new InvalidDataException($"Malformed managed map '{path}'.");
            for (int k = 0; k < size; k++)
            {
                int tmp1 = firstIndex;
                LocateHostLinks(nodes, nextSibling, containsLink, reader, objectEnd, ref tmp1,
                    $"{path}[{k}].{nodes[firstIndex].m_Name}", locations, depth + 1);
                int tmp2 = secondIndex;
                LocateHostLinks(nodes, nextSibling, containsLink, reader, objectEnd, ref tmp2,
                    $"{path}[{k}].{nodes[secondIndex].m_Name}", locations, depth + 1);
                if (pairAlign)
                    reader.AlignStream();
            }
            if (align)
                reader.AlignStream();
            index = end - 1;
            return;
        }

        if (index + 1 < end && nodes[index + 1].m_Type == "Array")
        {
            if ((nodes[index + 1].m_MetaFlag & 0x4000) != 0)
                align = true;
            int elemIndex = index + 3;
            if (reader.Position + 4 > objectEnd)
                throw new EndOfStreamException($"Unexpected end of object while reading array size for '{path}'.");
            int size = reader.ReadInt32();
            reader.CheckArrayLength(size);
            if (size > 0 && elemIndex >= end)
                throw new InvalidDataException($"Malformed managed array '{path}'.");
            for (int k = 0; k < size; k++)
            {
                int tmp = elemIndex;
                LocateHostLinks(nodes, nextSibling, containsLink, reader, objectEnd, ref tmp,
                    $"{path}[{k}]", locations, depth + 1);
            }
            if (align)
                reader.AlignStream();
            index = end - 1;
            return;
        }

        for (int child = index + 1; child < end; child++)
        {
            string childPath = path.Length == 0 ? nodes[child].m_Name : $"{path}.{nodes[child].m_Name}";
            LocateHostLinks(nodes, nextSibling, containsLink, reader, objectEnd, ref child, childPath, locations, depth + 1);
        }
        if (align)
            reader.AlignStream();
        index = end - 1;
    }

    private static void VerifyObject(SerializedObjectContext ctx, ManagedReferenceEditSpec spec, TypeTree? externalTypeTree)
    {
        var tree = externalTypeTree ?? ctx.TargetInfo.serializedType?.m_Type
            ?? throw new NotSupportedException("SerializeReference verification requires a complete TypeTree.");
        using var input = new ReadOnlyMemoryStream(ctx.FileBytes);
        using var readerFile = FileReader.OpenPlain("managed_reference_verify.assets", input);
        readerFile.Endian = IsBigEndian(ctx.SerializedFile) ? EndianType.BigEndian : EndianType.LittleEndian;
        var reader = new ObjectReader(readerFile, ctx.SerializedFile, ctx.TargetInfo);
        var parsed = TypeTreeHelper.ReadType(tree, reader);
        long consumed = reader.Position - ctx.TargetInfo.byteStart;
        if (consumed != ctx.TargetInfo.byteSize)
            throw new InvalidDataException($"Edited object consumed {consumed} bytes, expected {ctx.TargetInfo.byteSize}.");
        VerifyRecords(ctx.SerializedFile, tree, parsed, spec, verifyHostLinks: true);
    }

    public static void VerifyReadBack(MonoBehaviour mono, ManagedReferenceEditSpec spec)
    {
        var tree = mono.serializedType?.m_Type ?? throw new InvalidDataException("Missing graph TypeTree on read-back.");
        VerifyRecords(mono.assetsFile, tree, mono.ToType() ?? throw new InvalidDataException("Missing graph on read-back."),
            spec, verifyHostLinks: true);
    }

    private static void VerifyRecords(SerializedFile file, TypeTree tree, OrderedDictionary parsed,
        ManagedReferenceEditSpec spec, bool verifyHostLinks)
    {
        var registryNode = ManagedReferenceEditLayout.FindRegistry(file, tree);
        if (registryNode.Index < 0 || parsed[registryNode.Name] is not OrderedDictionary registry)
            throw new InvalidDataException("Edited managed-reference registry could not be read back.");
        var actualRecords = ReadRegistryDescriptors(registry);
        var graph = new ManagedReferenceEditLayout(file, tree, parsed, registryNode.Name,
            (int)registry["version"]!, actualRecords);
        if (verifyHostLinks && spec.HostLinks is { Count: > 0 })
        {
            var actual = graph.Links.Where(l => l.SourceRid == null)
                .ToDictionary(l => l.FieldPath, l => l.TargetRid, StringComparer.Ordinal);
            foreach (var expected in spec.HostLinks)
                if (!actual.TryGetValue(expected.FieldPath, out long target) || target != expected.TargetRid)
                    throw new InvalidDataException($"Managed link '{expected.FieldPath}' failed read-back verification.");
        }
        var actualByRid = actualRecords.ToDictionary(x => x.Rid);

        foreach (var edit in spec.Records)
        {
            if (edit.Remove)
            {
                if (actualByRid.ContainsKey(edit.Rid))
                    throw new InvalidDataException($"Managed reference RID {edit.Rid} was not removed.");
                continue;
            }

            if (!actualByRid.TryGetValue(edit.Rid, out var actualDesc))
                throw new InvalidDataException($"Managed reference RID {edit.Rid} was not written.");

            if (edit.ClassName != null && actualDesc.ClassName != edit.ClassName)
                throw new InvalidDataException($"Managed reference RID {edit.Rid} class mismatch: expected '{edit.ClassName}', got '{actualDesc.ClassName}'.");
            if (edit.NamespaceName != null && actualDesc.NamespaceName != edit.NamespaceName)
                throw new InvalidDataException($"Managed reference RID {edit.Rid} namespace mismatch: expected '{edit.NamespaceName}', got '{actualDesc.NamespaceName}'.");
            if (edit.AssemblyName != null && actualDesc.AssemblyName != edit.AssemblyName)
                throw new InvalidDataException($"Managed reference RID {edit.Rid} assembly mismatch: expected '{edit.AssemblyName}', got '{actualDesc.AssemblyName}'.");

            if (actualDesc.Rid == -2 || string.IsNullOrEmpty(actualDesc.ClassName))
                continue;

            if (edit.DataJson != null)
            {
                var schema = ResolveReferencedSchema(
                    file,
                    tree,
                    actualDesc.ClassName,
                    actualDesc.NamespaceName,
                    actualDesc.AssemblyName)
                    ?? throw new InvalidDataException($"No exact TypeTree for verified managed reference RID {edit.Rid}.");
                var contract = BuildPayloadContract(schema);
                if (!StructuredContractValueCodec.VerifyParsedValue(
                        actualDesc.Data,
                        contract,
                        edit.DataJson,
                        actualDesc.ClassName,
                        out string verifyError))
                {
                    throw new InvalidDataException($"Managed reference RID {edit.Rid} payload verification failed: {verifyError}");
                }
            }
        }
    }

    private sealed record RegistryLayoutInfo(
        int VersionIndex,
        int RefIdsIndex,
        int ArrayIndex,
        int PrototypeIndex,
        int RidNodeIndex,
        int TypeNodeIndex,
        int DataNodeIndex,
        bool RegistryAlign,
        bool VersionAlign,
        bool RefIdsAlign,
        bool RefAlign,
        bool RidAlign,
        bool TypeAlign,
        bool DataAlign);

    private static RegistryLayoutInfo ReadRegistryLayoutInfo(
        List<TypeTreeNode> nodes,
        int[] siblings,
        int registryIndex)
    {
        int registryEnd = siblings[registryIndex];
        int versionIndex = registryIndex + 1;
        if (versionIndex >= registryEnd || nodes[versionIndex].m_Name != "version")
            throw new InvalidDataException("Registry version TypeTree field is missing.");

        int refIdsIndex = siblings[versionIndex] < registryEnd ? siblings[versionIndex] : -1;
        int arrayIndex = refIdsIndex >= 0
            && refIdsIndex + 1 < siblings[refIdsIndex]
            && nodes[refIdsIndex + 1].m_Type == "Array"
            ? refIdsIndex + 1
            : -1;
        bool refIdsAlign = (refIdsIndex >= 0 && (nodes[refIdsIndex].m_MetaFlag & 0x4000) != 0)
            || (arrayIndex >= 0 && (nodes[arrayIndex].m_MetaFlag & 0x4000) != 0);

        int prototype = nodes.FindIndex(registryIndex + 1, registryEnd - registryIndex - 1, n => n.m_Type == "ReferencedObject");
        if (prototype < 0)
            throw new InvalidDataException("Registry ReferencedObject prototype is missing.");

        int ridNode = -1, typeNode = -1, dataNode = -1;
        for (int i = prototype + 1; i < siblings[prototype]; i = siblings[i])
        {
            if (nodes[i].m_Name == "rid" && (nodes[i].m_Type == "SInt64" || nodes[i].m_Type == "long long"))
                ridNode = i;
            if (nodes[i].m_Type == "ReferencedManagedType")
                typeNode = i;
            if (nodes[i].m_Type == "ReferencedObjectData")
                dataNode = i;
        }
        if (typeNode < 0 || dataNode < 0)
            throw new InvalidDataException("Registry record type/data nodes are missing.");

        return new RegistryLayoutInfo(
            VersionIndex: versionIndex,
            RefIdsIndex: refIdsIndex,
            ArrayIndex: arrayIndex,
            PrototypeIndex: prototype,
            RidNodeIndex: ridNode,
            TypeNodeIndex: typeNode,
            DataNodeIndex: dataNode,
            RegistryAlign: (nodes[registryIndex].m_MetaFlag & 0x4000) != 0,
            VersionAlign: (nodes[versionIndex].m_MetaFlag & 0x4000) != 0,
            RefIdsAlign: refIdsAlign,
            RefAlign: (nodes[prototype].m_MetaFlag & 0x4000) != 0,
            RidAlign: ridNode >= 0 && (nodes[ridNode].m_MetaFlag & 0x4000) != 0,
            TypeAlign: (nodes[typeNode].m_MetaFlag & 0x4000) != 0,
            DataAlign: (nodes[dataNode].m_MetaFlag & 0x4000) != 0);
    }

    private static Dictionary<long, RawPayloadSlice> CaptureRawPayloads(
        SerializedObjectContext ctx,
        TypeTree host,
        ObjectReader reader,
        RegistryLayoutInfo layoutInfo,
        long registryStart)
    {
        var result = new Dictionary<long, RawPayloadSlice>();
        reader.Position = registryStart;
        int version = reader.ReadInt32();
        if (layoutInfo.VersionAlign)
            reader.AlignStream();

        if (version == 2)
        {
            int count = reader.ReadInt32();
            for (int idx = 0; idx < count; idx++)
            {
                long rid = reader.ReadInt64();
                if (layoutInfo.RidAlign)
                    reader.AlignStream();
                string cls = reader.ReadAlignedString();
                string ns = reader.ReadAlignedString();
                string asm = reader.ReadAlignedString();
                if (layoutInfo.TypeAlign)
                    reader.AlignStream();

                long dataStart = reader.Position;
                SkipRecordPayload(ctx.SerializedFile, host, reader, rid, cls, ns, asm);
                long dataEnd = reader.Position;
                if (!result.TryAdd(rid, new RawPayloadSlice(CopySlice(ctx.FileBytes, dataStart, dataEnd), dataStart)))
                    throw new InvalidDataException($"Duplicate managed reference RID {rid}.");

                if (layoutInfo.DataAlign)
                    reader.AlignStream();
                if (layoutInfo.RefAlign)
                    reader.AlignStream();
            }
            if (layoutInfo.RefIdsAlign)
                reader.AlignStream();
        }
        else if (version == 1)
        {
            int entryIndex = 0;
            while (true)
            {
                string cls = reader.ReadAlignedString();
                string ns = reader.ReadAlignedString();
                string asm = reader.ReadAlignedString();
                if (layoutInfo.TypeAlign)
                    reader.AlignStream();

                if (cls == "Terminus" && ns == "UnityEngine.DMAT" && asm == "FAKE_ASM")
                {
                    if (layoutInfo.RefAlign)
                        reader.AlignStream();
                    break;
                }

                long dataStart = reader.Position;
                SkipRecordPayload(ctx.SerializedFile, host, reader, entryIndex, cls, ns, asm);
                long dataEnd = reader.Position;
                result[entryIndex] = new RawPayloadSlice(CopySlice(ctx.FileBytes, dataStart, dataEnd), dataStart);

                if (layoutInfo.DataAlign)
                    reader.AlignStream();
                if (layoutInfo.RefAlign)
                    reader.AlignStream();
                entryIndex++;
            }
        }
        else
        {
            throw new InvalidDataException($"Unsupported ManagedReferencesRegistry version {version}.");
        }

        if (layoutInfo.RegistryAlign)
            reader.AlignStream();

        return result;
    }

    private static void SkipRecordPayload(
        SerializedFile file,
        TypeTree host,
        ObjectReader reader,
        long rid,
        string cls,
        string ns,
        string asm)
    {
        if (rid == -2 || string.IsNullOrEmpty(cls))
            return;
        var schema = ResolveReferencedSchema(file, host, cls, ns, asm);
        if (schema?.m_Nodes is not { Count: > 0 } refNodes)
            throw new InvalidDataException($"Missing TypeTree for RID {rid} ({ns}.{cls}, {asm}).");
        var refNextSibling = TypeTreeHelper.GetNextSiblingTable(refNodes);
        for (int r = 1; r < refNodes.Count; r++)
        {
            if (refNodes[r].m_Type == "ManagedReferencesRegistry")
            {
                r = refNextSibling[r] - 1;
                continue;
            }
            TypeTreeHelper.SkipNode(refNodes, refNextSibling, reader, ref r);
        }
        if ((refNodes[0].m_MetaFlag & 0x4000) != 0)
            reader.AlignStream();
    }

    private static byte[] CopySlice(byte[] source, long start, long end)
    {
        int length = checked((int)(end - start));
        if (length == 0)
            return Array.Empty<byte>();
        var copy = new byte[length];
        Buffer.BlockCopy(source, checked((int)start), copy, 0, length);
        return copy;
    }

    internal sealed record RegistryRecord(
        long Rid,
        string ClassName,
        string NamespaceName,
        string AssemblyName,
        OrderedDictionary Data,
        byte[]? RawPayloadBytes = null,
        StructuredTypeContract? ParsedContract = null,
        StructuredContractValue? ParsedValue = null,
        long OriginalStartOffset = -1);

    internal static List<RegistryRecord> ReadRegistryDescriptors(OrderedDictionary registry)
    {
        int version = registry["version"] is int v ? v
            : throw new InvalidDataException("ManagedReferencesRegistry version is missing.");
        var records = new List<RegistryRecord>();
        if (version is 2 or 3)
        {
            if (registry["RefIds"] is not IList list)
                throw new InvalidDataException($"ManagedReferencesRegistry v{version} RefIds is missing.");
            foreach (var item in list)
            {
                if (item is not OrderedDictionary record || record["rid"] is not long rid
                    || record["type"] is not OrderedDictionary type
                    || type["class"] is not string cls || type["ns"] is not string ns
                    || type["asm"] is not string asm || record["data"] is not OrderedDictionary data)
                    throw new InvalidDataException($"ManagedReferencesRegistry v{version} contains a malformed record.");
                records.Add(new RegistryRecord(rid, cls, ns, asm, data));
            }
        }
        else if (version == 1)
        {
            for (int i = 0; i < registry.Count - 1; i++)
            {
                string key = i.ToString("D8", System.Globalization.CultureInfo.InvariantCulture);
                if (registry[key] is not OrderedDictionary record
                    || record["type"] is not OrderedDictionary type
                    || type["class"] is not string cls || type["ns"] is not string ns
                    || type["asm"] is not string asm || record["data"] is not OrderedDictionary data)
                    throw new InvalidDataException($"ManagedReferencesRegistry v1 record {key} is malformed.");
                records.Add(new RegistryRecord(i, cls, ns, asm, data));
            }
        }
        else
        {
            throw new InvalidDataException($"Unsupported ManagedReferencesRegistry version {version}.");
        }
        return records;
    }

    private static List<RegistryRecord> BuildRecords(
        SerializedFile file,
        TypeTree tree,
        OrderedDictionary registry,
        Dictionary<long, RawPayloadSlice> rawPayloads,
        ManagedReferenceEditSpec spec)
    {
        int version = registry["version"] is int v ? v
            : throw new InvalidDataException("ManagedReferencesRegistry version is missing.");
        var records = ReadRegistryDescriptors(registry)
            .Select(r => rawPayloads.TryGetValue(r.Rid, out var raw)
                ? r with { RawPayloadBytes = raw.Bytes, OriginalStartOffset = raw.OriginalStartOffset }
                : r)
            .ToList();

        var byRid = records.ToDictionary(x => x.Rid);
        foreach (var edit in spec.Records)
        {
            if (edit.Rid < 0)
                throw new InvalidDataException($"Invalid managed reference RID {edit.Rid}.");
            if (edit.Remove)
            {
                if (edit.ClassName != null || edit.NamespaceName != null || edit.AssemblyName != null || edit.DataJson != null)
                    throw new InvalidDataException($"Cannot update and remove managed reference RID {edit.Rid} in one record.");
                if (!byRid.Remove(edit.Rid))
                    throw new InvalidDataException($"Cannot remove unknown managed reference RID {edit.Rid}.");
                continue;
            }

            if (byRid.TryGetValue(edit.Rid, out var current))
            {
                string cls = edit.ClassName ?? current.ClassName;
                string ns = edit.NamespaceName ?? current.NamespaceName;
                string asm = edit.AssemblyName ?? current.AssemblyName;
                bool typeChanged = cls != current.ClassName || ns != current.NamespaceName || asm != current.AssemblyName;
                if (typeChanged && edit.DataJson == null)
                {
                    throw new InvalidDataException(
                        $"Changing managed reference RID {edit.Rid} from ({current.NamespaceName}.{current.ClassName}, {current.AssemblyName}) to ({ns}.{cls}, {asm}) requires DataJson.");
                }

                if (edit.DataJson != null)
                {
                    var (data, contract, parsedValue) = ParseData(file, tree, cls, ns, asm, edit.DataJson);
                    byRid[edit.Rid] = new RegistryRecord(edit.Rid, cls, ns, asm, data, RawPayloadBytes: null, contract, parsedValue);
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(edit.ClassName) || edit.DataJson == null)
                    throw new InvalidDataException($"A new managed reference RID {edit.Rid} requires type and DataJson.");
                var (data, contract, parsedValue) = ParseData(
                    file,
                    tree,
                    edit.ClassName!,
                    edit.NamespaceName ?? string.Empty,
                    edit.AssemblyName ?? string.Empty,
                    edit.DataJson);
                byRid.Add(edit.Rid, new RegistryRecord(
                    edit.Rid,
                    edit.ClassName!,
                    edit.NamespaceName ?? string.Empty,
                    edit.AssemblyName ?? string.Empty,
                    data,
                    RawPayloadBytes: null,
                    contract,
                    parsedValue));
            }
        }

        var existingIds = records.Select(r => r.Rid).ToHashSet();
        var added = byRid.Values.Where(x => !existingIds.Contains(x.Rid));
        if (version == 1)
            added = added.OrderBy(x => x.Rid);

        var result = records.Where(x => byRid.ContainsKey(x.Rid)).Select(x => byRid[x.Rid])
            .Concat(added)
            .ToList();

        if (version == 1)
        {
            for (int i = 0; i < result.Count; i++)
            {
                if (result[i].Rid != i)
                {
                    throw new InvalidDataException(
                        $"ManagedReferencesRegistry v1 requires contiguous sequential RIDs starting at 0; expected RID {i} at index {i}, got {result[i].Rid}.");
                }
            }
        }

        return result;
    }

    internal static TypeTree? ResolveReferencedSchema(
        SerializedFile file,
        TypeTree host,
        string cls,
        string ns,
        string asm)
    {
        return TypeTreeHelper.ResolveReferencedType(file, cls, ns, asm, host.ReferencedTypeResolver)?.m_Type;
    }

    private static (OrderedDictionary Data, StructuredTypeContract Contract, StructuredContractValue Value) ParseData(
        SerializedFile file,
        TypeTree host,
        string cls,
        string ns,
        string asm,
        string json)
    {
        var schema = ResolveReferencedSchema(file, host, cls, ns, asm);
        if (schema?.m_Nodes is not { Count: > 0 })
            throw new InvalidDataException($"No exact TypeTree for managed reference ({ns}.{cls}, {asm}).");
        var contract = BuildPayloadContract(schema);
        var issues = new List<AssetEditValidationIssue>();
        if (!StructuredContractValueCodec.TryParseAndValidate(json, contract, cls, file, null, issues, out var value)
            || value is not StructuredStructValue structured)
            throw new InvalidDataException(string.Join("; ", issues.Select(x => x.Message)));
        var result = new OrderedDictionary();
        foreach (var field in structured.Fields)
            result[field.Key] = ToRawValue(field.Value);
        return (result, contract, structured);
    }

    private static StructuredTypeContract BuildPayloadContract(TypeTree schema)
    {
        var nodes = schema.m_Nodes;
        var siblings = TypeTreeHelper.GetNextSiblingTable(nodes);
        var fields = new List<StructuredFieldContract>();
        for (int i = 1; i < nodes.Count; i = siblings[i])
        {
            // Referenced types share the host registry. Unity includes its schema
            // in referenced TypeTrees but never writes a second registry here.
            if (nodes[i].m_Type == "ManagedReferencesRegistry") continue;
            if (!StructuredTypeContractBuilder.TryBuildContractCore(nodes, siblings, i, nodes[i].m_Name,
                    out var contract, out var rejection, depth: 0, managedPayload: true)
                || contract == null)
                throw new NotSupportedException(rejection?.Message ?? $"Unsupported managed payload field '{nodes[i].m_Name}'.");
            fields.Add(new StructuredFieldContract(nodes[i].m_Name, i, siblings[i], contract.Align4, contract));
        }
        bool rootAlign4 = (nodes[0].m_MetaFlag & 0x4000) != 0;
        return new StructuredTypeContract(StructuredContractKind.CompositeStruct, nodes[0].m_Type, 0, nodes.Count, 0, rootAlign4, 1, fields: fields);
    }

    private static object? ToRawValue(StructuredContractValue value) => value switch
    {
        StructuredPrimitiveValue primitive => primitive.Value,
        StructuredStringValue text => text.Text,
        StructuredPPtrValue pptr => new OrderedDictionary { ["m_FileID"] = pptr.FileId, ["m_PathID"] = pptr.PathId },
        StructuredStructValue structure => ToRawDictionary(structure.Fields),
        StructuredArrayValue array => array.Elements.Select(ToRawValue).ToList(),
        _ => throw new InvalidDataException("Unsupported managed payload value.")
    };

    private static OrderedDictionary ToRawDictionary(IReadOnlyDictionary<string, StructuredContractValue> fields)
    {
        var result = new OrderedDictionary();
        foreach (var field in fields) result[field.Key] = ToRawValue(field.Value);
        return result;
    }

    private static byte[] WriteRegistry(
        SerializedFile file,
        TypeTree host,
        RegistryLayoutInfo layoutInfo,
        OrderedDictionary original,
        IReadOnlyList<RegistryRecord> records,
        long alignmentBaseOffset,
        bool bigEndian)
    {
        int version = original["version"] is int v ? v : throw new InvalidDataException("Registry version is missing.");
        using var output = new MemoryStream();
        WriteInt32(output, version, bigEndian);
        if (layoutInfo.VersionAlign) AlignStream4(output, alignmentBaseOffset);
        if (version == 2)
        {
            WriteInt32(output, records.Count, bigEndian);
            foreach (var record in records)
            {
                WriteInt64(output, record.Rid, bigEndian);
                if (layoutInfo.RidAlign) AlignStream4(output, alignmentBaseOffset);
                WriteAlignedString(output, record.ClassName, bigEndian, alignmentBaseOffset);
                WriteAlignedString(output, record.NamespaceName, bigEndian, alignmentBaseOffset);
                WriteAlignedString(output, record.AssemblyName, bigEndian, alignmentBaseOffset);
                if (layoutInfo.TypeAlign) AlignStream4(output, alignmentBaseOffset);
                WritePayload(file, host, output, record, alignmentBaseOffset, bigEndian);
                if (layoutInfo.DataAlign) AlignStream4(output, alignmentBaseOffset);
                if (layoutInfo.RefAlign) AlignStream4(output, alignmentBaseOffset);
            }
            if (layoutInfo.RefIdsAlign) AlignStream4(output, alignmentBaseOffset);
        }
        else if (version == 1)
        {
            foreach (var record in records)
            {
                WriteAlignedString(output, record.ClassName, bigEndian, alignmentBaseOffset);
                WriteAlignedString(output, record.NamespaceName, bigEndian, alignmentBaseOffset);
                WriteAlignedString(output, record.AssemblyName, bigEndian, alignmentBaseOffset);
                if (layoutInfo.TypeAlign) AlignStream4(output, alignmentBaseOffset);
                WritePayload(file, host, output, record, alignmentBaseOffset, bigEndian);
                if (layoutInfo.DataAlign) AlignStream4(output, alignmentBaseOffset);
                if (layoutInfo.RefAlign) AlignStream4(output, alignmentBaseOffset);
            }
            WriteAlignedString(output, "Terminus", bigEndian, alignmentBaseOffset);
            WriteAlignedString(output, "UnityEngine.DMAT", bigEndian, alignmentBaseOffset);
            WriteAlignedString(output, "FAKE_ASM", bigEndian, alignmentBaseOffset);
            if (layoutInfo.TypeAlign || layoutInfo.RefAlign) AlignStream4(output, alignmentBaseOffset);
        }
        else throw new InvalidDataException($"Unsupported ManagedReferencesRegistry version {version}.");

        if (layoutInfo.RegistryAlign) AlignStream4(output, alignmentBaseOffset);
        return output.ToArray();
    }

    private static void WritePayload(
        SerializedFile file,
        TypeTree host,
        MemoryStream output,
        RegistryRecord record,
        long alignmentBaseOffset,
        bool bigEndian)
    {
        if (record.Rid == -2 || string.IsNullOrEmpty(record.ClassName))
            return;
        if (record.RawPayloadBytes != null)
        {
            int newMod4 = (int)((output.Position + alignmentBaseOffset) & 3L);
            int origMod4 = record.OriginalStartOffset >= 0 ? (int)(record.OriginalStartOffset & 3L) : newMod4;
            if (newMod4 == origMod4)
            {
                output.Write(record.RawPayloadBytes);
                return;
            }

            RealignPayload(file, host, record, output, alignmentBaseOffset, bigEndian);
            return;
        }
        if (record.ParsedContract != null && record.ParsedValue != null)
        {
            StructuredContractValueCodec.WriteBinary(output, record.ParsedContract, record.ParsedValue, record.ClassName, alignmentBaseOffset, bigEndian);
            return;
        }
        throw new InvalidDataException($"Managed reference RID {record.Rid} has no validated payload.");
    }

    private static void RealignPayload(
        SerializedFile file,
        TypeTree host,
        RegistryRecord record,
        MemoryStream output,
        long alignmentBaseOffset,
        bool bigEndian)
    {
        var schema = ResolveReferencedSchema(file, host, record.ClassName, record.NamespaceName, record.AssemblyName);
        if (schema?.m_Nodes is not { Count: > 0 } refNodes)
            throw new InvalidDataException($"Missing TypeTree for RID {record.Rid} ({record.NamespaceName}.{record.ClassName}, {record.AssemblyName}).");

        byte[] raw = record.RawPayloadBytes!;
        int originalMod4 = (int)(record.OriginalStartOffset & 3L);
        byte[] paddedSource = originalMod4 == 0 ? raw : new byte[originalMod4 + raw.Length];
        if (originalMod4 != 0)
            Buffer.BlockCopy(raw, 0, paddedSource, originalMod4, raw.Length);

        using var inputStream = new ReadOnlyMemoryStream(paddedSource);
        using var endianReader = new EndianBinaryReader(inputStream, bigEndian ? EndianType.BigEndian : EndianType.LittleEndian);
        var syntheticInfo = new ObjectInfo
        {
            byteStart = originalMod4,
            byteSize = checked((uint)raw.Length),
            classID = (int)ClassIDType.MonoBehaviour,
            m_PathID = record.Rid
        };
        var reader = new ObjectReader(endianReader, file, syntheticInfo);
        reader.Reset();

        var refNextSibling = TypeTreeHelper.GetNextSiblingTable(refNodes);
        for (int r = 1; r < refNodes.Count; r++)
        {
            if (refNodes[r].m_Type == "ManagedReferencesRegistry")
            {
                r = refNextSibling[r] - 1;
                continue;
            }
            RealignNode(refNodes, refNextSibling, reader, paddedSource, output, alignmentBaseOffset, ref r, depth: 0);
        }

        if ((refNodes[0].m_MetaFlag & 0x4000) != 0)
        {
            AlignReaderStream4Checked(reader);
            AlignStream4(output, alignmentBaseOffset);
        }

        if (reader.Position != originalMod4 + raw.Length)
        {
            throw new InvalidDataException(
                $"Managed reference RID {record.Rid} re-alignment consumed {reader.Position - originalMod4} of {raw.Length} bytes.");
        }
    }

    internal static void RealignNode(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        byte[] sourceBytes,
        MemoryStream output,
        long alignmentBaseOffset,
        ref int index,
        int depth)
    {
        TypeTreeHelper.ValidateDepth(depth);
        var node = nodes[index];
        if (node.m_Type == "BoundRawFrame"
            || (reader.HasSharedTypeTrees && (node.m_TypeFlags & TypeTreeHelper.RegistryFrameFlag) != 0))
        {
            throw new InvalidDataException($"Cannot re-align opaque registry frame at '{node.m_Name}'.");
        }

        var typeName = node.m_Type;
        bool align = (node.m_MetaFlag & 0x4000) != 0;

        if (TryGetFixedPrimitiveByteSize(node, out int scalarBytes))
        {
            CopyExactFromReader(reader, sourceBytes, output, scalarBytes);
        }
        else
        {
            switch (typeName)
            {
                case "string":
                    {
                        EnsureReadable(reader, 4);
                        long lenPos = reader.Position;
                        int length = reader.ReadInt32();
                        if (length < 0)
                            throw new InvalidDataException($"Invalid string length {length}.");
                        output.Write(sourceBytes, checked((int)lenPos), 4);
                        if (length > 0)
                        {
                            CopyExactFromReader(reader, sourceBytes, output, length);
                            AlignReaderStream4Checked(reader);
                            AlignStream4(output, alignmentBaseOffset);
                        }
                        index = nextSibling[index] - 1;
                        break;
                    }
                case "map":
                    {
                        int mapEnd = nextSibling[index];
                        if (index + 1 < mapEnd && (nodes[index + 1].m_MetaFlag & 0x4000) != 0)
                            align = true;
                        bool pairAlign = index + 3 < mapEnd && (nodes[index + 3].m_MetaFlag & 0x4000) != 0;
                        int firstIndex = index + 4;
                        int secondIndex = firstIndex < mapEnd ? nextSibling[firstIndex] : mapEnd;
                        index = mapEnd - 1;
                        EnsureReadable(reader, 4);
                        long sizePos = reader.Position;
                        int size = reader.ReadInt32();
                        if (size < 0)
                            throw new InvalidDataException($"Invalid map size: {size}.");
                        if (size > 0 && (firstIndex >= mapEnd || secondIndex >= mapEnd))
                            throw new InvalidDataException("Invalid map TypeTree node layout.");
                        output.Write(sourceBytes, checked((int)sizePos), 4);
                        for (int j = 0; j < size; j++)
                        {
                            long posBefore = reader.Position;
                            int tmp1 = firstIndex;
                            int tmp2 = secondIndex;
                            RealignNode(nodes, nextSibling, reader, sourceBytes, output, alignmentBaseOffset, ref tmp1, depth + 1);
                            RealignNode(nodes, nextSibling, reader, sourceBytes, output, alignmentBaseOffset, ref tmp2, depth + 1);
                            if (pairAlign)
                            {
                                AlignReaderStream4Checked(reader);
                                AlignStream4(output, alignmentBaseOffset);
                            }
                            if (j == 0 && reader.Position == posBefore && size > AssetReaderLimits.DefaultMaxEmptyStructElements)
                                throw new InvalidDataException($"Empty map element count {size} exceeds limit.");
                        }
                        break;
                    }
                case "TypelessData":
                    {
                        EnsureReadable(reader, 4);
                        long sizePos = reader.Position;
                        int size = reader.ReadInt32();
                        if (size < 0)
                            throw new InvalidDataException($"Invalid TypelessData size: {size}.");
                        output.Write(sourceBytes, checked((int)sizePos), 4);
                        if (size > 0)
                            CopyExactFromReader(reader, sourceBytes, output, size);
                        index = nextSibling[index] - 1;
                        break;
                    }
                case "ManagedReferencesRegistry":
                    index = nextSibling[index] - 1;
                    return;
                default:
                    {
                        if (index < nodes.Count - 1 && nodes[index + 1].m_Type == "Array")
                        {
                            int arrayEnd = nextSibling[index];
                            if ((nodes[index + 1].m_MetaFlag & 0x4000) != 0)
                                align = true;
                            int elemIndex = index + 3;
                            index = arrayEnd - 1;
                            EnsureReadable(reader, 4);
                            long sizePos = reader.Position;
                            int size = reader.ReadInt32();
                            if (size < 0)
                                throw new InvalidDataException($"Invalid Array size: {size}.");
                            if (size > 0 && elemIndex >= arrayEnd)
                                throw new InvalidDataException("Invalid Array TypeTree node layout.");
                            output.Write(sourceBytes, checked((int)sizePos), 4);
                            if (size > 0
                                && (nodes[elemIndex].m_MetaFlag & 0x4000) == 0
                                && TryGetFixedPrimitiveByteSize(nodes[elemIndex], out int elemBytes))
                            {
                                CopyExactFromReader(reader, sourceBytes, output, checked((long)size * elemBytes));
                            }
                            else
                            {
                                for (int j = 0; j < size; j++)
                                {
                                    long posBefore = reader.Position;
                                    int tmp = elemIndex;
                                    RealignNode(nodes, nextSibling, reader, sourceBytes, output, alignmentBaseOffset, ref tmp, depth + 1);
                                    if (j == 0 && reader.Position == posBefore && size > AssetReaderLimits.DefaultMaxEmptyStructElements)
                                        throw new InvalidDataException($"Empty Array element count {size} exceeds limit.");
                                }
                            }
                        }
                        else
                        {
                            int childStart = index + 1;
                            int childEnd = nextSibling[index];
                            index = childEnd - 1;
                            for (int j = childStart; j < childEnd; j++)
                            {
                                RealignNode(nodes, nextSibling, reader, sourceBytes, output, alignmentBaseOffset, ref j, depth + 1);
                            }
                        }
                        break;
                    }
            }
        }

        if (align)
        {
            AlignReaderStream4Checked(reader);
            AlignStream4(output, alignmentBaseOffset);
        }
    }

    private static void EnsureReadable(ObjectReader reader, long byteCount)
    {
        if (byteCount < 0 || reader.RemainingBytes < byteCount)
            throw new EndOfStreamException($"Trying to read {byteCount} bytes, but only {reader.RemainingBytes} bytes remain.");
    }

    private static void AlignReaderStream4Checked(ObjectReader reader)
    {
        long mod = reader.Position & 3L;
        if (mod == 0)
            return;
        long pad = 4L - mod;
        EnsureReadable(reader, pad);
        reader.Position += pad;
    }

    private static void CopyExactFromReader(ObjectReader reader, byte[] sourceBytes, MemoryStream output, long byteCount)
    {
        EnsureReadable(reader, byteCount);
        long pos = reader.Position;
        long end = checked(pos + byteCount);
        if (pos < 0 || end > sourceBytes.Length)
            throw new EndOfStreamException($"Trying to copy {byteCount} bytes at offset {pos}, exceeding source buffer length {sourceBytes.Length}.");
        if (byteCount > 0)
        {
            output.Write(sourceBytes, checked((int)pos), checked((int)byteCount));
            reader.Position = end;
        }
    }

    private static bool TryGetFixedPrimitiveByteSize(TypeTreeNode node, out int byteSize)
    {
        switch (node.m_Type)
        {
            case "SInt8":
            case "UInt8":
            case "bool":
                byteSize = 1;
                return true;
            case "char":
                byteSize = node.m_ByteSize == 1 ? 1 : 2;
                return true;
            case "short":
            case "SInt16":
            case "UInt16":
            case "unsigned short":
                byteSize = 2;
                return true;
            case "int":
            case "SInt32":
            case "UInt32":
            case "unsigned int":
            case "Type*":
            case "float":
                byteSize = 4;
                return true;
            case "long long":
            case "SInt64":
            case "UInt64":
            case "unsigned long long":
            case "FileSize":
            case "double":
                byteSize = 8;
                return true;
            default:
                byteSize = 0;
                return false;
        }
    }

    private static void WriteAlignedString(MemoryStream output, string text, bool bigEndian, long alignmentBaseOffset)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        WriteInt32(output, bytes.Length, bigEndian);
        if (bytes.Length > 0)
        {
            output.Write(bytes);
            AlignStream4(output, alignmentBaseOffset);
        }
    }

    private static void WriteInt32(MemoryStream output, int value, bool bigEndian) =>
        EndianWriteHelper.WriteInt32(output, value, bigEndian);

    private static void WriteInt64(MemoryStream output, long value, bool bigEndian) =>
        EndianWriteHelper.WriteInt64(output, value, bigEndian);

    private static void AlignStream4(MemoryStream output, long alignmentBaseOffset)
    {
        while (((output.Position + alignmentBaseOffset) & 3) != 0) output.WriteByte(0);
    }

    internal static bool IsBigEndian(SerializedFile file) => file.header.m_Version >= SerializedFileFormatVersion.Unknown_9
        ? file.header.m_Endianess != 0
        : file.reader?.Endian == EndianType.BigEndian;
}
