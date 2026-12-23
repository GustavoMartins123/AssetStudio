#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AssetStudio.Editing;

/// <summary>
/// Reads and writes historical Unity <see cref="TypeTree"/> structures across recursive legacy formats
/// (formats 2, 3, 5..9, 11) and flat blob formats (formats 10, 12..22), in both little-endian and big-endian,
/// preserving <see cref="CommonString"/> bit-31 references and local string buffer bytes verbatim when valid.
/// </summary>
public static class TypeTreeSerializer
{
    public const int MaxTypeTreeDepth = 64;
    private const uint CommonStringBit = 0x80000000u;
    private const uint CommonStringOffsetMask = 0x7FFFFFFFu;

    private static readonly FrozenDictionary<string, uint> CommonStringOffsets = BuildCommonStringReverseMap();

    public static bool UsesRecursiveFormat(SerializedFileFormatVersion format) => format is
        SerializedFileFormatVersion.Unknown_2
        or SerializedFileFormatVersion.Unknown_3
        or SerializedFileFormatVersion.Unknown_5
        or SerializedFileFormatVersion.Unknown_6
        or SerializedFileFormatVersion.Unknown_7
        or SerializedFileFormatVersion.Unknown_8
        or SerializedFileFormatVersion.Unknown_9
        or SerializedFileFormatVersion.HasScriptTypeIndex;

    public static bool UsesBlobFormat(SerializedFileFormatVersion format) => format is
        SerializedFileFormatVersion.Unknown_10
        or (>= SerializedFileFormatVersion.Unknown_12 and <= SerializedFileFormatVersion.LargeFilesSupport);

    public static TypeTree ReadTypeTree(EndianBinaryReader reader, SerializedFileFormatVersion format)
    {
        ArgumentNullException.ThrowIfNull(reader);

        if (UsesRecursiveFormat(format))
        {
            var tree = new TypeTree { m_Nodes = [] };
            ReadRecursiveNode(reader, tree, format, level: 0);
            return tree;
        }

        if (UsesBlobFormat(format))
        {
            return ReadBlobTree(reader, format);
        }

        throw new NotSupportedException(
            $"TypeTreeSerializer does not support format {(uint)format} ({format}); expected recursive formats (2, 3, 5..9, 11) or blob formats (10, 12..22).");
    }

    public static void WriteTypeTree(Stream output, TypeTree tree, SerializedFileFormatVersion format, bool bigEndian)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(tree);

        if (UsesRecursiveFormat(format))
        {
            WriteRecursiveTree(output, tree, format, bigEndian);
            return;
        }

        if (UsesBlobFormat(format))
        {
            WriteBlobTree(output, tree, format, bigEndian);
            return;
        }

