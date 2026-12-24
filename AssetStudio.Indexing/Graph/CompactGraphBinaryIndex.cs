#nullable enable

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AssetStudio.Indexing.Graph;

public sealed class CompactGraphSnapshot
{
    public CompactGraphSnapshot(
        CompactNodeIdTable nodeTable,
        CompactStringTable scopeTable,
        CompactStringTable labelTable,
        CompactStringTable externalTable,
        CompactDirectedGraph graph,
        uint flags = 0)
    {
        ArgumentNullException.ThrowIfNull(nodeTable);
        ArgumentNullException.ThrowIfNull(scopeTable);
        ArgumentNullException.ThrowIfNull(labelTable);
        ArgumentNullException.ThrowIfNull(externalTable);
        ArgumentNullException.ThrowIfNull(graph);

        if (nodeTable.Count != graph.NodeCount)
        {
            throw new ArgumentException("Node table count must match graph node count.");
        }

        NodeTable = nodeTable;
        ScopeTable = scopeTable;
        LabelTable = labelTable;
        ExternalTable = externalTable;
        Graph = graph;
        Flags = flags;
    }

    public CompactNodeIdTable NodeTable { get; }

    public CompactStringTable ScopeTable { get; }

    public CompactStringTable LabelTable { get; }

    public CompactStringTable ExternalTable { get; }

    public CompactDirectedGraph Graph { get; }

    public uint Flags { get; }
}

public static class CompactGraphBinaryIndex
{
    public const uint FormatVersion = 1;
    public const int SignatureByteLength = 32;
    public const int ChecksumByteLength = 32;
    public const int HeaderByteLength = 120;

    private const int ChecksumOffset = 88;

    private const uint HasPartitionsFlag = 1u << 0;
    private const uint ScopeIgnoreCaseFlag = 1u << 1;
    private const uint LabelIgnoreCaseFlag = 1u << 2;
    private const uint ExternalIgnoreCaseFlag = 1u << 3;
    private const uint ReservedFlagMask = HasPartitionsFlag | ScopeIgnoreCaseFlag | LabelIgnoreCaseFlag | ExternalIgnoreCaseFlag;

    private const int IoChunkBytes = 1 << 20;
    private const int EdgeRecordByteSize = 24;

    private static ReadOnlySpan<byte> Magic => "ASCG"u8;

    public static void WriteAtomic(
        string path,
        ReadOnlySpan<byte> sourceSignature,
        CompactGraphSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        WriteAtomic(
            path,
            sourceSignature,
            snapshot.NodeTable,
            snapshot.ScopeTable,
            snapshot.LabelTable,
            snapshot.ExternalTable,
            snapshot.Graph,
            snapshot.Flags);
    }

