#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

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

public sealed record ManagedReferenceEditSpec(
    IReadOnlyList<ManagedReferenceRecordEdit> Records);

/// <summary>
/// Writes Unity's v1/v2 ManagedReferencesRegistry while preserving the
/// ordinary fields of the owning object byte-for-byte. Dynamic payloads are
/// encoded from the exact referenced TypeTree, so type switches cannot invent
/// an incompatible binary shape.
/// </summary>
public static class ManagedReferenceEditor
{
    public static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        ClassIDType expectedClassId,
        ManagedReferenceEditSpec spec,
        TypeTree? externalTypeTree = null)
    {
        ArgumentNullException.ThrowIfNull(originalSerializedBytes);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(spec.Records);
        if (spec.Records.Count == 0)
            throw new ArgumentException("At least one managed-reference record edit is required.", nameof(spec));

        var duplicateEdits = spec.Records.GroupBy(x => x.Rid).FirstOrDefault(g => g.Count() > 1);
        if (duplicateEdits != null)
            throw new InvalidDataException($"Managed reference RID {duplicateEdits.Key} is edited more than once.");

        return SerializedFileObjectPatcher.PatchSingleObject(
            originalSerializedBytes,
            pathId,
            expectedClassId,
            ctx => RewriteObject(ctx, spec, externalTypeTree),
            (ctx, _) => VerifyObject(ctx, spec, externalTypeTree));
    }

    private static byte[] RewriteObject(
        SerializedObjectContext ctx,
        ManagedReferenceEditSpec spec,
        TypeTree? externalTypeTree)
    {
        if (IsBigEndian(ctx.SerializedFile))
            throw new NotSupportedException("Big-endian SerializedFile editing is not supported for managed references.");

        var tree = externalTypeTree ?? ctx.TargetInfo.serializedType?.m_Type
            ?? throw new NotSupportedException("SerializeReference editing requires a complete TypeTree.");
        var nodes = tree.m_Nodes;
        if (nodes.Count == 0)
            throw new InvalidDataException("SerializeReference TypeTree is empty.");

        int registryIndex = nodes.FindIndex(n => n.m_Level == 1 && n.m_Type == "ManagedReferencesRegistry");
        if (registryIndex < 0)
            throw new InvalidDataException("The object has no level-one ManagedReferencesRegistry.");

        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
        var layoutInfo = ReadRegistryLayoutInfo(nodes, nextSibling, registryIndex);
        using var input = new MemoryStream(ctx.FileBytes, writable: false);
        using var readerFile = FileReader.OpenPlain("managed_reference_edit.assets", input);
        readerFile.Endian = EndianType.LittleEndian;
        var reader = new ObjectReader(readerFile, ctx.SerializedFile, ctx.TargetInfo);
        reader.Reset();

        long registryStart = -1;
        long registryEnd = -1;
        Dictionary<long, byte[]>? rawPayloads = null;
        for (int i = 1; i < nodes.Count; i++)
        {
            if (i == registryIndex)
            {
                registryStart = reader.Position;
                rawPayloads = CaptureRawPayloads(
                    ctx,
                    tree,
                    reader,
                    layoutInfo,
                    registryStart);
                registryEnd = reader.Position;
                break;
            }
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
        }
        if (registryStart < 0 || registryEnd < registryStart || rawPayloads == null)
            throw new InvalidDataException("Could not locate the serialized managed-reference registry.");

        reader.Reset();
        var parsed = TypeTreeHelper.ReadType(tree, reader);
        if (parsed[nodes[registryIndex].m_Name] is not OrderedDictionary registry)
            throw new InvalidDataException("ManagedReferencesRegistry payload is malformed.");

        var records = BuildRecords(ctx.SerializedFile, tree, registry, rawPayloads, spec);

        foreach (var edit in spec.Records.Where(x => x.Remove))
        {
            if (IsRidReferenced(tree, parsed, edit.Rid, nodes[registryIndex].m_Name))
                throw new InvalidDataException($"Cannot remove managed reference RID {edit.Rid}: a serialized link still points to it.");

            foreach (var surviving in records)
            {
                if (surviving.Rid == -2 || string.IsNullOrEmpty(surviving.ClassName))
                    continue;
                var survivingSchema = ResolveReferencedSchema(
                    ctx.SerializedFile,
                    tree,
                    surviving.ClassName,
                    surviving.NamespaceName,
                    surviving.AssemblyName);
                if (survivingSchema?.m_Nodes is { Count: > 1 }
                    && IsRidReferenced(survivingSchema, surviving.Data, edit.Rid, skipRootNodeName: null))
                {
                    throw new InvalidDataException(
                        $"Cannot remove managed reference RID {edit.Rid}: surviving record RID {surviving.Rid} still links to it.");
                }
            }
        }

        byte[] replacement = WriteRegistry(
            ctx.SerializedFile,
            tree,
            layoutInfo,
            registry,
            records,
            registryStart);

        using var output = new MemoryStream(checked((int)Math.Min(int.MaxValue,
            ctx.TargetInfo.byteSize + replacement.Length + 64L)));
        output.Write(ctx.FileBytes, checked((int)ctx.TargetInfo.byteStart), checked((int)(registryStart - ctx.TargetInfo.byteStart)));
        output.Write(replacement);
        output.Write(ctx.FileBytes, checked((int)registryEnd), checked((int)(ctx.TargetInfo.byteStart + ctx.TargetInfo.byteSize - registryEnd)));
        return output.ToArray();
    }

    private static void VerifyObject(SerializedObjectContext ctx, ManagedReferenceEditSpec spec, TypeTree? externalTypeTree)
    {
        if (IsBigEndian(ctx.SerializedFile))
            throw new NotSupportedException("Big-endian SerializedFile verification is not supported for managed references.");

        var tree = externalTypeTree ?? ctx.TargetInfo.serializedType?.m_Type
            ?? throw new NotSupportedException("SerializeReference verification requires a complete TypeTree.");
        using var input = new MemoryStream(ctx.FileBytes, writable: false);
        using var readerFile = FileReader.OpenPlain("managed_reference_verify.assets", input);
        readerFile.Endian = EndianType.LittleEndian;
        var reader = new ObjectReader(readerFile, ctx.SerializedFile, ctx.TargetInfo);
        var parsed = TypeTreeHelper.ReadType(tree, reader);
        long consumed = reader.Position - ctx.TargetInfo.byteStart;
        if (consumed != ctx.TargetInfo.byteSize)
            throw new InvalidDataException($"Edited object consumed {consumed} bytes, expected {ctx.TargetInfo.byteSize}.");

        var registryNode = tree.m_Nodes.Single(n => n.m_Level == 1 && n.m_Type == "ManagedReferencesRegistry");
        if (parsed[registryNode.m_Name] is not OrderedDictionary registry)
            throw new InvalidDataException("Edited managed-reference registry could not be read back.");
        var actualRecords = ReadRegistryDescriptors(registry);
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
                    ctx.SerializedFile,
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

    private static Dictionary<long, byte[]> CaptureRawPayloads(
        SerializedObjectContext ctx,
        TypeTree host,
        ObjectReader reader,
        RegistryLayoutInfo layoutInfo,
        long registryStart)
    {
        var result = new Dictionary<long, byte[]>();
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
                result[rid] = CopySlice(ctx.FileBytes, dataStart, dataEnd);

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
                result[entryIndex] = CopySlice(ctx.FileBytes, dataStart, dataEnd);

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
        if (schema?.m_Nodes is not { Count: > 1 } refNodes)
            return;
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

    private static bool IsRidReferenced(
        TypeTree tree,
        OrderedDictionary data,
        long targetRid,
        string? skipRootNodeName)
    {
        var nodes = tree.m_Nodes;
        if (nodes.Count <= 1)
            return false;
        var siblings = TypeTreeHelper.GetNextSiblingTable(nodes);
        for (int i = 1; i < nodes.Count; i = siblings[i])
        {
            var node = nodes[i];
            if (skipRootNodeName != null && node.m_Name == skipRootNodeName && node.m_Type == "ManagedReferencesRegistry")
                continue;
            if (node.m_Type == "ManagedReferencesRegistry")
                continue;
            if (!data.Contains(node.m_Name))
                continue;
            if (NodeContainsManagedRid(nodes, siblings, i, data[node.m_Name], targetRid))
                return true;
        }
        return false;
    }

    private static bool NodeContainsManagedRid(
        List<TypeTreeNode> nodes,
        int[] siblings,
        int nodeIndex,
        object? value,
        long targetRid)
    {
        if (value == null)
            return false;
        var node = nodes[nodeIndex];
        if (ManagedReferenceEditLayout.IsLink(node.m_Type))
            return value is IDictionary linkDict && linkDict["rid"] is long valueRid && valueRid == targetRid;

        int nodeEnd = siblings[nodeIndex];
        if (node.m_Type == "map" && nodeIndex + 4 < nodeEnd && nodes[nodeIndex + 1].m_Type == "Array")
        {
            int firstIndex = nodeIndex + 4;
            int secondIndex = siblings[firstIndex];
            if (secondIndex < nodeEnd && value is IEnumerable pairs)
            {
                foreach (var item in pairs)
                {
                    if (item is KeyValuePair<object, object> kvp)
                    {
                        if (NodeContainsManagedRid(nodes, siblings, firstIndex, kvp.Key, targetRid)
                            || NodeContainsManagedRid(nodes, siblings, secondIndex, kvp.Value, targetRid))
                            return true;
                    }
                }
            }
            return false;
        }

        if (nodeIndex + 1 < nodeEnd && nodes[nodeIndex + 1].m_Type == "Array")
        {
            int elemIndex = nodeIndex + 3;
            if (elemIndex < nodeEnd && value is IEnumerable items && value is not string)
            {
                foreach (var item in items)
                {
                    if (NodeContainsManagedRid(nodes, siblings, elemIndex, item, targetRid))
                        return true;
                }
            }
            return false;
        }

        if (node.m_Type == "Array")
        {
            int elemIndex = nodeIndex + 2;
            if (elemIndex < nodeEnd && value is IEnumerable items && value is not string)
            {
                foreach (var item in items)
                {
                    if (NodeContainsManagedRid(nodes, siblings, elemIndex, item, targetRid))
                        return true;
                }
            }
            return false;
        }

        if (value is IDictionary dict)
        {
            for (int child = nodeIndex + 1; child < nodeEnd; child = siblings[child])
            {
                var childNode = nodes[child];
                if (childNode.m_Type == "ManagedReferencesRegistry")
                    continue;
                if (!dict.Contains(childNode.m_Name))
                    continue;
                if (NodeContainsManagedRid(nodes, siblings, child, dict[childNode.m_Name], targetRid))
                    return true;
            }
        }
        return false;
    }

    private sealed record RegistryRecord(
        long Rid,
        string ClassName,
        string NamespaceName,
        string AssemblyName,
        OrderedDictionary Data,
        byte[]? RawPayloadBytes = null,
        StructuredTypeContract? ParsedContract = null,
        StructuredContractValue? ParsedValue = null);

    private static List<RegistryRecord> ReadRegistryDescriptors(OrderedDictionary registry)
    {
        int version = registry["version"] is int v ? v
            : throw new InvalidDataException("ManagedReferencesRegistry version is missing.");
        var records = new List<RegistryRecord>();
        if (version == 2)
        {
            if (registry["RefIds"] is not IList list)
                throw new InvalidDataException("ManagedReferencesRegistry v2 RefIds is missing.");
            foreach (var item in list)
            {
                if (item is not OrderedDictionary record || record["rid"] is not long rid
                    || record["type"] is not OrderedDictionary type
                    || type["class"] is not string cls || type["ns"] is not string ns
                    || type["asm"] is not string asm || record["data"] is not OrderedDictionary data)
                    throw new InvalidDataException("ManagedReferencesRegistry v2 contains a malformed record.");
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
        Dictionary<long, byte[]> rawPayloads,
        ManagedReferenceEditSpec spec)
    {
        int version = registry["version"] is int v ? v
            : throw new InvalidDataException("ManagedReferencesRegistry version is missing.");
        var records = ReadRegistryDescriptors(registry)
            .Select(r => rawPayloads.TryGetValue(r.Rid, out var raw) ? r with { RawPayloadBytes = raw } : r)
            .ToList();

        var byRid = records.ToDictionary(x => x.Rid);
        foreach (var edit in spec.Records)
        {
            if (edit.Rid < 0 && edit.Rid != -2)
                throw new InvalidDataException($"Invalid managed reference RID {edit.Rid}.");
            if (edit.Remove)
            {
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

                if (edit.DataJson == null)
                {
                    byRid[edit.Rid] = current with { ClassName = cls, NamespaceName = ns, AssemblyName = asm };
                }
                else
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

    private static TypeTree? ResolveReferencedSchema(
        SerializedFile file,
        TypeTree host,
        string cls,
        string ns,
        string asm)
    {
        var exact = file.m_RefTypes?
            .Where(x => x.m_KlassName == cls && x.m_NameSpace == ns && x.m_AsmName == asm && x.m_Type != null)
            .ToArray();
        if (exact is { Length: > 0 })
            return exact.Single().m_Type;
        return host.ReferencedTypeResolver?.Invoke(cls, ns, asm);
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
        if (schema?.m_Nodes is not { Count: > 1 })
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
            if (nodes[i].m_Type == "ManagedReferencesRegistry")
                throw new NotSupportedException("Nested SerializeReference payload editing requires an explicit nested registry operation.");
            if (!StructuredTypeContractBuilder.TryBuildContract(nodes, siblings, i, nodes[i].m_Name, out var contract, out var rejection)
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
        TypeTree tree,
        RegistryLayoutInfo layoutInfo,
        OrderedDictionary original,
        IReadOnlyList<RegistryRecord> records,
        long alignmentBaseOffset)
    {
        int version = original["version"] is int v ? v : throw new InvalidDataException("Registry version is missing.");
        using var output = new MemoryStream();
        WriteInt32(output, version, bigEndian: false);
        if (layoutInfo.VersionAlign) AlignStream4(output, alignmentBaseOffset);
        if (version == 2)
        {
            WriteInt32(output, records.Count, bigEndian: false);
            foreach (var record in records)
            {
                WriteInt64(output, record.Rid, bigEndian: false);
                if (layoutInfo.RidAlign) AlignStream4(output, alignmentBaseOffset);
                WriteAlignedString(output, record.ClassName, bigEndian: false, alignmentBaseOffset);
                WriteAlignedString(output, record.NamespaceName, bigEndian: false, alignmentBaseOffset);
                WriteAlignedString(output, record.AssemblyName, bigEndian: false, alignmentBaseOffset);
                if (layoutInfo.TypeAlign) AlignStream4(output, alignmentBaseOffset);
                WritePayload(output, file, tree, record, alignmentBaseOffset);
                if (layoutInfo.DataAlign) AlignStream4(output, alignmentBaseOffset);
                if (layoutInfo.RefAlign) AlignStream4(output, alignmentBaseOffset);
            }
            if (layoutInfo.RefIdsAlign) AlignStream4(output, alignmentBaseOffset);
        }
        else if (version == 1)
        {
            foreach (var record in records)
            {
                WriteAlignedString(output, record.ClassName, bigEndian: false, alignmentBaseOffset);
                WriteAlignedString(output, record.NamespaceName, bigEndian: false, alignmentBaseOffset);
                WriteAlignedString(output, record.AssemblyName, bigEndian: false, alignmentBaseOffset);
                if (layoutInfo.TypeAlign) AlignStream4(output, alignmentBaseOffset);
                WritePayload(output, file, tree, record, alignmentBaseOffset);
                if (layoutInfo.DataAlign) AlignStream4(output, alignmentBaseOffset);
                if (layoutInfo.RefAlign) AlignStream4(output, alignmentBaseOffset);
            }
            WriteAlignedString(output, "Terminus", bigEndian: false, alignmentBaseOffset);
            WriteAlignedString(output, "UnityEngine.DMAT", bigEndian: false, alignmentBaseOffset);
            WriteAlignedString(output, "FAKE_ASM", bigEndian: false, alignmentBaseOffset);
            if (layoutInfo.TypeAlign || layoutInfo.RefAlign) AlignStream4(output, alignmentBaseOffset);
        }
        else throw new InvalidDataException($"Unsupported ManagedReferencesRegistry version {version}.");

        if (layoutInfo.RegistryAlign) AlignStream4(output, alignmentBaseOffset);
        return output.ToArray();
    }

    private static void WritePayload(MemoryStream output, SerializedFile file, TypeTree host, RegistryRecord record, long alignmentBaseOffset)
    {
        if (record.Rid == -2 || string.IsNullOrEmpty(record.ClassName))
            return;
        if (record.RawPayloadBytes != null)
        {
            output.Write(record.RawPayloadBytes);
            return;
        }
        if (record.ParsedContract != null && record.ParsedValue != null)
        {
            StructuredContractValueCodec.WriteBinary(output, record.ParsedContract, record.ParsedValue, record.ClassName, alignmentBaseOffset);
            return;
        }
        var schema = ResolveReferencedSchema(file, host, record.ClassName, record.NamespaceName, record.AssemblyName);
        if (schema?.m_Nodes is not { Count: > 1 })
            throw new InvalidDataException($"No exact TypeTree for managed reference RID {record.Rid} ({record.NamespaceName}.{record.ClassName}, {record.AssemblyName}).");
        var contract = BuildPayloadContract(schema);
        var json = JsonSerializer.Serialize(ToJsonCompatible(record.Data));
        var issues = new List<AssetEditValidationIssue>();
        if (!StructuredContractValueCodec.TryParseAndValidate(json, contract, record.ClassName, file, null, issues, out var value) || value == null)
            throw new InvalidDataException(string.Join("; ", issues.Select(x => x.Message)));
        StructuredContractValueCodec.WriteBinary(output, contract, value, record.ClassName, alignmentBaseOffset);
    }

    private static object? ToJsonCompatible(object? value)
    {
        if (value is IDictionary dictionary)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in dictionary) result[Convert.ToString(entry.Key, System.Globalization.CultureInfo.InvariantCulture)!] = ToJsonCompatible(entry.Value);
            return result;
        }
        if (value is IEnumerable enumerable && value is not string)
        {
            var result = new List<object?>();
            foreach (var item in enumerable) result.Add(ToJsonCompatible(item));
            return result;
        }
        return value;
    }

    private static void WriteAlignedString(MemoryStream output, string text, bool bigEndian, long alignmentBaseOffset)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        WriteInt32(output, bytes.Length, bigEndian);
        output.Write(bytes);
        AlignStream4(output, alignmentBaseOffset);
    }

    private static void WriteInt32(MemoryStream output, int value, bool bigEndian)
    {
        Span<byte> buffer = stackalloc byte[4];
        if (bigEndian) System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(buffer, value);
        else System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        output.Write(buffer);
    }

    private static void WriteInt64(MemoryStream output, long value, bool bigEndian)
    {
        Span<byte> buffer = stackalloc byte[8];
        if (bigEndian) System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(buffer, value);
        else System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
        output.Write(buffer);
    }

    private static void AlignStream4(MemoryStream output, long alignmentBaseOffset)
    {
        while (((output.Position + alignmentBaseOffset) & 3) != 0) output.WriteByte(0);
    }

    private static bool IsBigEndian(SerializedFile file) => file.header.m_Version >= SerializedFileFormatVersion.Unknown_9
        ? file.header.m_Endianess != 0
        : file.reader?.Endian == EndianType.BigEndian;
}