        throw new NotSupportedException(
            $"TypeTreeSerializer does not support format {(uint)format} ({format}); expected recursive formats (2, 3, 5..9, 11) or blob formats (10, 12..22).");
    }

    public static byte[] SerializeToBytes(TypeTree tree, SerializedFileFormatVersion format, bool bigEndian)
    {
        using var ms = new MemoryStream();
        WriteTypeTree(ms, tree, format, bigEndian);
        return ms.ToArray();
    }

    public static bool VerifyRoundTrip(
        TypeTree original,
        SerializedFileFormatVersion format,
        bool bigEndian,
        out string? failureReason)
    {
        ArgumentNullException.ThrowIfNull(original);

        try
        {
            byte[] firstBytes = SerializeToBytes(original, format, bigEndian);
            TypeTree reparsed;
            using (var ms = new MemoryStream(firstBytes, writable: false))
            using (var reader = new EndianBinaryReader(ms, bigEndian ? EndianType.BigEndian : EndianType.LittleEndian))
            {
                reparsed = ReadTypeTree(reader, format);
                if (reader.Position != firstBytes.Length)
                {
                    failureReason = $"ReadTypeTree consumed {reader.Position} of {firstBytes.Length} serialized bytes.";
                    return false;
                }
            }

            if (reparsed.m_Nodes.Count != original.m_Nodes.Count)
            {
                failureReason = $"Node count mismatch after roundtrip: expected {original.m_Nodes.Count}, got {reparsed.m_Nodes.Count}.";
                return false;
            }

            bool hasIndexAndMetaFlag = format != SerializedFileFormatVersion.Unknown_3;
            bool hasRefTypeHash = format >= SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags;

            for (int i = 0; i < original.m_Nodes.Count; i++)
            {
                var a = original.m_Nodes[i];
                var b = reparsed.m_Nodes[i];
                if (a.m_Level != b.m_Level
                    || !string.Equals(a.m_Type, b.m_Type, StringComparison.Ordinal)
                    || !string.Equals(a.m_Name, b.m_Name, StringComparison.Ordinal)
                    || a.m_ByteSize != b.m_ByteSize
                    || a.m_TypeFlags != b.m_TypeFlags
                    || a.m_Version != b.m_Version
                    || (hasIndexAndMetaFlag && (a.m_Index != b.m_Index || a.m_MetaFlag != b.m_MetaFlag))
                    || (hasRefTypeHash && a.m_RefTypeHash != b.m_RefTypeHash))
                {
                    failureReason = $"Node {i} ('{a.m_Type} {a.m_Name}') differed after roundtrip.";
                    return false;
                }
            }

            byte[] secondBytes = SerializeToBytes(reparsed, format, bigEndian);
            if (!firstBytes.AsSpan().SequenceEqual(secondBytes))
            {
                failureReason = "Second serialization pass did not match first serialization byte-for-byte.";
                return false;
            }

            failureReason = null;
            return true;
        }
        catch (Exception ex)
        {
            failureReason = ex.Message;
            return false;
        }
    }

    private static void ReadRecursiveNode(
        EndianBinaryReader reader,
        TypeTree tree,
        SerializedFileFormatVersion format,
        int level)
    {
        if (level > MaxTypeTreeDepth)
        {
            throw new InvalidDataException($"TypeTree recursion depth exceeded limit ({MaxTypeTreeDepth}).");
        }

        var node = new TypeTreeNode
        {
            m_Level = level,
            m_Type = reader.ReadStringToNull(),
            m_Name = reader.ReadStringToNull(),
            m_ByteSize = reader.ReadInt32()
        };

        if (format == SerializedFileFormatVersion.Unknown_2)
        {
            _ = reader.ReadInt32();
        }

        if (format != SerializedFileFormatVersion.Unknown_3)
        {
            node.m_Index = reader.ReadInt32();
        }

        node.m_TypeFlags = reader.ReadInt32();
        node.m_Version = reader.ReadInt32();

        if (format != SerializedFileFormatVersion.Unknown_3)
        {
            node.m_MetaFlag = reader.ReadInt32();
        }

        tree.m_Nodes.Add(node);

        int childrenCount = reader.ReadInt32();
        if (childrenCount < 0)
        {
            throw new InvalidDataException($"Invalid negative TypeTree child count {childrenCount}.");
        }
        if (reader.BaseStream.CanSeek)
        {
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            if ((long)childrenCount * 18L > remaining)
            {
                throw new InvalidDataException($"Invalid TypeTree child count {childrenCount}: only {remaining} bytes remain.");
            }
        }

        for (int i = 0; i < childrenCount; i++)
        {
            ReadRecursiveNode(reader, tree, format, level + 1);
        }
    }

    private static void WriteRecursiveTree(
        Stream output,
        TypeTree tree,
        SerializedFileFormatVersion format,
        bool bigEndian)
    {
        var nodes = tree.m_Nodes;
        if (nodes == null || nodes.Count == 0)
        {
            throw new InvalidDataException($"Recursive legacy TypeTree format {(uint)format} requires at least one root node.");
        }

        int count = nodes.Count;
        int[] childCounts;
        if (TypeTreeCanonicalPool.TryGetCanonicalMetadata(nodes, out var canonicalMeta)
            && canonicalMeta.ReadPlan.NodeCount == count)
        {
            var writePlan = canonicalMeta.GetOrAddWritePlan(
                new TypeTreeWritePlanKey(format, bigEndian),
                key => new TypeTreeWritePlan(
                    key.FormatVersion,
                    key.BigEndian,
                    encodedBlobBytes: null,
                    recursiveChildCounts: ComputeAndValidateChildCounts(nodes)));
            childCounts = writePlan.RecursiveChildCounts ?? ComputeAndValidateChildCounts(nodes);
        }
        else
        {
            childCounts = ComputeAndValidateChildCounts(nodes);
        }

        for (int i = 0; i < count; i++)
        {
            var node = nodes[i] ?? throw new InvalidDataException($"TypeTree node at index {i} is null.");
            EndianWriteHelper.WriteNullTerminatedUtf8(output, node.m_Type ?? string.Empty);
            EndianWriteHelper.WriteNullTerminatedUtf8(output, node.m_Name ?? string.Empty);
            EndianWriteHelper.WriteInt32(output, node.m_ByteSize, bigEndian);

            if (format == SerializedFileFormatVersion.Unknown_2)
            {
                EndianWriteHelper.WriteInt32(output, 0, bigEndian);
            }

            if (format != SerializedFileFormatVersion.Unknown_3)
            {
                EndianWriteHelper.WriteInt32(output, node.m_Index, bigEndian);
            }

            EndianWriteHelper.WriteInt32(output, node.m_TypeFlags, bigEndian);
            EndianWriteHelper.WriteInt32(output, node.m_Version, bigEndian);

            if (format != SerializedFileFormatVersion.Unknown_3)
            {
                EndianWriteHelper.WriteInt32(output, node.m_MetaFlag, bigEndian);
            }

            EndianWriteHelper.WriteInt32(output, childCounts[i], bigEndian);
        }
    }

    private static int[] ComputeAndValidateChildCounts(List<TypeTreeNode> nodes)
    {
        int count = nodes.Count;
        var childCounts = new int[count];
        Span<int> ancestorStack = stackalloc int[MaxTypeTreeDepth + 2];
        int stackTop = 0;

        for (int i = 0; i < count; i++)
        {
            var node = nodes[i] ?? throw new InvalidDataException($"TypeTree node at index {i} is null.");
            int level = node.m_Level;

            if (i == 0)
            {
                if (level != 0)
                {
                    throw new InvalidDataException($"TypeTree root node must have level 0 (got {level}).");
                }
            }
            else
            {
                int prevLevel = nodes[i - 1].m_Level;
                if (level <= 0 || level > prevLevel + 1 || level > MaxTypeTreeDepth)
                {
                    throw new InvalidDataException(
                        $"Invalid TypeTree node level {level} at index {i} (previous level {prevLevel}, max {MaxTypeTreeDepth}).");
                }
            }

            while (stackTop > 0 && nodes[ancestorStack[stackTop - 1]].m_Level >= level)
            {
                stackTop--;
            }

            if (stackTop > 0)
            {
                childCounts[ancestorStack[stackTop - 1]]++;
            }

            ancestorStack[stackTop++] = i;
        }

        return childCounts;
    }

    private static TypeTree ReadBlobTree(EndianBinaryReader reader, SerializedFileFormatVersion format)
    {
        bool hasRefTypeHash = format >= SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags;
        int nodeSize = hasRefTypeHash ? 32 : 24;
        bool bigEndian = reader.Endian == EndianType.BigEndian;

        int numberOfNodes = reader.ReadInt32();
        int stringBufferSize = reader.ReadInt32();
        if (numberOfNodes < 0 || stringBufferSize < 0)
        {
            throw new InvalidDataException($"Invalid TypeTree blob header (nodes={numberOfNodes}, stringBufferSize={stringBufferSize}).");
        }

        long nodesBytesLong = (long)numberOfNodes * nodeSize;
        long totalBytesLong = nodesBytesLong + stringBufferSize;
        if (totalBytesLong > Array.MaxLength)
        {
            throw new InvalidDataException($"TypeTree blob size ({totalBytesLong} bytes) exceeds maximum supported length.");
        }

        if (reader.BaseStream.CanSeek)
        {
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            if (totalBytesLong > remaining)
            {
                throw new InvalidDataException(
                    $"Invalid TypeTree blob: {numberOfNodes} nodes and {stringBufferSize} string bytes exceed remaining {remaining} bytes.");
            }
        }

        var tree = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>(numberOfNodes),
            m_StringBuffer = Array.Empty<byte>()
        };

        if (totalBytesLong == 0)
        {
            return tree;
        }

        int totalBytes = (int)totalBytesLong;
        int nodesBytes = (int)nodesBytesLong;
        byte[] rented = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            var blobSpan = rented.AsSpan(0, totalBytes);
            reader.ReadExactly(blobSpan);

            var nodesSpan = blobSpan.Slice(0, nodesBytes);
            var stringSpan = blobSpan.Slice(nodesBytes, stringBufferSize);
            byte[] retainedStrings = stringBufferSize > 0 ? stringSpan.ToArray() : Array.Empty<byte>();
            tree.m_StringBuffer = retainedStrings;

            for (int i = 0; i < numberOfNodes; i++)
            {
                var rec = nodesSpan.Slice(i * nodeSize, nodeSize);
                ushort version = bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(0, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(0, 2));
                byte level = rec[2];
                byte typeFlags = rec[3];
                uint typeStrOffset = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(4, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(4, 4));
                uint nameStrOffset = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(8, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(8, 4));
                int byteSize = bigEndian ? BinaryPrimitives.ReadInt32BigEndian(rec.Slice(12, 4)) : BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(12, 4));
                int index = bigEndian ? BinaryPrimitives.ReadInt32BigEndian(rec.Slice(16, 4)) : BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(16, 4));
                int metaFlag = bigEndian ? BinaryPrimitives.ReadInt32BigEndian(rec.Slice(20, 4)) : BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(20, 4));
                ulong refTypeHash = hasRefTypeHash
                    ? (bigEndian ? BinaryPrimitives.ReadUInt64BigEndian(rec.Slice(24, 8)) : BinaryPrimitives.ReadUInt64LittleEndian(rec.Slice(24, 8)))
                    : 0UL;

                if (!TryResolveStringOffset(stringSpan, typeStrOffset, out string typeName))
                {
                    throw new InvalidDataException($"Invalid TypeTree type string offset 0x{typeStrOffset:X8} (string buffer size {stringBufferSize}).");
                }
                if (!TryResolveStringOffset(stringSpan, nameStrOffset, out string fieldName))
                {
                    throw new InvalidDataException($"Invalid TypeTree name string offset 0x{nameStrOffset:X8} (string buffer size {stringBufferSize}).");
                }

                tree.m_Nodes.Add(new TypeTreeNode
                {
                    m_Version = version,
                    m_Level = level,
                    m_TypeFlags = typeFlags,
                    m_TypeStrOffset = typeStrOffset,
                    m_NameStrOffset = nameStrOffset,
                    m_ByteSize = byteSize,
                    m_Index = index,
                    m_MetaFlag = metaFlag,
                    m_RefTypeHash = refTypeHash,
                    m_Type = typeName,
                    m_Name = fieldName
                });
            }

            return tree;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void WriteBlobTree(
        Stream output,
        TypeTree tree,
        SerializedFileFormatVersion format,
        bool bigEndian)
    {
        var nodes = tree.m_Nodes ?? throw new InvalidDataException("TypeTree.m_Nodes cannot be null.");
        bool hasRefTypeHash = format >= SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags;
        int nodeCount = nodes.Count;

        byte[] existingStringBuffer = tree.m_StringBuffer ?? Array.Empty<byte>();
        if (existingStringBuffer.Length == 0
            && TypeTreeCanonicalPool.TryGetCanonicalMetadata(nodes, out var canonicalMeta)
            && canonicalMeta.ReadPlan.NodeCount == nodeCount)
        {
            var writePlan = canonicalMeta.GetOrAddWritePlan(
                new TypeTreeWritePlanKey(format, bigEndian),
                key =>
                {
                    byte[] encoded = EncodeBlobTreeBytes(nodes, key.FormatVersion, key.BigEndian, Array.Empty<byte>());
                    return new TypeTreeWritePlan(
                        key.FormatVersion,
                        key.BigEndian,
                        encodedBlobBytes: encoded,
                        recursiveChildCounts: null);
                });

            if (writePlan.EncodedBlobBytes is { Length: > 0 } cachedBytes)
            {
                output.Write(cachedBytes, 0, cachedBytes.Length);
                return;
            }
        }

        WriteBlobTreeDirect(output, nodes, existingStringBuffer, hasRefTypeHash, bigEndian);
    }

    private static byte[] EncodeBlobTreeBytes(
        List<TypeTreeNode> nodes,
        SerializedFileFormatVersion format,
        bool bigEndian,
        byte[] existingStringBuffer)
    {
        bool hasRefTypeHash = format >= SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags;
        int nodeSize = hasRefTypeHash ? 32 : 24;
        int initialCapacity = 8 + nodes.Count * nodeSize + Math.Max(64, existingStringBuffer.Length);
        using var ms = new MemoryStream(initialCapacity);
        WriteBlobTreeDirect(ms, nodes, existingStringBuffer, hasRefTypeHash, bigEndian);
        return ms.ToArray();
    }

    private static void WriteBlobTreeDirect(
        Stream output,
        List<TypeTreeNode> nodes,
        byte[] existingStringBuffer,
        bool hasRefTypeHash,
        bool bigEndian)
    {
        int nodeCount = nodes.Count;
        bool preserveVerbatim = CanPreserveVerbatimStringBuffer(nodes, existingStringBuffer);

        uint[]? rebuiltTypeOffsets = null;
        uint[]? rebuiltNameOffsets = null;
        byte[] stringBufferToWrite;

        if (preserveVerbatim)
        {
            stringBufferToWrite = existingStringBuffer;
        }
        else
        {
            rebuiltTypeOffsets = new uint[nodeCount];
            rebuiltNameOffsets = new uint[nodeCount];
            stringBufferToWrite = BuildStringBuffer(nodes, rebuiltTypeOffsets, rebuiltNameOffsets);
        }

        EndianWriteHelper.WriteInt32(output, nodeCount, bigEndian);
        EndianWriteHelper.WriteInt32(output, stringBufferToWrite.Length, bigEndian);

        int nodeSize = hasRefTypeHash ? 32 : 24;
        Span<byte> rec = stackalloc byte[32];

        for (int i = 0; i < nodeCount; i++)
        {
            var node = nodes[i] ?? throw new InvalidDataException($"TypeTree node at index {i} is null.");
            ushort version = checked((ushort)node.m_Version);
            byte level = checked((byte)node.m_Level);
            byte typeFlags = checked((byte)node.m_TypeFlags);
            uint typeStrOffset = preserveVerbatim ? node.m_TypeStrOffset : rebuiltTypeOffsets![i];
            uint nameStrOffset = preserveVerbatim ? node.m_NameStrOffset : rebuiltNameOffsets![i];

            EndianWriteHelper.WriteUInt16(rec.Slice(0, 2), version, bigEndian);
            rec[2] = level;
            rec[3] = typeFlags;
            EndianWriteHelper.WriteUInt32(rec.Slice(4, 4), typeStrOffset, bigEndian);
            EndianWriteHelper.WriteUInt32(rec.Slice(8, 4), nameStrOffset, bigEndian);
            EndianWriteHelper.WriteInt32(rec.Slice(12, 4), node.m_ByteSize, bigEndian);
            EndianWriteHelper.WriteInt32(rec.Slice(16, 4), node.m_Index, bigEndian);
            EndianWriteHelper.WriteInt32(rec.Slice(20, 4), node.m_MetaFlag, bigEndian);
            if (hasRefTypeHash)
            {
                EndianWriteHelper.WriteUInt64(rec.Slice(24, 8), node.m_RefTypeHash, bigEndian);
            }

            output.Write(rec.Slice(0, nodeSize));
        }

        if (stringBufferToWrite.Length > 0)
        {
            output.Write(stringBufferToWrite, 0, stringBufferToWrite.Length);
        }
    }

    private static bool CanPreserveVerbatimStringBuffer(List<TypeTreeNode> nodes, ReadOnlySpan<byte> stringBuffer)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node == null)
            {
                return false;
            }

            if (!TryResolveStringOffset(stringBuffer, node.m_TypeStrOffset, out string resolvedType)
                || !string.Equals(resolvedType, node.m_Type ?? string.Empty, StringComparison.Ordinal))
            {
                return false;
            }

            if (!TryResolveStringOffset(stringBuffer, node.m_NameStrOffset, out string resolvedName)
                || !string.Equals(resolvedName, node.m_Name ?? string.Empty, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static byte[] BuildStringBuffer(
        List<TypeTreeNode> nodes,
        uint[] typeOffsets,
        uint[] nameOffsets)
    {
        var localOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        using var localBuffer = new MemoryStream();

        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i] ?? throw new InvalidDataException($"TypeTree node at index {i} is null.");
            typeOffsets[i] = ResolveOrInternString(node.m_Type ?? string.Empty, node.m_TypeStrOffset, localOffsets, localBuffer);
            nameOffsets[i] = ResolveOrInternString(node.m_Name ?? string.Empty, node.m_NameStrOffset, localOffsets, localBuffer);
        }

        return localBuffer.Length == 0 ? Array.Empty<byte>() : localBuffer.ToArray();
    }

    private static uint ResolveOrInternString(
        string value,
        uint existingOffset,
        Dictionary<string, uint> localOffsets,
        MemoryStream localBuffer)
    {
        if ((existingOffset & CommonStringBit) != 0)
        {
            uint commonIndex = existingOffset & CommonStringOffsetMask;
            if (CommonString.StringBuffer.TryGetValue(commonIndex, out string? existingCommon)
                && string.Equals(existingCommon, value, StringComparison.Ordinal))
            {
                return existingOffset;
            }
        }

        if (CommonStringOffsets.TryGetValue(value, out uint commonOffset))
        {
            return commonOffset;
        }

        if (localOffsets.TryGetValue(value, out uint existingLocal))
        {
            return existingLocal;
        }

        long pos = localBuffer.Position;
        if (pos > int.MaxValue)
        {
            throw new OverflowException($"TypeTree local string buffer exceeded 2 GiB limit at offset {pos}.");
        }

        uint newOffset = (uint)pos;
        EndianWriteHelper.WriteNullTerminatedUtf8(localBuffer, value);
        localOffsets.Add(value, newOffset);
        return newOffset;
    }

    private static bool TryResolveStringOffset(ReadOnlySpan<byte> stringBuffer, uint offsetValue, out string resolved)
    {
        if ((offsetValue & CommonStringBit) == 0)
        {
            if (offsetValue >= (uint)stringBuffer.Length)
            {
                resolved = string.Empty;
                return false;
            }

            var slice = stringBuffer.Slice((int)offsetValue);
            int nullIdx = slice.IndexOf((byte)0);
            var utf8 = nullIdx >= 0 ? slice.Slice(0, nullIdx) : slice;
            resolved = utf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(utf8);
            return true;
        }

        uint commonOffset = offsetValue & CommonStringOffsetMask;
        if (CommonString.StringBuffer.TryGetValue(commonOffset, out string? str))
        {
            resolved = str;
            return true;
        }

        resolved = commonOffset.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static FrozenDictionary<string, uint> BuildCommonStringReverseMap()
    {
        var reverse = new Dictionary<string, uint>(CommonString.StringBuffer.Count, StringComparer.Ordinal);
        foreach (var kv in CommonString.StringBuffer)
        {
            uint tagged = CommonStringBit | kv.Key;
            if (!reverse.TryGetValue(kv.Value, out uint existing) || tagged < existing)
            {
                reverse[kv.Value] = tagged;
            }
        }

        return reverse.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