    public static void WriteAtomic(
        string path,
        ReadOnlySpan<byte> sourceSignature,
        CompactNodeIdTable nodeTable,
        CompactStringTable scopeTable,
        CompactStringTable labelTable,
        CompactStringTable externalTable,
        CompactDirectedGraph graph,
        uint flags = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(nodeTable);
        ArgumentNullException.ThrowIfNull(scopeTable);
        ArgumentNullException.ThrowIfNull(labelTable);
        ArgumentNullException.ThrowIfNull(externalTable);
        ArgumentNullException.ThrowIfNull(graph);

        if (sourceSignature.Length != SignatureByteLength)
        {
            throw new ArgumentException($"Source signature must be exactly {SignatureByteLength} bytes.", nameof(sourceSignature));
        }

        if (nodeTable.Count != graph.NodeCount)
        {
            throw new ArgumentException("Node table count must match graph node count.");
        }

        if ((flags & ReservedFlagMask) != 0)
        {
            throw new ArgumentException("Caller flags must not use reserved header flag bits 0..3.", nameof(flags));
        }

        if (Unsafe.SizeOf<CompactEdgeRecord>() != EdgeRecordByteSize)
        {
            throw new InvalidOperationException("Unexpected CompactEdgeRecord layout size.");
        }

        uint headerFlags = flags;
        if (graph.HasPartitions)
        {
            headerFlags |= HasPartitionsFlag;
        }

        if (ReferenceEquals(scopeTable.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            headerFlags |= ScopeIgnoreCaseFlag;
        }

        if (ReferenceEquals(labelTable.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            headerFlags |= LabelIgnoreCaseFlag;
        }

        if (ReferenceEquals(externalTable.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            headerFlags |= ExternalIgnoreCaseFlag;
        }

        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = Path.Combine(
            directory ?? ".",
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        byte[] headerBuffer = new byte[HeaderByteLength];
        byte[] scratch = ArrayPool<byte>.Shared.Rent(IoChunkBytes);
        using IncrementalHash payloadHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        bool moved = false;
        try
        {
            using (FileStream stream = new(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                FileOptions.SequentialScan))
            {
                stream.Write(headerBuffer);
                long payloadLength = 0;

                payloadLength += WriteStringTable(stream, payloadHash, scopeTable, scratch);
                payloadLength += WriteStringTable(stream, payloadHash, labelTable, scratch);
                payloadLength += WriteStringTable(stream, payloadHash, externalTable, scratch);

                payloadLength += WriteInt32Span(stream, payloadHash, nodeTable.RawScopeIds, scratch);
                payloadLength += WriteInt64Span(stream, payloadHash, nodeTable.RawPathIds, scratch);

                payloadLength += WriteEdges(stream, payloadHash, graph.RawEdges, scratch);
                payloadLength += WriteInt32Span(stream, payloadHash, graph.RawForwardOffsets, scratch);
                payloadLength += WriteInt32Span(stream, payloadHash, graph.RawForwardEdgeIds, scratch);
                payloadLength += WriteInt32Span(stream, payloadHash, graph.RawReverseOffsets, scratch);
                payloadLength += WriteInt32Span(stream, payloadHash, graph.RawReverseEdgeIds, scratch);
                payloadLength += WriteInt32Span(stream, payloadHash, graph.RawAmbigOffsets, scratch);
                payloadLength += WriteInt32Span(stream, payloadHash, graph.RawAmbigNodes, scratch);
                payloadLength += WriteInt32Span(stream, payloadHash, graph.RawAmbigReverseOffsets, scratch);
                payloadLength += WriteInt32Span(stream, payloadHash, graph.RawAmbigReverseEdgeIds, scratch);

                if (graph.RawPartitionIds is not null)
                {
                    payloadLength += WriteInt32Span(stream, payloadHash, graph.RawPartitionIds, scratch);
                }

                WriteHeaderPrefix(
                    headerBuffer,
                    headerFlags,
                    sourceSignature,
                    graph.NodeCount,
                    graph.EdgeCount,
                    graph.AmbiguousGroupCount,
                    graph.AmbiguousNodeCount,
                    scopeTable.Count,
                    labelTable.Count,
                    externalTable.Count,
                    graph.RawReverseEdgeIds.Length,
                    graph.RawAmbigReverseEdgeIds.Length,
                    payloadLength);

                payloadHash.AppendData(headerBuffer.AsSpan(0, ChecksumOffset));
                payloadHash.GetHashAndReset(headerBuffer.AsSpan(ChecksumOffset, ChecksumByteLength));

                stream.Position = 0;
                stream.Write(headerBuffer);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            moved = true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch, clearArray: false);
            if (!moved)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                }
            }
        }
    }

    public static bool TryRead(
        string path,
        ReadOnlySpan<byte> expectedSignature,
        [NotNullWhen(true)] out CompactGraphSnapshot? snapshot,
        StringComparer? scopeComparer = null,
        StringComparer? labelComparer = null,
        StringComparer? externalComparer = null)
    {
        if (expectedSignature.Length != SignatureByteLength)
        {
            throw new ArgumentException($"Expected signature must be exactly {SignatureByteLength} bytes.", nameof(expectedSignature));
        }

        snapshot = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        if (Unsafe.SizeOf<CompactEdgeRecord>() != EdgeRecordByteSize)
        {
            return false;
        }

        byte[] scratch = ArrayPool<byte>.Shared.Rent(IoChunkBytes);
        using IncrementalHash payloadHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        try
        {
            using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 65536,
                FileOptions.SequentialScan);

            long fileLength = stream.Length;
            if (fileLength < HeaderByteLength)
            {
                return false;
            }

            Span<byte> header = stackalloc byte[HeaderByteLength];
            if (!TryReadExact(stream, header))
            {
                return false;
            }

            if (!header.Slice(0, 4).SequenceEqual(Magic))
            {
                return false;
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
            if (version != FormatVersion)
            {
                return false;
            }

            uint headerFlags = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(8, 4));
            if (!CryptographicOperations.FixedTimeEquals(header.Slice(12, SignatureByteLength), expectedSignature))
            {
                return false;
            }

            int nodeCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(44, 4));
            int edgeCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(48, 4));
            int ambigGroupCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(52, 4));
            int ambigNodeCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(56, 4));
            int scopeCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(60, 4));
            int labelCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(64, 4));
            int externalCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(68, 4));
            int reverseEdgeCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(72, 4));
            int ambigReverseEdgeCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(76, 4));
            long payloadLength = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(80, 8));
            ReadOnlySpan<byte> expectedChecksum = header.Slice(88, ChecksumByteLength);

            if (nodeCount < 0 ||
                edgeCount < 0 ||
                ambigGroupCount < 0 ||
                ambigNodeCount < 0 ||
                scopeCount < 0 ||
                labelCount < 0 ||
                externalCount < 0 ||
                reverseEdgeCount < 0 ||
                ambigReverseEdgeCount < 0 ||
                payloadLength < 0 ||
                reverseEdgeCount > edgeCount ||
                (ambigGroupCount == 0 && ambigNodeCount > 0) ||
                (ambigNodeCount == 0 && ambigReverseEdgeCount > 0) ||
                nodeCount == int.MaxValue ||
                ambigGroupCount == int.MaxValue)
            {
                return false;
            }

            if (payloadLength != fileLength - HeaderByteLength)
            {
                return false;
            }

            bool hasPartitions = (headerFlags & HasPartitionsFlag) != 0;
            int ambigOffsetCount = ambigGroupCount == 0 ? 0 : ambigGroupCount + 1;
            int ambigReverseOffsetCount = ambigNodeCount == 0 ? 0 : nodeCount + 1;

            if (!TryComputeMinimumPayloadBytes(
                nodeCount,
                edgeCount,
                ambigOffsetCount,
                ambigNodeCount,
                ambigReverseOffsetCount,
                reverseEdgeCount,
                ambigReverseEdgeCount,
                scopeCount,
                labelCount,
                externalCount,
                hasPartitions,
                out long minimumPayloadBytes) ||
                minimumPayloadBytes > payloadLength)
            {
                return false;
            }

            long remainingBytes = payloadLength;

            StringComparer effectiveScopeComparer = scopeComparer ??
                ((headerFlags & ScopeIgnoreCaseFlag) != 0 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            StringComparer effectiveLabelComparer = labelComparer ??
                ((headerFlags & LabelIgnoreCaseFlag) != 0 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            StringComparer effectiveExternalComparer = externalComparer ??
                ((headerFlags & ExternalIgnoreCaseFlag) != 0 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            if (!TryReadStringTable(stream, payloadHash, scopeCount, effectiveScopeComparer, ref remainingBytes, ref scratch, out CompactStringTable? scopeTable) ||
                !TryReadStringTable(stream, payloadHash, labelCount, effectiveLabelComparer, ref remainingBytes, ref scratch, out CompactStringTable? labelTable) ||
                !TryReadStringTable(stream, payloadHash, externalCount, effectiveExternalComparer, ref remainingBytes, ref scratch, out CompactStringTable? externalTable))
            {
                return false;
            }

            int[] scopeIds = nodeCount == 0 ? Array.Empty<int>() : new int[nodeCount];
            long[] pathIds = nodeCount == 0 ? Array.Empty<long>() : new long[nodeCount];
            CompactEdgeRecord[] edges = edgeCount == 0 ? Array.Empty<CompactEdgeRecord>() : new CompactEdgeRecord[edgeCount];
            int[] forwardOffsets = new int[nodeCount + 1];
            int[] forwardEdgeIds = edgeCount == 0 ? Array.Empty<int>() : new int[edgeCount];
            int[] reverseOffsets = new int[nodeCount + 1];
            int[] reverseEdgeIds = reverseEdgeCount == 0 ? Array.Empty<int>() : new int[reverseEdgeCount];
            int[] ambigOffsets = ambigOffsetCount == 0 ? Array.Empty<int>() : new int[ambigOffsetCount];
            int[] ambigNodes = ambigNodeCount == 0 ? Array.Empty<int>() : new int[ambigNodeCount];
            int[] ambigReverseOffsets = ambigReverseOffsetCount == 0 ? Array.Empty<int>() : new int[ambigReverseOffsetCount];
            int[] ambigReverseEdgeIds = ambigReverseEdgeCount == 0 ? Array.Empty<int>() : new int[ambigReverseEdgeCount];
            int[]? partitionIds = hasPartitions ? (edgeCount == 0 ? Array.Empty<int>() : new int[edgeCount]) : null;

            if (!TryReadInt32Array(stream, payloadHash, scopeIds, ref remainingBytes, scratch) ||
                !TryReadInt64Array(stream, payloadHash, pathIds, ref remainingBytes, scratch) ||
                !TryReadEdges(stream, payloadHash, edges, ref remainingBytes, scratch) ||
                !TryReadInt32Array(stream, payloadHash, forwardOffsets, ref remainingBytes, scratch) ||
                !TryReadInt32Array(stream, payloadHash, forwardEdgeIds, ref remainingBytes, scratch) ||
                !TryReadInt32Array(stream, payloadHash, reverseOffsets, ref remainingBytes, scratch) ||
                !TryReadInt32Array(stream, payloadHash, reverseEdgeIds, ref remainingBytes, scratch) ||
                !TryReadInt32Array(stream, payloadHash, ambigOffsets, ref remainingBytes, scratch) ||
                !TryReadInt32Array(stream, payloadHash, ambigNodes, ref remainingBytes, scratch) ||
                !TryReadInt32Array(stream, payloadHash, ambigReverseOffsets, ref remainingBytes, scratch) ||
                !TryReadInt32Array(stream, payloadHash, ambigReverseEdgeIds, ref remainingBytes, scratch) ||
                (partitionIds is not null && !TryReadInt32Array(stream, payloadHash, partitionIds, ref remainingBytes, scratch)))
            {
                return false;
            }

            if (remainingBytes != 0)
            {
                return false;
            }

            payloadHash.AppendData(header.Slice(0, ChecksumOffset));
            Span<byte> actualChecksum = stackalloc byte[ChecksumByteLength];
            payloadHash.GetHashAndReset(actualChecksum);
            if (!CryptographicOperations.FixedTimeEquals(actualChecksum, expectedChecksum))
            {
                return false;
            }

            if (!ValidateGraphStructure(
                nodeCount,
                edges,
                forwardOffsets,
                forwardEdgeIds,
                reverseOffsets,
                reverseEdgeIds,
                ambigGroupCount,
                ambigOffsets,
                ambigNodes,
                ambigReverseOffsets,
                ambigReverseEdgeIds))
            {
                return false;
            }

            CompactNodeIdTable nodeTable = CompactNodeIdTable.FromOwnedArrays(scopeIds, pathIds);
            CompactDirectedGraph graph = CompactDirectedGraph.CreateFromValidatedArrays(
                nodeCount,
                edges,
                forwardOffsets,
                forwardEdgeIds,
                reverseOffsets,
                reverseEdgeIds,
                ambigOffsets,
                ambigNodes,
                ambigReverseOffsets,
                ambigReverseEdgeIds,
                partitionIds);

            snapshot = new CompactGraphSnapshot(
                nodeTable,
                scopeTable,
                labelTable,
                externalTable,
                graph,
                headerFlags & ~ReservedFlagMask);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            snapshot = null;
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch, clearArray: false);
        }
    }

    private static void WriteHeaderPrefix(
        Span<byte> header,
        uint headerFlags,
        ReadOnlySpan<byte> sourceSignature,
        int nodeCount,
        int edgeCount,
        int ambigGroupCount,
        int ambigNodeCount,
        int scopeCount,
        int labelCount,
        int externalCount,
        int reverseEdgeCount,
        int ambigReverseEdgeCount,
        long payloadLength)
    {
        Magic.CopyTo(header.Slice(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), FormatVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8, 4), headerFlags);
        sourceSignature.CopyTo(header.Slice(12, SignatureByteLength));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(44, 4), nodeCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(48, 4), edgeCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(52, 4), ambigGroupCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(56, 4), ambigNodeCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(60, 4), scopeCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(64, 4), labelCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(68, 4), externalCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(72, 4), reverseEdgeCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(76, 4), ambigReverseEdgeCount);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(80, 8), payloadLength);
    }

    private static long WriteStringTable(
        Stream stream,
        IncrementalHash hash,
        CompactStringTable table,
        byte[] scratch)
    {
        long written = 0;
        Span<byte> lengthPrefix = stackalloc byte[4];
        int count = table.Count;
        for (int i = 0; i < count; i++)
        {
            string value = table.GetString(i);
            int byteCount = Encoding.UTF8.GetByteCount(value);
            BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, byteCount);
            WriteChunk(stream, hash, lengthPrefix);
            written += 4;

            if (byteCount == 0)
            {
                continue;
            }

            if (byteCount <= scratch.Length)
            {
                int encoded = Encoding.UTF8.GetBytes(value.AsSpan(), scratch);
                WriteChunk(stream, hash, scratch.AsSpan(0, encoded));
                written += encoded;
            }
            else
            {
                byte[] large = ArrayPool<byte>.Shared.Rent(byteCount);
                try
                {
                    int encoded = Encoding.UTF8.GetBytes(value.AsSpan(), large);
                    WriteChunk(stream, hash, large.AsSpan(0, encoded));
                    written += encoded;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(large, clearArray: false);
                }
            }
        }

        return written;
    }

    private static long WriteInt32Span(
        Stream stream,
        IncrementalHash hash,
        ReadOnlySpan<int> values,
        byte[] scratch)
    {
        if (values.IsEmpty)
        {
            return 0;
        }

        int maxPerChunk = (BitConverter.IsLittleEndian ? IoChunkBytes : scratch.Length) / sizeof(int);
        int offset = 0;
        while (offset < values.Length)
        {
            int count = Math.Min(maxPerChunk, values.Length - offset);
            ReadOnlySpan<int> slice = values.Slice(offset, count);
            if (BitConverter.IsLittleEndian)
            {
                WriteChunk(stream, hash, MemoryMarshal.AsBytes(slice));
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(scratch.AsSpan(i * sizeof(int), sizeof(int)), slice[i]);
                }

                WriteChunk(stream, hash, scratch.AsSpan(0, count * sizeof(int)));
            }

            offset += count;
        }

        return (long)values.Length * sizeof(int);
    }

    private static long WriteInt64Span(
        Stream stream,
        IncrementalHash hash,
        ReadOnlySpan<long> values,
        byte[] scratch)
    {
        if (values.IsEmpty)
        {
            return 0;
        }

        int maxPerChunk = (BitConverter.IsLittleEndian ? IoChunkBytes : scratch.Length) / sizeof(long);
        int offset = 0;
        while (offset < values.Length)
        {
            int count = Math.Min(maxPerChunk, values.Length - offset);
            ReadOnlySpan<long> slice = values.Slice(offset, count);
            if (BitConverter.IsLittleEndian)
            {
                WriteChunk(stream, hash, MemoryMarshal.AsBytes(slice));
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    BinaryPrimitives.WriteInt64LittleEndian(scratch.AsSpan(i * sizeof(long), sizeof(long)), slice[i]);
                }

                WriteChunk(stream, hash, scratch.AsSpan(0, count * sizeof(long)));
            }

            offset += count;
        }

        return (long)values.Length * sizeof(long);
    }

    private static long WriteEdges(
        Stream stream,
        IncrementalHash hash,
        CompactEdgeRecord[] edges,
        byte[] scratch)
    {
        if (edges.Length == 0)
        {
            return 0;
        }

        int maxPerChunk = (BitConverter.IsLittleEndian ? IoChunkBytes : scratch.Length) / EdgeRecordByteSize;
        int offset = 0;
        while (offset < edges.Length)
        {
            int count = Math.Min(maxPerChunk, edges.Length - offset);
            ReadOnlySpan<CompactEdgeRecord> slice = edges.AsSpan(offset, count);
            if (BitConverter.IsLittleEndian)
            {
                WriteChunk(stream, hash, MemoryMarshal.AsBytes(slice));
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    Span<byte> dest = scratch.AsSpan(i * EdgeRecordByteSize, EdgeRecordByteSize);
                    ref readonly CompactEdgeRecord edge = ref slice[i];
                    BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(0, 4), edge.SourceNode);
                    BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(4, 4), edge.TargetNode);
                    BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(8, 4), edge.LabelId);
                    BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(12, 4), edge.LabelSlotIndex);
                    BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(16, 4), edge.AuxIndex);
                    dest[20] = edge.PackedKindAndStatus;
                    dest[21] = edge.Flags;
                    BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(22, 2), edge.ConfidenceBasisPoints);
                }

                WriteChunk(stream, hash, scratch.AsSpan(0, count * EdgeRecordByteSize));
            }

            offset += count;
        }

        return (long)edges.Length * EdgeRecordByteSize;
    }

    private static void WriteChunk(Stream stream, IncrementalHash hash, ReadOnlySpan<byte> data)
    {
        hash.AppendData(data);
        stream.Write(data);
    }

    private static bool TryComputeMinimumPayloadBytes(
        int nodeCount,
        int edgeCount,
        int ambigOffsetCount,
        int ambigNodeCount,
        int ambigReverseOffsetCount,
        int reverseEdgeCount,
        int ambigReverseEdgeCount,
        int scopeCount,
        int labelCount,
        int externalCount,
        bool hasPartitions,
        out long totalBytes)
    {
        totalBytes = 0;
        try
        {
            checked
            {
                long bytes = 0;
                bytes += ((long)scopeCount + labelCount + externalCount) * sizeof(int);
                bytes += (long)nodeCount * sizeof(int);
                bytes += (long)nodeCount * sizeof(long);
                bytes += (long)edgeCount * EdgeRecordByteSize;
                bytes += (long)(nodeCount + 1) * sizeof(int);
                bytes += (long)edgeCount * sizeof(int);
                bytes += (long)(nodeCount + 1) * sizeof(int);
                bytes += (long)reverseEdgeCount * sizeof(int);
                bytes += (long)ambigOffsetCount * sizeof(int);
                bytes += (long)ambigNodeCount * sizeof(int);
                bytes += (long)ambigReverseOffsetCount * sizeof(int);
                bytes += (long)ambigReverseEdgeCount * sizeof(int);
                if (hasPartitions)
                {
                    bytes += (long)edgeCount * sizeof(int);
                }

                totalBytes = bytes;
                return true;
            }
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool TryReadStringTable(
        Stream stream,
        IncrementalHash hash,
        int count,
        StringComparer comparer,
        ref long remainingBytes,
        ref byte[] scratch,
        [NotNullWhen(true)] out CompactStringTable? table)
    {
        table = null;
        string[] values = count == 0 ? Array.Empty<string>() : new string[count];
        Span<byte> lengthPrefix = stackalloc byte[4];

        for (int i = 0; i < count; i++)
        {
            if (remainingBytes < 4 || !TryReadExact(stream, lengthPrefix))
            {
                return false;
            }

            hash.AppendData(lengthPrefix);
            remainingBytes -= 4;

            int byteLength = BinaryPrimitives.ReadInt32LittleEndian(lengthPrefix);
            if (byteLength < 0 || byteLength > remainingBytes)
            {
                return false;
            }

            if (byteLength == 0)
            {
                values[i] = string.Empty;
                continue;
            }

            if (byteLength > scratch.Length)
            {
                byte[] grown = ArrayPool<byte>.Shared.Rent(byteLength);
                ArrayPool<byte>.Shared.Return(scratch, clearArray: false);
                scratch = grown;
            }

            Span<byte> dest = scratch.AsSpan(0, byteLength);
            if (!TryReadExact(stream, dest))
            {
                return false;
            }

            hash.AppendData(dest);
            remainingBytes -= byteLength;
            values[i] = Encoding.UTF8.GetString(dest);
        }

        table = CompactStringTable.FromArray(values, comparer);
        return true;
    }

    private static bool TryReadInt32Array(
        Stream stream,
        IncrementalHash hash,
        int[] destination,
        ref long remainingBytes,
        byte[] scratch)
    {
        if (destination.Length == 0)
        {
            return true;
        }

        long byteLength = (long)destination.Length * sizeof(int);
        if (byteLength > remainingBytes)
        {
            return false;
        }

        int maxPerChunk = (BitConverter.IsLittleEndian ? IoChunkBytes : scratch.Length) / sizeof(int);
        int offset = 0;
        while (offset < destination.Length)
        {
            int count = Math.Min(maxPerChunk, destination.Length - offset);
            if (BitConverter.IsLittleEndian)
            {
                Span<byte> chunk = MemoryMarshal.AsBytes(destination.AsSpan(offset, count));
                if (!TryReadExact(stream, chunk))
                {
                    return false;
                }

                hash.AppendData(chunk);
                remainingBytes -= chunk.Length;
            }
            else
            {
                Span<byte> chunk = scratch.AsSpan(0, count * sizeof(int));
                if (!TryReadExact(stream, chunk))
                {
                    return false;
                }

                hash.AppendData(chunk);
                remainingBytes -= chunk.Length;
                for (int i = 0; i < count; i++)
                {
                    destination[offset + i] = BinaryPrimitives.ReadInt32LittleEndian(chunk.Slice(i * sizeof(int), sizeof(int)));
                }
            }

            offset += count;
        }

        return true;
    }

    private static bool TryReadInt64Array(
        Stream stream,
        IncrementalHash hash,
        long[] destination,
        ref long remainingBytes,
        byte[] scratch)
    {
        if (destination.Length == 0)
        {
            return true;
        }

        long byteLength = (long)destination.Length * sizeof(long);
        if (byteLength > remainingBytes)
        {
            return false;
        }

        int maxPerChunk = (BitConverter.IsLittleEndian ? IoChunkBytes : scratch.Length) / sizeof(long);
        int offset = 0;
        while (offset < destination.Length)
        {
            int count = Math.Min(maxPerChunk, destination.Length - offset);
            if (BitConverter.IsLittleEndian)
            {
                Span<byte> chunk = MemoryMarshal.AsBytes(destination.AsSpan(offset, count));
                if (!TryReadExact(stream, chunk))
                {
                    return false;
                }

                hash.AppendData(chunk);
                remainingBytes -= chunk.Length;
            }
            else
            {
                Span<byte> chunk = scratch.AsSpan(0, count * sizeof(long));
                if (!TryReadExact(stream, chunk))
                {
                    return false;
                }

                hash.AppendData(chunk);
                remainingBytes -= chunk.Length;
                for (int i = 0; i < count; i++)
                {
                    destination[offset + i] = BinaryPrimitives.ReadInt64LittleEndian(chunk.Slice(i * sizeof(long), sizeof(long)));
                }
            }

            offset += count;
        }

        return true;
    }

    private static bool TryReadEdges(
        Stream stream,
        IncrementalHash hash,
        CompactEdgeRecord[] destination,
        ref long remainingBytes,
        byte[] scratch)
    {
        if (destination.Length == 0)
        {
            return true;
        }

        long byteLength = (long)destination.Length * EdgeRecordByteSize;
        if (byteLength > remainingBytes)
        {
            return false;
        }

        int maxPerChunk = (BitConverter.IsLittleEndian ? IoChunkBytes : scratch.Length) / EdgeRecordByteSize;
        int offset = 0;
        while (offset < destination.Length)
        {
            int count = Math.Min(maxPerChunk, destination.Length - offset);
            if (BitConverter.IsLittleEndian)
            {
                Span<byte> chunk = MemoryMarshal.AsBytes(destination.AsSpan(offset, count));
                if (!TryReadExact(stream, chunk))
                {
                    return false;
                }

                hash.AppendData(chunk);
                remainingBytes -= chunk.Length;
            }
            else
            {
                Span<byte> chunk = scratch.AsSpan(0, count * EdgeRecordByteSize);
                if (!TryReadExact(stream, chunk))
                {
                    return false;
                }

                hash.AppendData(chunk);
                remainingBytes -= chunk.Length;
                for (int i = 0; i < count; i++)
                {
                    ReadOnlySpan<byte> src = chunk.Slice(i * EdgeRecordByteSize, EdgeRecordByteSize);
                    destination[offset + i] = new CompactEdgeRecord(
                        BinaryPrimitives.ReadInt32LittleEndian(src.Slice(0, 4)),
                        BinaryPrimitives.ReadInt32LittleEndian(src.Slice(4, 4)),
                        BinaryPrimitives.ReadInt32LittleEndian(src.Slice(8, 4)),
                        BinaryPrimitives.ReadInt32LittleEndian(src.Slice(12, 4)),
                        BinaryPrimitives.ReadInt32LittleEndian(src.Slice(16, 4)),
                        src[20],
                        src[21],
                        BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(22, 2)));
                }
            }

            offset += count;
        }

        return true;
    }

    private static bool TryReadExact(Stream stream, Span<byte> destination)
    {
        int offset = 0;
        while (offset < destination.Length)
        {
            int read = stream.Read(destination.Slice(offset));
            if (read <= 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    private static bool ValidateGraphStructure(
        int nodeCount,
        CompactEdgeRecord[] edges,
        int[] forwardOffsets,
        int[] forwardEdgeIds,
        int[] reverseOffsets,
        int[] reverseEdgeIds,
        int ambigGroupCount,
        int[] ambigOffsets,
        int[] ambigNodes,
        int[] ambigReverseOffsets,
        int[] ambigReverseEdgeIds)
    {
        int edgeCount = edges.Length;

        if (!ValidateOffsets(forwardOffsets, nodeCount + 1, edgeCount) ||
            !ValidateOffsets(reverseOffsets, nodeCount + 1, reverseEdgeIds.Length))
        {
            return false;
        }

        if (ambigGroupCount > 0 && !ValidateOffsets(ambigOffsets, ambigGroupCount + 1, ambigNodes.Length))
        {
            return false;
        }

        if (ambigNodes.Length > 0 && !ValidateOffsets(ambigReverseOffsets, nodeCount + 1, ambigReverseEdgeIds.Length))
        {
            return false;
        }

        for (int group = 0; group < ambigGroupCount; group++)
        {
            int start = ambigOffsets[group];
            int end = ambigOffsets[group + 1];
            int previous = -1;
            for (int i = start; i < end; i++)
            {
                int candidate = ambigNodes[i];
                if ((uint)candidate >= (uint)nodeCount || candidate <= previous)
                {
                    return false;
                }

                previous = candidate;
            }
        }

        int expectedReverseCount = 0;
        int expectedAmbigReverseCount = 0;
        for (int edgeId = 0; edgeId < edgeCount; edgeId++)
        {
            ref readonly CompactEdgeRecord edge = ref edges[edgeId];
            if ((uint)edge.SourceNode >= (uint)nodeCount ||
                edge.TargetNode < -1 ||
                edge.TargetNode >= nodeCount ||
                (byte)edge.EvidenceKind > (byte)CompactEvidenceKind.ContainerBinding ||
                (byte)edge.ResolutionStatus > (byte)CompactResolutionStatus.Circular ||
                (edge.Flags & ~(byte)CompactEdgeRecord.DefinedFlagsMask) != 0 ||
                (edge.HasAuxData && edge.HasAmbiguousCandidates) ||
                edge.ConfidenceBasisPoints > CompactEdgeRecord.DefaultConfidenceBasisPoints)
            {
                return false;
            }

            if (edge.TargetNode >= 0)
            {
                expectedReverseCount++;
            }

            if (edge.HasAmbiguousCandidates)
            {
                if ((uint)edge.AuxIndex >= (uint)ambigGroupCount)
                {
                    return false;
                }

                expectedAmbigReverseCount += ambigOffsets[edge.AuxIndex + 1] - ambigOffsets[edge.AuxIndex];
            }
        }

        if (expectedReverseCount != reverseEdgeIds.Length || expectedAmbigReverseCount != ambigReverseEdgeIds.Length)
        {
            return false;
        }

        PooledBitSet seenForwardEdges = new(edgeCount);
        PooledBitSet seenReverseEdges = new(edgeCount);
        try
        {
            for (int node = 0; node < nodeCount; node++)
            {
                int fStart = forwardOffsets[node];
                int fEnd = forwardOffsets[node + 1];
                for (int i = fStart; i < fEnd; i++)
                {
                    int edgeId = forwardEdgeIds[i];
                    if ((uint)edgeId >= (uint)edgeCount ||
                        edges[edgeId].SourceNode != node ||
                        !seenForwardEdges.TryAdd(edgeId))
                    {
                        return false;
                    }
                }

                int rStart = reverseOffsets[node];
                int rEnd = reverseOffsets[node + 1];
                for (int i = rStart; i < rEnd; i++)
                {
                    int edgeId = reverseEdgeIds[i];
                    if ((uint)edgeId >= (uint)edgeCount ||
                        edges[edgeId].TargetNode != node ||
                        !seenReverseEdges.TryAdd(edgeId))
                    {
                        return false;
                    }
                }

                if (ambigReverseOffsets.Length > 0)
                {
                    int aStart = ambigReverseOffsets[node];
                    int aEnd = ambigReverseOffsets[node + 1];
                    int previousEdgeId = -1;
                    for (int i = aStart; i < aEnd; i++)
                    {
                        int edgeId = ambigReverseEdgeIds[i];
                        if ((uint)edgeId >= (uint)edgeCount ||
                            edgeId <= previousEdgeId ||
                            !edges[edgeId].HasAmbiguousCandidates)
                        {
                            return false;
                        }

                        previousEdgeId = edgeId;
                        int group = edges[edgeId].AuxIndex;
                        ReadOnlySpan<int> groupNodes = ambigNodes.AsSpan(
                            ambigOffsets[group],
                            ambigOffsets[group + 1] - ambigOffsets[group]);
                        if (groupNodes.BinarySearch(node) < 0)
                        {
                            return false;
                        }
                    }
                }
            }
        }
        finally
        {
            seenForwardEdges.Dispose();
            seenReverseEdges.Dispose();
        }

        return true;
    }

    private static bool ValidateOffsets(int[] offsets, int expectedLength, int expectedEnd)
    {
        if (offsets.Length != expectedLength || expectedLength == 0 || offsets[0] != 0)
        {
            return false;
        }

        int previous = 0;
        for (int i = 1; i < expectedLength; i++)
        {
            int current = offsets[i];
            if (current < previous || current > expectedEnd)
            {
                return false;
            }

            previous = current;
        }

        return previous == expectedEnd;
    }
}
