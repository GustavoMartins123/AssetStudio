#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO;
using System.Text;
using K4os.Compression.LZ4;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public sealed class UnityFsMetadataTests(ITestOutputHelper output)
{
    private const int MiB = 1024 * 1024;

    [Theory]
    [InlineData(CompressionType.None)]
    [InlineData(CompressionType.Lz4)]
    public void DirectoryOf129MiB_ReadsWithinDefaultBudgetWithoutTracker(CompressionType compression)
    {
        var sample = BuildBundle(129 * MiB, compression);
        using var file = new FileReader("large_directory.bundle", new MemoryStream(sample.Bytes, writable: false));
        using var bundle = new BundleFile(file, null, false, null, serializedFilesOnly: true, lazyBlockDecompression: false);

        Assert.Equal(sample.DecodedSize, (int)bundle.m_Header.uncompressedBlocksInfoSize);
        Assert.Equal(sample.NodeCount, bundle.DirectoryNodes.Count);
        Assert.EndsWith("00000000.resS", bundle.DirectoryNodes[0].path);
        Assert.Equal(sample.NodeCount - 1L, bundle.DirectoryNodes[^1].offset);
        Assert.EndsWith($"{sample.NodeCount - 1:X8}.resS", bundle.DirectoryNodes[^1].path);
        output.WriteLine($"{compression} directory: {sample.DecodedSize} decoded bytes, {bundle.m_Header.compressedBlocksInfoSize} encoded bytes, {bundle.DirectoryNodes.Count} nodes.");
    }

    [Fact]
    public void Lz4Directory_RejectsCostAndCollectionCountBeforeMaterializingEntries()
    {
        var sample = BuildBundle(MiB, CompressionType.Lz4);
        using var budget = new MemoryBudgetTracker(new MemoryBudgetPolicy
        {
            MaxDecompressionMemoryBytes = 2 * MiB,
            MaxMemoryConcurrentLeases = 1
        });
        using var budgetFile = new FileReader("directory_budget.bundle", new MemoryStream(sample.Bytes, writable: false));
        var error = Assert.Throws<InvalidDataException>(() =>
            new BundleFile(budgetFile, null, false, null, true, false, AssetReaderLimits.Default, budget));
        Assert.Contains("directory and blocks info", error.Message);
        Assert.Equal(0, budget.GetSnapshot().ActiveLeases);
        output.WriteLine(error.Message);

        using var countFile = new FileReader("directory_count.bundle", new MemoryStream(sample.Bytes, writable: false));
        var countError = Assert.Throws<InvalidDataException>(() =>
            new BundleFile(countFile, new AssetReaderLimits { MaxCollectionElements = sample.NodeCount - 1 }));
        Assert.Contains("directory node count", countError.Message);
    }

    [Theory]
    [InlineData(CompressionType.None)]
    [InlineData(CompressionType.Lz4)]
    public void SmallDirectory_ReadsWithOneMemoryLease(CompressionType compression)
    {
        var sample = BuildBundle(4096, compression);
        using var tracker = new MemoryBudgetTracker(new MemoryBudgetPolicy
        {
            MaxDecompressionMemoryBytes = 64 * 1024,
            MaxMemoryConcurrentLeases = 1
        });
        using var file = new FileReader("small_directory.bundle", new MemoryStream(sample.Bytes, writable: false));
        using var bundle = new BundleFile(file, null, false, null, true, false, AssetReaderLimits.Default, tracker);

        Assert.Equal(sample.NodeCount, bundle.DirectoryNodes.Count);
        var snapshot = tracker.GetSnapshot();
        long peakReserved = snapshot.CategoryUsage[MemoryBudgetCategory.Decompression].PeakReservedBytes;
        Assert.InRange(peakReserved, 1, 35 * 1024);
        Assert.Equal(0, snapshot.ActiveLeases);
        output.WriteLine($"{compression} directory: {sample.DecodedSize} decoded bytes, {sample.NodeCount} nodes, peak reservation {peakReserved} bytes.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PassphraseProbe_ValidatesStored17MiBDirectoryInBoundedReads(bool atEnd)
    {
        var sample = BuildBundle(17 * MiB, CompressionType.None, atEnd, serializedFirstNode: true);
        const int range = 128;
        byte[] key = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
        using var plain = new BoundedReadStream(sample.Bytes);
        using var encrypted = new CipherTransformStream(plain, StreamCipherAlgorithm.AesCtr, key,
            rangeLength: range, counterStart: 1, counterLittleEndian: true);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(UnityFsRangeProbe.ValidateRange(encrypted, sample.Header, key, range));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(plain.LargestRead, 1, 64 * 1024);
        Assert.InRange(allocated, 0, 4 * MiB);
        Assert.False(UnityFsRangeProbe.ValidateRange(encrypted, sample.Header, new byte[16], range));
        Assert.False(UnityFsRangeProbe.ValidateRange(encrypted, sample.Header, key, 0));

        var detected = UnityFsRangeProbe.Detect(encrypted, sample.Header, key);
        Assert.True(detected.Valid);
        Assert.False(detected.Whole);
        output.WriteLine($"Stored directory: {sample.DecodedSize} bytes, {sample.NodeCount} nodes, largest read {plain.LargestRead} bytes, validation allocated {allocated} bytes.");
    }

    [Fact]
    public void PassphraseProbe_ValidatesLz4DirectoryOver16MiBOnDisk()
    {
        var sample = BuildBundle(24 * MiB, CompressionType.Lz4, serializedFirstNode: true, diversePaths: true);
        int encodedSize = BinaryPrimitives.ReadInt32BigEndian(sample.Header.AsSpan(sample.Header.Length - 12));
        Assert.True(encodedSize > 16 * MiB);

        const int range = 128;
        byte[] key = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
        using var plain = new BoundedReadStream(sample.Bytes);
        using var encrypted = new CipherTransformStream(plain, StreamCipherAlgorithm.AesCtr, key,
            rangeLength: range, counterStart: 1, counterLittleEndian: true);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var detected = UnityFsRangeProbe.Detect(encrypted, sample.Header, key);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(detected.Valid);
        Assert.Equal(range, detected.FirstPassing);
        Assert.False(detected.Whole);
        Assert.False(UnityFsRangeProbe.ValidateRange(encrypted, sample.Header, new byte[16], range));
        Assert.InRange(plain.LargestRead, 1, 64 * 1024);
        Assert.InRange(allocated, 0, (long)encodedSize + sample.DecodedSize + 8 * MiB);
        output.WriteLine($"LZ4 probe directory: {encodedSize} encoded bytes, {sample.DecodedSize} decoded bytes, {sample.NodeCount} nodes, largest read {plain.LargestRead} bytes, detection allocated {allocated} bytes.");
    }

    private static (byte[] Bytes, byte[] Header, int NodeCount, int DecodedSize) BuildBundle(
        int targetSize, CompressionType compression, bool atEnd = false, bool serializedFirstNode = false, bool diversePaths = false)
    {
        ReadOnlySpan<byte> playerVersion = "5.x.x\0"u8;
        ReadOnlySpan<byte> engineVersion = "2021.3.16f1\0"u8;
        const int headerPrefixSize = 12;
        var header = new byte[headerPrefixSize + playerVersion.Length + engineVersion.Length + 20];
        "UnityFS\0"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), 6);
        playerVersion.CopyTo(header.AsSpan(headerPrefixSize));
        engineVersion.CopyTo(header.AsSpan(headerPrefixSize + playerVersion.Length));

        string pathPrefix = diversePaths ? "resources/" : "resources/" + new string('a', 80) + "/" + new string('b', 80) + "/texture-";
        byte[] prefix = Encoding.ASCII.GetBytes(pathPrefix);
        int variableLength = diversePaths ? 272 : 0;
        int entrySize = 20 + prefix.Length + variableLength + 8 + ".resS"u8.Length + 1;
        const int directoryStart = 34; // Hash, block count, one block and node count.
        int nodeCount = (targetSize - directoryStart) / entrySize + 1;
        byte[] serialized = serializedFirstNode ? SyntheticSerializedFile.BuildTextAssets([(1, "Probe", "test")], out _) : [0];
        int payloadLength = serialized.Length + nodeCount - 1;
        int tableLength = directoryStart + nodeCount * entrySize;
        int tableOffset = atEnd ? header.Length + payloadLength : header.Length;
        byte[]? storedBundle = compression == CompressionType.None ? new byte[header.Length + tableLength + payloadLength] : null;
        Span<byte> table = storedBundle == null ? new byte[tableLength] : storedBundle.AsSpan(tableOffset, tableLength);
        BinaryPrimitives.WriteInt32BigEndian(table[16..], 1);
        BinaryPrimitives.WriteInt32BigEndian(table[20..], payloadLength);
        BinaryPrimitives.WriteInt32BigEndian(table[24..], payloadLength);
        BinaryPrimitives.WriteInt32BigEndian(table[30..], nodeCount);
        Random? random = diversePaths ? new Random(12345) : null;
        ReadOnlySpan<byte> pathAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-"u8;
        for (int i = 0; i < nodeCount; i++)
        {
            Span<byte> entry = table.Slice(directoryStart + i * entrySize, entrySize);
            BinaryPrimitives.WriteInt64BigEndian(entry, i == 0 ? 0 : serialized.Length + i - 1);
            BinaryPrimitives.WriteInt64BigEndian(entry[8..], i == 0 ? serialized.Length : 1);
            BinaryPrimitives.WriteUInt32BigEndian(entry[16..], i == 0 && serializedFirstNode ? 4u : 0u);
            prefix.CopyTo(entry[20..]);
            var variablePath = entry.Slice(20 + prefix.Length, variableLength);
            if (random != null)
            {
                random.NextBytes(variablePath);
                for (int j = 0; j < variablePath.Length; j++)
                    variablePath[j] = pathAlphabet[variablePath[j] & 63];
            }
            int indexStart = 20 + prefix.Length + variableLength;
            if (!Utf8Formatter.TryFormat(i, entry.Slice(indexStart, 8), out int written, new StandardFormat('X', 8)) || written != 8)
                throw new InvalidOperationException("Fixture index does not fit its path.");
            ".resS"u8.CopyTo(entry[(indexStart + 8)..]);
        }

        byte[]? encoded = null;
        int encodedLength = tableLength;
        if (compression == CompressionType.Lz4)
        {
            encoded = new byte[diversePaths ? LZ4Codec.MaximumOutputSize(tableLength) : tableLength / 8 + 1024];
            encodedLength = LZ4Codec.Encode(table, encoded);
            Assert.True(encodedLength > 0);
        }

        Span<byte> fields = header.AsSpan(header.Length - 20);
        int bundleLength = header.Length + encodedLength + payloadLength;
        BinaryPrimitives.WriteInt64BigEndian(fields, bundleLength);
        BinaryPrimitives.WriteInt32BigEndian(fields[8..], encodedLength);
        BinaryPrimitives.WriteInt32BigEndian(fields[12..], tableLength);
        uint flags = (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined | (uint)compression;
        if (atEnd)
            flags |= (uint)ArchiveFlags.BlocksInfoAtTheEnd;
        BinaryPrimitives.WriteUInt32BigEndian(fields[16..], flags);

        byte[] bundle = storedBundle ?? new byte[bundleLength];
        header.CopyTo(bundle, 0);
        if (encoded != null)
            encoded.AsSpan(0, encodedLength).CopyTo(bundle.AsSpan(tableOffset));
        serialized.CopyTo(bundle, atEnd ? header.Length : header.Length + encodedLength);
        return (bundle, header, nodeCount, tableLength);
    }

    private sealed class BoundedReadStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public int LargestRead { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            LargestRead = Math.Max(LargestRead, buffer.Length);
            if (buffer.Length > 64 * 1024)
                throw new InvalidOperationException("Probe read more than 64 KiB at once.");
            return base.Read(buffer);
        }
    }
}
