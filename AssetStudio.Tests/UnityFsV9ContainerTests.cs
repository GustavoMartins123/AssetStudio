using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using AssetStudio.Editing;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests;

public sealed class UnityFsV9ContainerTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("as-v9-container-");
    private const ArchiveFlags Flags = ArchiveFlags.BlocksAndDirectoryInfoCombined
        | ArchiveFlags.BlockInfoNeedPaddingAtStart | ArchiveFlags.OldWebPluginCompatibility;

    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData("6000.7")]
    [InlineData("7000.0.0a22")]
    public void RealBundle_UnchangedResourceRetainsBlockBoundariesAndDirectory(string version)
    {
        string source = UnityFixtureCorpus.File($"{version}/fixture/StandaloneWindows64/lz4/fixture");
        string output = Path.Combine(_root.FullName, "copy.bundle");
        using var sourceReader = new FileReader(source);
        using var original = new BundleFile(sourceReader, UnityFsBundleRepacker.SizeLimit);
        var resource = Assert.Single(original.DirectoryNodes, n => n.path.EndsWith(".resource", StringComparison.Ordinal));
        var mutation = UnityFsStreamEntryMutation.FromStreamFactory(resource.path, resource.size,
            () => new SubStream(original.BlocksStream!, resource.offset, resource.size));

        var result = UnityFsBundleRepacker.RepackBundleStreaming(source, output, [mutation], UnityFsCompressionMode.Lz4HC);
        using var copyReader = new FileReader(output);
        using var copy = new BundleFile(copyReader, UnityFsBundleRepacker.SizeLimit);
        Assert.Equal(9u, copy.m_Header.version);
        Assert.Equal(original.m_Header.unityRevision, copy.m_Header.unityRevision);
        Assert.Equal(original.m_Header.flags, copy.m_Header.flags);
        Assert.Equal(original.StorageBlocks.Count, result.StorageBlockCount);
        Assert.Equal(original.StorageBlocks.Select(b => (b.uncompressedSize, b.flags)),
            copy.StorageBlocks.Select(b => (b.uncompressedSize, b.flags)));
        Assert.Equal(original.DirectoryNodes.Select(n => (n.path, n.flags, n.offset, n.size)),
            copy.DirectoryNodes.Select(n => (n.path, n.flags, n.offset, n.size)));
        Assert.True(UnityFsBundleRepacker.GetBundlePayload(original).SequenceEqual(UnityFsBundleRepacker.GetBundlePayload(copy)));
        long end = 0;
        foreach (var block in copy.StorageBlocks)
        {
            Assert.Equal(end, block.compressedOffset);
            end = Align16(end + block.compressedSize);
        }
        Assert.Equal(Align16(copy.EditLayout!.HeaderBytes.LongLength + copy.m_Header.compressedBlocksInfoSize) + end,
            copy.m_Header.size);
    }

    [Theory]
    [InlineData(false, UnityFsCompressionMode.None)]
    [InlineData(false, UnityFsCompressionMode.Lz4)]
    [InlineData(false, UnityFsCompressionMode.Lz4HC)]
    [InlineData(true, UnityFsCompressionMode.None)]
    [InlineData(true, UnityFsCompressionMode.Lz4)]
    [InlineData(true, UnityFsCompressionMode.Lz4HC)]
    public void SyntheticBundle_RewritesExplicitOffsetsAndPreservesFlagsHashAndOpaqueBytes(
        bool atEnd, UnityFsCompressionMode compression)
    {
        string source = Path.Combine(_root.FullName, "source.bundle");
        string output = Path.Combine(_root.FullName, "output.bundle");
        byte[] original = SyntheticBundle(atEnd);
        File.WriteAllBytes(source, original);
        byte[] replacement = Enumerable.Repeat((byte)0xE1, 29).ToArray();
        var result = UnityFsBundleRepacker.RepackBundleStreaming(source, output,
            [UnityFsStreamEntryMutation.FromBytes("data", replacement)], compression);
        Assert.Equal(original, File.ReadAllBytes(source));

        byte[] raw = File.ReadAllBytes(output);
        Assert.Equal(result.FileCrc32, UnityFsBundleRepacker.ComputeCrc32(raw));
        using var reader = new EndianBinaryReader(new MemoryStream(raw));
        Assert.Equal("UnityFS", reader.ReadStringToNull());
        Assert.Equal(9u, reader.ReadUInt32());
        Assert.Equal("5.x.x", reader.ReadStringToNull());
        Assert.Equal("7000.0.0a22", reader.ReadStringToNull());
        Assert.Equal(raw.LongLength, reader.ReadInt64());
        int storedSize = reader.ReadInt32();
        int tableSize = reader.ReadInt32();
        Assert.Equal((uint)(Flags | (atEnd ? ArchiveFlags.BlocksInfoAtTheEnd : 0) | (ArchiveFlags)compression),
            reader.ReadUInt32());
        Assert.Equal(0xA7, reader.ReadByte());
        int headerEnd = (int)Align16(reader.Position);
        int tableOffset = atEnd ? raw.Length - storedSize : headerEnd;
        int dataStart = (int)Align16(headerEnd + (atEnd ? 0 : storedSize));
        int dataEnd = atEnd ? tableOffset : raw.Length;
        Assert.Equal(0, dataEnd % 16);
        var table = Decode(raw.AsSpan(tableOffset, storedSize), tableSize, compression);
        using var metadata = new EndianBinaryReader(new MemoryStream(table));
        byte[] digest = metadata.ReadBytes(16);
        Assert.Equal(2, metadata.ReadInt32());
        using var payload = new MemoryStream();
        long previous = dataStart;
        for (int i = 0; i < 2; i++)
        {
            int decoded = metadata.ReadInt32();
            int encoded = metadata.ReadInt32();
            Assert.Equal((ushort)((i == 0 ? (int)StorageBlockFlags.Streamed : 0) | (int)compression), metadata.ReadUInt16());
            long offset = metadata.ReadInt64();
            Assert.Equal(0L, offset % 16);
            long absolute = dataStart + offset;
            Assert.InRange(absolute, previous, dataEnd - encoded);
            payload.Write(Decode(raw.AsSpan((int)absolute, encoded), decoded, compression));
            previous = absolute + encoded;
        }

        Assert.Equal(2, metadata.ReadInt32());
        Assert.Equal(32L, metadata.ReadInt64());
        Assert.Equal(9L, metadata.ReadInt64());
        Assert.Equal(0x80u, metadata.ReadUInt32());
        Assert.Equal("data.resS", metadata.ReadStringToNull());
        Assert.Equal(0L, metadata.ReadInt64());
        Assert.Equal(29L, metadata.ReadInt64());
        Assert.Equal(0u, metadata.ReadUInt32());
        Assert.Equal("data", metadata.ReadStringToNull());
        Assert.Equal("opaque-directory"u8.ToArray(), metadata.ReadBytes((int)(table.Length - metadata.Position)));
        Assert.True(raw.AsSpan(dataStart, dataEnd - dataStart).IndexOf("opaque-gap"u8) >= 0);
        Assert.True(raw.AsSpan(dataStart, dataEnd - dataStart).IndexOf("end"u8) >= 0);
        byte[] expected = [.. replacement, 0xAB, 0xBC, 0xCD, .. "untouched"u8];
        Assert.Equal(expected, payload.ToArray());
        Assert.Equal(MD5.HashData(expected), digest);
    }

    [Theory]
    [InlineData(4L)]
    [InlineData(0x1_0000_0020L)]
    public void SyntheticBundle_RejectsOverlappingOrOutOfRangeBlocksBeforeMutation(long offset)
    {
        string source = Path.Combine(_root.FullName, "source.bundle");
        string output = Path.Combine(_root.FullName, "output.bundle");
        byte[] bytes = SyntheticBundle(atEnd: false);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(64 + 20 + 10), offset);
        File.WriteAllBytes(source, bytes);
        Assert.Throws<InvalidDataException>(() => UnityFsBundleRepacker.RepackBundleStreaming(
            source, output, _ => throw new InvalidOperationException("Mutation ran before layout validation.")));
        Assert.False(File.Exists(output));
        Assert.Equal(bytes, File.ReadAllBytes(source));
    }

    [Fact]
    public void SyntheticBundle_CancellationDuringSecondChunkKeepsOriginalAndDeletesStagingFiles()
    {
        string path = Path.Combine(_root.FullName, "source.bundle");
        byte[] original = SyntheticBundle(atEnd: true);
        File.WriteAllBytes(path, original);
        using var stop = new CancellationTokenSource();
        var mutation = UnityFsStreamEntryMutation.FromStreamFactory("data", 16384, () => new CancelOnSecondRead(stop));
        Assert.Throws<OperationCanceledException>(() => UnityFsBundleRepacker.RepackBundleStreaming(
            path, path, [mutation], UnityFsCompressionMode.Lz4, chunkSize: 4096, overwriteOutput: true, cancellationToken: stop.Token));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Single(_root.GetFiles());
    }

    [Fact]
    public void RemoveUnusedResource_FinalEntry_DoesNotCopyOrphanTrailingPadding()
    {
        string source = Path.Combine(_root.FullName, "final-ress-source.bundle");
        string output = Path.Combine(_root.FullName, "final-ress-output.bundle");

        // Build payload: [data (13 bytes), 3 zero align bytes, unused.resS (9 bytes), 7 trailing padding bytes]
        byte[] data = "example-bytes"u8.ToArray();
        byte[] unusedResS = "untouched"u8.ToArray();
        byte[] payload = new byte[32];
        data.CopyTo(payload, 0);
        unusedResS.CopyTo(payload, 16);
        payload.AsSpan(25, 7).Fill(0xEE);

        byte[] bundleBytes = BuildCustomV9Bundle(
            blocks: [(payload, 0L, StorageBlockFlags.Streamed)],
            nodes: [("data", 0L, data.Length, 0u), ("unused.resS", 16L, unusedResS.Length, 0u)],
            storageBlob: payload,
            atEnd: false);
        File.WriteAllBytes(source, bundleBytes);

        var result = UnityFsBundleRepacker.RepackBundleStreaming(
            source,
            output,
            [UnityFsStreamEntryMutation.RemoveUnusedResource("unused.resS")],
            UnityFsCompressionMode.None);

        Assert.Equal(data.Length, result.UncompressedPayloadSize);
        using var checkFs = File.OpenRead(output);
        using var checkReader = FileReader.OpenPlain(output, checkFs);
        using var checkBundle = UnityFsBundleRepacker.OpenStreamingBundle(checkReader, checkFs.Length);
        var remainingNode = Assert.Single(checkBundle.DirectoryNodes);
        Assert.Equal("data", remainingNode.path);
        Assert.Equal(0L, remainingNode.offset);
        Assert.Equal(data.Length, remainingNode.size);
        Assert.Equal(data.Length, checkBundle.BlocksStream!.Length);
        Assert.Equal(data, UnityFsBundleRepacker.GetBundlePayload(checkBundle).ToArray());
    }

    [Fact]
    public void OutOfOrderBlocks_PreBlockAndInterBlockOpaqueGaps_PreservePhysicalOrder()
    {
        string source = Path.Combine(_root.FullName, "out-of-order-gaps.bundle");
        string output = Path.Combine(_root.FullName, "out-of-order-gaps-out.bundle");

        byte[] logical0Data = "logical-zero-blk"u8.ToArray();
        byte[] logical1Res = "logical1!"u8.ToArray();
        byte[] preGap = "PRE-OPAQUE-GAP!!"u8.ToArray();
        byte[] midGap = "MID-OPAQUE-GAP!!"u8.ToArray();
        byte[] endGap = "END-OPAQUE-GAP!!"u8.ToArray();

        // Physical layout: [0..16)=preGap, [16..25)=logical1Res, [32..48)=midGap, [48..64)=logical0Data, [64..80)=endGap
        byte[] storage = new byte[80];
        preGap.CopyTo(storage, 0);
        logical1Res.CopyTo(storage, 16);
        midGap.CopyTo(storage, 32);
        logical0Data.CopyTo(storage, 48);
        endGap.CopyTo(storage, 64);

        byte[] bundleBytes = BuildCustomV9Bundle(
            blocks:
            [
                (logical0Data, 48L, StorageBlockFlags.Streamed),
                (logical1Res, 16L, 0)
            ],
            nodes:
            [
                ("data", 0L, logical0Data.Length, 0u),
                ("data.resS", logical0Data.Length, logical1Res.Length, 0u)
            ],
            storageBlob: storage,
            atEnd: false);
        File.WriteAllBytes(source, bundleBytes);

        byte[] replacement = "replaced-logical-zero-payload"u8.ToArray();
        _ = UnityFsBundleRepacker.RepackBundleStreaming(
            source,
            output,
            [UnityFsStreamEntryMutation.FromBytes("data", replacement)],
            UnityFsCompressionMode.Lz4);

        byte[] raw = File.ReadAllBytes(output);
        int preIdx = raw.AsSpan().IndexOf(preGap);
        int midIdx = raw.AsSpan().IndexOf(midGap);
        int endIdx = raw.AsSpan().IndexOf(endGap);
        Assert.True(preIdx >= 0, "Pre-block opaque gap missing from repacked bundle.");
        Assert.True(midIdx >= 0, "Inter-block opaque gap missing from repacked bundle.");
        Assert.True(endIdx >= 0, "Trailing opaque gap missing from repacked bundle.");
        Assert.True(preIdx < midIdx && midIdx < endIdx,
            $"Physical gap order was not preserved: pre={preIdx}, mid={midIdx}, end={endIdx}.");
    }

    private static byte[] BuildCustomV9Bundle(
        (byte[] Data, long CompressedOffset, StorageBlockFlags Flags)[] blocks,
        (string Path, long Offset, long Size, uint Flags)[] nodes,
        byte[] storageBlob,
        bool atEnd)
    {
        using var table = new MemoryStream();
        void Int32(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            table.Write(bytes);
        }
        void Int64(long value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            table.Write(bytes);
        }

        table.Write(new byte[16]);
        Int32(blocks.Length);
        Span<byte> flagBytes = stackalloc byte[2];
        foreach (var (data, offset, flags) in blocks)
        {
            Int32(data.Length);
            Int32(data.Length);
            BinaryPrimitives.WriteUInt16BigEndian(flagBytes, (ushort)flags);
            table.Write(flagBytes);
            Int64(offset);
        }

        Int32(nodes.Length);
        foreach (var (path, offset, size, flags) in nodes)
        {
            Int64(offset);
            Int64(size);
            Int32(unchecked((int)flags));
            table.Write(System.Text.Encoding.UTF8.GetBytes(path));
            table.WriteByte(0);
        }

        byte[] tableBytes = table.ToArray();
        int tableSize = tableBytes.Length;
        int dataStart = atEnd ? 64 : (int)Align16(64 + tableSize);
        int tableStart = atEnd ? dataStart + storageBlob.Length : 64;
        byte[] raw = new byte[dataStart + storageBlob.Length + (atEnd ? tableSize : 0)];
        ReadOnlySpan<byte> prefix = "UnityFS\0\0\0\0\t5.x.x\07000.0.0a22\0"u8;
        prefix.CopyTo(raw);
        var fields = raw.AsSpan(prefix.Length);
        BinaryPrimitives.WriteInt64BigEndian(fields, raw.Length);
        BinaryPrimitives.WriteInt32BigEndian(fields[8..], tableSize);
        BinaryPrimitives.WriteInt32BigEndian(fields[12..], tableSize);
        BinaryPrimitives.WriteUInt32BigEndian(fields[16..], (uint)(Flags | (atEnd ? ArchiveFlags.BlocksInfoAtTheEnd : 0)));
        tableBytes.CopyTo(raw, tableStart);
        storageBlob.CopyTo(raw, dataStart);
        return raw;
    }

    private static byte[] Decode(ReadOnlySpan<byte> encoded, int length, UnityFsCompressionMode mode)
    {
        if (mode == UnityFsCompressionMode.None)
        {
            Assert.Equal(length, encoded.Length);
            return encoded.ToArray();
        }
        var bytes = new byte[length];
        Assert.Equal(length, LZ4Codec.Decode(encoded, bytes));
        return bytes;
    }

    private static long Align16(long size) => (size + 15) & ~15L;

    private static byte[] SyntheticBundle(bool atEnd)
    {
        // The resource is physically first, logically second and listed first in the directory.
        byte[] data = [.. "example-bytes"u8, 0xAB, 0xBC, 0xCD];
        byte[] resource = "untouched"u8.ToArray();
        byte[] storage = new byte[64];
        resource.CopyTo(storage, 0);
        "opaque-gap"u8.CopyTo(storage.AsSpan(9));
        data.CopyTo(storage, 32);
        "end"u8.CopyTo(storage.AsSpan(48));

        using var table = new MemoryStream();
        void Int32(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            table.Write(bytes);
        }
        void Int64(long value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            table.Write(bytes);
        }

        table.Write(MD5.HashData([.. data, .. resource]));
        Int32(2);
        Int32(data.Length);
        Int32(data.Length);
        table.Write([0, (byte)StorageBlockFlags.Streamed]);
        Int64(32);
        Int32(resource.Length);
        Int32(resource.Length);
        table.Write([0, 0]);
        Int64(0);
        Int32(2);
        Int64(data.Length);
        Int64(resource.Length);
        Int32(0x80);
        table.Write("data.resS\0"u8);
        Int64(0);
        Int64(13);
        Int32(0);
        table.Write("data\0opaque-directory"u8);

        int tableSize = (int)table.Length;
        int dataStart = atEnd ? 64 : (int)Align16(64 + tableSize);
        int tableStart = atEnd ? dataStart + storage.Length : 64;
        byte[] raw = new byte[dataStart + storage.Length + (atEnd ? tableSize : 0)];
        ReadOnlySpan<byte> prefix = "UnityFS\0\0\0\0\t5.x.x\07000.0.0a22\0"u8;
        prefix.CopyTo(raw);
        var fields = raw.AsSpan(prefix.Length);
        BinaryPrimitives.WriteInt64BigEndian(fields, raw.Length);
        BinaryPrimitives.WriteInt32BigEndian(fields[8..], tableSize);
        BinaryPrimitives.WriteInt32BigEndian(fields[12..], tableSize);
        BinaryPrimitives.WriteUInt32BigEndian(fields[16..], (uint)(Flags | (atEnd ? ArchiveFlags.BlocksInfoAtTheEnd : 0)));
        fields[20] = 0xA7;
        table.ToArray().CopyTo(raw, tableStart);
        storage.CopyTo(raw, dataStart);
        return raw;
    }

    private sealed class CancelOnSecondRead(CancellationTokenSource stop) : MemoryStream(new byte[16384])
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position != 0)
                stop.Cancel();
            return base.Read(buffer, offset, count);
        }
    }
}
