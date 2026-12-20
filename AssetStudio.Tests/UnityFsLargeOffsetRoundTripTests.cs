#nullable enable
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Editing;
using K4os.Compression.LZ4;
using Microsoft.Win32.SafeHandles;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public sealed class UnityFsLargeOffsetRoundTripTests : IDisposable
{
    private const int ChunkSize = 128 * 1024;
    private const ArchiveFlags BaseBundleFlags =
        ArchiveFlags.BlocksAndDirectoryInfoCombined
        | ArchiveFlags.BlockInfoNeedPaddingAtStart
        | ArchiveFlags.OldWebPluginCompatibility;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("as-large-offset-");
    private readonly ITestOutputHelper _output;

    public UnityFsLargeOffsetRoundTripTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData(8u)]
    [InlineData(9u)]
    public void Real4_1GiB_Lz4UnityFsBundle_EditTextAssetAbove4GiB_RoundTripsVerified(uint bundleVersion)
    {
        var sw = Stopwatch.StartNew();
        var fixture = LoadRealFixtureBundlePayload();

        const int fillerBlockCount = 33_600;
        const long fillerBytes = (long)fillerBlockCount * ChunkSize;
        Assert.True(fillerBytes > 0x1_0000_0000L);

        byte[] headRaw = CreateDeterministicBlock(0x21, "FILLER-HEAD-4GIB-MARKER"u8, atEnd: false);
        byte[] midRaw = CreateDeterministicBlock(0x42, ReadOnlySpan<byte>.Empty, atEnd: false);
        byte[] tailRaw = CreateDeterministicBlock(0x63, "FILLER-TAIL-4GIB-MARKER"u8, atEnd: true);

        byte[] headLz4 = EncodeLz4Block(headRaw);
        byte[] midLz4 = EncodeLz4Block(midRaw);
        byte[] tailLz4 = EncodeLz4Block(tailRaw);
        var fixtureLz4Blocks = EncodePayloadBlocks(fixture.Payload, EncodeLz4Block);

        string sourcePath = Path.Combine(_root.FullName, $"large-4.1gib-v{bundleVersion}.bundle");
        string outputPath = Path.Combine(_root.FullName, $"large-4.1gib-v{bundleVersion}-edited.bundle");

        WriteLargeLz4UnityFsBundle(
            sourcePath,
            bundleVersion,
            fixture.UnityRevision,
            fillerBlockCount,
            headLz4,
            midLz4,
            tailLz4,
            fixture.Nodes,
            fixtureLz4Blocks);

        long inputDiskSize = new FileInfo(sourcePath).Length;
        Assert.InRange(inputDiskSize, 10L * 1024 * 1024, 30L * 1024 * 1024);

        byte[] editedContent = Encoding.UTF8.GetBytes($"Edited TextAsset above 4 GiB offset in UnityFS v{bundleVersion}!");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long managedBefore = GC.GetTotalMemory(forceFullCollection: true);

        var result = BundleTextAssetEditor.WriteRepackedCopy(
            sourcePath,
            fixture.CabName,
            fixture.NotesPathId,
            (ReadOnlyMemory<byte>)editedContent,
            outputPath,
            UnityFsCompressionMode.Lz4);

        long managedAfter = GC.GetTotalMemory(forceFullCollection: false);
        long managedDelta = Math.Max(0L, managedAfter - managedBefore);

        Assert.True(result.UsedStreamingPipeline);
        Assert.Equal(UnityFsCompressionMode.Lz4, result.CompressionMode);
        Assert.True(result.UncompressedPayloadSize > 0x1_0000_0000L);
        Assert.InRange(result.CompressedFileSize, 10L * 1024 * 1024, 30L * 1024 * 1024);
        Assert.True(managedDelta < 50L * 1024 * 1024, $"Managed heap grew by {managedDelta / (1024.0 * 1024.0):F2} MiB.");

        var report = EditRoundTripVerifier.VerifyRoundTrip(
            sourcePath,
            outputPath,
            [
                new EditedObjectExpectation
                {
                    SerializedFileName = fixture.CabName,
                    PathId = fixture.NotesPathId,
                    ExpectedClassId = ClassIDType.TextAsset,
                    AssertEditedObject = (obj, _) => Assert.Equal(editedContent, Assert.IsType<TextAsset>(obj).m_Script)
                }
            ]);

        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Equal(1, report.EditedObjectsVerified);
        Assert.Equal(fixture.Nodes.Length + 1, report.BundleDirectoryNodesVerified);
        Assert.Equal(fixture.Nodes.Length, report.UntouchedNonSerializedEntriesVerified);

        using (var outFs = File.OpenRead(outputPath))
        using (var outReader = FileReader.OpenPlain(outputPath, outFs))
        using (var outBundle = UnityFsBundleRepacker.OpenStreamingBundle(outReader, outFs.Length))
        {
            Assert.Equal(bundleVersion, outBundle.m_Header.version);
            var cabNode = Assert.Single(outBundle.DirectoryNodes, n => n.path == fixture.CabName);
            Assert.True(cabNode.offset >= fillerBytes && cabNode.offset > 0x1_0000_0000L);

            byte[] checkBuf = new byte[64];
            outBundle.BlocksStream!.Position = 0;
            outBundle.BlocksStream.ReadExactly(checkBuf);
            Assert.Equal(headRaw.AsSpan(0, 64).ToArray(), checkBuf);

            outBundle.BlocksStream.Position = fillerBytes - 64;
            outBundle.BlocksStream.ReadExactly(checkBuf);
            Assert.Equal(tailRaw.AsSpan(ChunkSize - 64, 64).ToArray(), checkBuf);
        }

        sw.Stop();
        _output.WriteLine($"Real 4.1 GiB LZ4 UnityFS v{bundleVersion} roundtrip: {sw.Elapsed.TotalSeconds:F2}s, input={inputDiskSize / (1024.0 * 1024.0):F2} MiB, output={result.CompressedFileSize / (1024.0 * 1024.0):F2} MiB, heapDelta={managedDelta / (1024.0 * 1024.0):F2} MiB");
    }

    [Fact]
    public void Real4_5GiB_SparseUncompressedUnityFsV9_PhysicalOffsetAbove4GiB_RepacksToLz4AndVerifies()
    {
        var sw = Stopwatch.StartNew();
        var fixture = LoadRealFixtureBundlePayload();

        const uint sparseBlockSize = 1_610_612_736u;
        const int sparseBlockCount = 3;
        const long fillerBytes = (long)sparseBlockCount * sparseBlockSize;
        Assert.Equal(4_831_838_208L, fillerBytes);
        Assert.True(fillerBytes > 0x1_0000_0000L);

        string sparseSourcePath = Path.Combine(_root.FullName, "sparse-4.5gib-v9.bundle");
        string lz4OutputPath = Path.Combine(_root.FullName, "sparse-4.5gib-v9-repacked-lz4.bundle");

        if (!TryWriteSparseUncompressedV9Bundle(
            sparseSourcePath,
            fixture.UnityRevision,
            sparseBlockCount,
            sparseBlockSize,
            fixture.Nodes,
            fixture.Payload))
        {
            _output.WriteLine("Skipping sparse 4.5 GiB test: target filesystem does not support sparse files.");
            return;
        }

        long sparseLogicalSize = new FileInfo(sparseSourcePath).Length;
        Assert.True(sparseLogicalSize > fillerBytes);

        using (var probeFs = File.OpenRead(sparseSourcePath))
        using (var probeReader = FileReader.OpenPlain(sparseSourcePath, probeFs))
        using (var probed = UnityFsBundleRepacker.OpenMetadataProbe(probeReader, probeFs.Length))
        {
            Assert.Equal(9u, probed.m_Header.version);
            Assert.True(probed.m_Header.size > 0x1_0000_0000L);
            Assert.Equal(4, probed.StorageBlocks.Count);
            Assert.Equal(fillerBytes, probed.StorageBlocks[3].compressedOffset);
            var cabNode = Assert.Single(probed.DirectoryNodes, n => n.path == fixture.CabName);
            Assert.True(cabNode.offset >= fillerBytes && cabNode.offset > 0x1_0000_0000L);
        }

        byte[] editedContent = "Edited TextAsset from 4.5 GiB physical-offset sparse UnityFS v9 bundle!"u8.ToArray();
        var result = BundleTextAssetEditor.WriteRepackedCopy(
            sparseSourcePath,
            fixture.CabName,
            fixture.NotesPathId,
            (ReadOnlyMemory<byte>)editedContent,
            lz4OutputPath,
            UnityFsCompressionMode.Lz4);

        Assert.True(result.UsedStreamingPipeline);
        Assert.Equal(UnityFsCompressionMode.Lz4, result.CompressionMode);
        Assert.True(result.UncompressedPayloadSize > fillerBytes);
        Assert.InRange(result.CompressedFileSize, 10L * 1024 * 1024, 30L * 1024 * 1024);

        var report = EditRoundTripVerifier.VerifyRoundTrip(
            sparseSourcePath,
            lz4OutputPath,
            [
                new EditedObjectExpectation
                {
                    SerializedFileName = fixture.CabName,
                    PathId = fixture.NotesPathId,
                    ExpectedClassId = ClassIDType.TextAsset,
                    AssertEditedObject = (obj, _) => Assert.Equal(editedContent, Assert.IsType<TextAsset>(obj).m_Script)
                }
            ]);

        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Equal(1, report.EditedObjectsVerified);
        Assert.Equal(fixture.Nodes.Length + 1, report.BundleDirectoryNodesVerified);
        Assert.Equal(fixture.Nodes.Length, report.UntouchedNonSerializedEntriesVerified);

        sw.Stop();
        _output.WriteLine($"Real 4.5 GiB sparse UnityFS v9 -> LZ4 roundtrip: {sw.Elapsed.TotalSeconds:F2}s, sparseLogical={sparseLogicalSize / (1024.0 * 1024.0 * 1024.0):F2} GiB, lz4Output={result.CompressedFileSize / (1024.0 * 1024.0):F2} MiB");
    }

    [Theory]
    [InlineData(8u, false)]
    [InlineData(9u, false)]
    [InlineData(9u, true)]
    public void ZstdBundle_UnityFsV8AndV9_StreamingEditAndRoundTripVerification(uint bundleVersion, bool blocksInfoAtEnd)
    {
        Assert.True(UnityFsBundleRepacker.TryParseCompressionMode("zstd", out var parsedMode));
        Assert.Equal(UnityFsCompressionMode.Zstd, parsedMode);
        Assert.True(UnityFsBundleRepacker.TryParseCompressionMode("ZSTANDARD", out var parsedLong));
        Assert.Equal(UnityFsCompressionMode.Zstd, parsedLong);

        var fixture = LoadRealFixtureBundlePayload();

        string sourcePath = Path.Combine(_root.FullName, $"zstd-v{bundleVersion}-{(blocksInfoAtEnd ? "end" : "start")}.bundle");
        string outputPath = Path.Combine(_root.FullName, $"zstd-v{bundleVersion}-{(blocksInfoAtEnd ? "end" : "start")}-edited.bundle");

        WriteZstdUnityFsBundle(sourcePath, bundleVersion, fixture.UnityRevision, blocksInfoAtEnd, fixture.Nodes, fixture.Payload);

        using (var srcFs = File.OpenRead(sourcePath))
        using (var srcReader = FileReader.OpenPlain(sourcePath, srcFs))
        using (var probed = UnityFsBundleRepacker.OpenMetadataProbe(srcReader, srcFs.Length))
        {
            Assert.True(probed.IsBlocksInfoZstd);
            Assert.True(probed.HasZstdStorageBlocks);
            Assert.False(probed.HasUnsupportedStorageBlocks);
            Assert.Equal((int)UnityFsCompressionMode.Zstd, probed.DetectedZstdCodecId);
            Assert.Null(probed.BlocksStream);
            Assert.Equal(0, probed.DecompressedBlockCount);
        }

        using (var srcFs = File.OpenRead(sourcePath))
        using (var srcReader = FileReader.OpenPlain(sourcePath, srcFs))
        using (var streaming = UnityFsBundleRepacker.OpenStreamingBundle(srcReader, srcFs.Length))
        {
            Assert.True(streaming.UsedLazyBlockDecompression);
            Assert.IsType<RegisteredCodecBlockStream>(streaming.BlocksStream);
        }

        byte[] editedContent = Encoding.UTF8.GetBytes($"Zstd native .NET 11 roundtrip v{bundleVersion} atEnd={blocksInfoAtEnd} " + new string('Z', 4096));
        var result = BundleTextAssetEditor.WriteRepackedCopy(
            sourcePath,
            fixture.CabName,
            fixture.NotesPathId,
            (ReadOnlyMemory<byte>)editedContent,
            outputPath,
            UnityFsCompressionMode.Zstd);

        Assert.Equal(UnityFsCompressionMode.Zstd, result.CompressionMode);
        Assert.True(result.UsedStreamingPipeline);

        using (var outFs = File.OpenRead(outputPath))
        using (var outReader = FileReader.OpenPlain(outputPath, outFs))
        using (var outProbe = UnityFsBundleRepacker.OpenMetadataProbe(outReader, outFs.Length))
        {
            Assert.Equal(bundleVersion, outProbe.m_Header.version);
            Assert.Equal((ArchiveFlags)UnityFsCompressionMode.Zstd, outProbe.m_Header.flags & ArchiveFlags.CompressionTypeMask);
            Assert.True(outProbe.IsBlocksInfoZstd);
            Assert.True(outProbe.HasZstdStorageBlocks);
            Assert.False(outProbe.HasUnsupportedStorageBlocks);
            foreach (var block in outProbe.StorageBlocks)
            {
                Assert.Equal((StorageBlockFlags)UnityFsCompressionMode.Zstd, block.flags & StorageBlockFlags.CompressionTypeMask);
            }
        }

        var report = EditRoundTripVerifier.VerifyRoundTrip(
            sourcePath,
            outputPath,
            [
                new EditedObjectExpectation
                {
                    SerializedFileName = fixture.CabName,
                    PathId = fixture.NotesPathId,
                    ExpectedClassId = ClassIDType.TextAsset,
                    AssertEditedObject = (obj, _) => Assert.Equal(editedContent, Assert.IsType<TextAsset>(obj).m_Script)
                }
            ]);

        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Equal(1, report.EditedObjectsVerified);
        Assert.Equal(fixture.Nodes.Length, report.BundleDirectoryNodesVerified);
        Assert.Equal(fixture.Nodes.Length - 1, report.UntouchedNonSerializedEntriesVerified);
    }

    [Fact]
    public void BundleFile_MetadataProbe_DoesNotDecompressLargeLzmaBlockToTempDisk()
    {
        const uint largeLzmaUncompressedBytes = 80u * 1024 * 1024;
        string lzmaPath = Path.Combine(_root.FullName, "large-lzma-probe.bundle");
        string isolatedTemp = _root.CreateSubdirectory("isolated-temp").FullName;

        WriteSingleBlockLzmaBundleHeaderOnlyPayload(lzmaPath, largeLzmaUncompressedBytes);

        string previousTemp = BundleFile.TemporaryDirectory;
        BundleFile.TemporaryDirectory = isolatedTemp;
        try
        {
            Assert.True(BundleFile.TryProbeUnityFsMetadata(lzmaPath, out var probed, out string? error), error);
            using (probed)
            {
                Assert.NotNull(probed);
                Assert.Equal(9u, probed!.m_Header.version);
                Assert.Equal(largeLzmaUncompressedBytes, probed.TotalUncompressedBytes);
                Assert.Single(probed.StorageBlocks);
                Assert.Equal(CompressionType.Lzma, (CompressionType)(probed.StorageBlocks[0].flags & StorageBlockFlags.CompressionTypeMask));
                Assert.Single(probed.DirectoryNodes);
                Assert.Null(probed.BlocksStream);
                Assert.Empty(probed.fileList);
                Assert.Equal(0, probed.DecompressedBlockCount);
                Assert.False(probed.HasUnsupportedStorageBlocks);
            }

            Assert.Empty(Directory.GetFiles(isolatedTemp));
        }
        finally
        {
            BundleFile.TemporaryDirectory = previousTemp;
        }
    }

    [Fact]
    public void Crc32_SlicingBy8_MatchesBitwiseReferenceAcrossLengthsAndChunkBoundaries()
    {
        Assert.Equal(0xCBF43926u, SevenZip.CRC.CalculateDigest("123456789"u8));
        Assert.Equal(0xCBF43926u, UnityFsBundleRepacker.ComputeCrc32("123456789"u8));
        Assert.Equal(0u, SevenZip.CRC.CalculateDigest(ReadOnlySpan<byte>.Empty));

        int[] lengths = [0, 1, 2, 3, 4, 5, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65, 255, 1024, 65537, 131072];
        var rng = new Random(1337);
        foreach (int len in lengths)
        {
            byte[] data = new byte[len];
            rng.NextBytes(data);

            uint expected = ReferenceBitwiseCrc32(data);
            Assert.Equal(expected, SevenZip.CRC.CalculateDigest(data));
            Assert.Equal(expected, UnityFsBundleRepacker.ComputeCrc32(data));

            var spanCrc = new SevenZip.CRC();
            spanCrc.Update(data.AsSpan());
            Assert.Equal(expected, spanCrc.GetDigest());

            var arrCrc = new SevenZip.CRC();
            arrCrc.Update(data, 0, (uint)len);
            Assert.Equal(expected, arrCrc.GetDigest());

            var chunkedCrc = new SevenZip.CRC();
            int pos = 0;
            int step = 1;
            while (pos < len)
            {
                int take = Math.Min(step, len - pos);
                chunkedCrc.Update(data.AsSpan(pos, take));
                pos += take;
                step = (step * 7) % 53 + 1;
            }
            Assert.Equal(expected, chunkedCrc.GetDigest());
        }
    }

    [Fact]
    public void FileReader_Clone_OnReadOnlyMemoryStream_SharesUnderlyingBufferZeroCopy()
    {
        byte[] backing = new byte[4 * 1024 * 1024];
        new Random(42).NextBytes(backing);
        const int sliceOffset = 4096;
        const int sliceLength = 3 * 1024 * 1024;

        var original = FileReader.OpenPlain("memory.bin", new ReadOnlyMemoryStream(backing.AsMemory(sliceOffset, sliceLength)));
        original.Position = 12345;

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        using var cloned = original.Clone();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.IsType<ReadOnlyMemoryStream>(cloned.BaseStream);
        Assert.Equal(12345L, original.Position);
        Assert.Equal(0L, cloned.Position);
        Assert.True(allocAfter - allocBefore < 16 * 1024, $"Expected zero-copy clone, allocated {allocAfter - allocBefore} bytes.");

        Assert.True(FileReader.TryGetPooledMemoryBuffer(cloned.BaseStream, out byte[] clonedBacking, out int outOffset, out int outCount));
        Assert.Same(backing, clonedBacking);
        Assert.Equal(sliceOffset, outOffset);
        Assert.Equal(sliceLength, outCount);

        original.Dispose();

        byte[] sample = new byte[1024];
        cloned.Position = 500_000;
        cloned.ReadExactly(sample);
        Assert.Equal(backing.AsSpan(sliceOffset + 500_000, 1024).ToArray(), sample);
    }

    [Fact]
    public void SymmetricBundleEncryptor_TryEncryptStream_MatchesTryEncryptBitForBitAcrossAllCiphers()
    {
        byte[] unalignedPayload = new byte[300_003];
        byte[] alignedPayload = new byte[300_096];
        var rng = new Random(2026);
        rng.NextBytes(unalignedPayload);
        rng.NextBytes(alignedPayload);

        byte[] skipPrefix = Convert.FromHexString("4D414749435052450102030405060708");
        byte[] ivPrefix16 = Convert.FromHexString("11223344556677889900AABBCCDDEEFF");
        byte[] noncePrefix12 = Convert.FromHexString("000000090000004A01020304");
        byte[] block512Prefix = new byte[26];
        DecryptionHelper.EncryptionMagicBytes.CopyTo(block512Prefix);
        for (int i = 10; i < 26; i++) block512Prefix[i] = (byte)(0xB0 + i);

        var xorshiftMask = new HeaderMaskProfile { Type = "xorshift32", Seed = "0x12345678", Length = 512 };
        var hmacMask = new HeaderMaskProfile { Type = "hmac-sha256-counter", Length = 4096 };

        (string Name, DecryptionProfile Profile, byte[] Plaintext, byte[] Prefix)[] cases =
        [
            ("None+Skip", new DecryptionProfile { Id = "c-none", Algorithm = "none", SkipBytes = 16 }, unalignedPayload, skipPrefix),
            ("Xor+Full", new DecryptionProfile { Id = "c-xor", Algorithm = "xor", XorKeyHex = "5A3C96F123456789" }, unalignedPayload, []),
            ("Xor+Range+Mask+Skip", new DecryptionProfile { Id = "c-xor-r", Algorithm = "xor", XorKeyHex = "5A3C96F1234567", SkipBytes = 16, RangeStart = 123, RangeLength = 200_000, HeaderMask = xorshiftMask }, unalignedPayload, skipPrefix),
            ("Block512", new DecryptionProfile { Id = "c-b512", Algorithm = "chacha-512b-xor", Block512Token = "sample_token_stream_parity" }, unalignedPayload, block512Prefix),
            ("AesCbc+Pkcs7+FixedIv", new DecryptionProfile { Id = "c-cbc-p7", Algorithm = "aes-cbc", KeyHex = "00112233445566778899AABBCCDDEEFF0102030405060708090A0B0C0D0E0F10", IvHex = "A0A1A2A3A4A5A6A7A8A9AAABACADAEAF", Padding = "pkcs7" }, unalignedPayload, []),
            ("AesCbc+Pkcs7+PrefixIv+Mask", new DecryptionProfile { Id = "c-cbc-pre", Algorithm = "aes-cbc", KeyHex = "102030405060708090A0B0C0D0E0F001112131415161718191A1B1C1D1E1F102", IvFromStreamPrefix = true, Padding = "pkcs7", HeaderMask = xorshiftMask }, unalignedPayload, ivPrefix16),
            ("AesCbc+NoPad+Range+HashIv", new DecryptionProfile { Id = "c-cbc-np", Algorithm = "aes-cbc", KeyHex = "00112233445566778899AABBCCDDEEFF", IvFromFileNameHash = "sha256", Padding = "none", RangeStart = 17, RangeLength = 150_000 }, unalignedPayload, []),
            ("AesCbc+Pkcs7+Empty", new DecryptionProfile { Id = "c-cbc-empty", Algorithm = "aes-cbc", KeyHex = "00112233445566778899AABBCCDDEEFF", IvHex = "A0A1A2A3A4A5A6A7A8A9AAABACADAEAF", Padding = "pkcs7" }, [], []),
            ("AesEcb+Pkcs7", new DecryptionProfile { Id = "c-ecb-p7", Algorithm = "aes-ecb", KeyHex = "AABBCCDDEEFF00112233445566778899", Padding = "pkcs7", HeaderMask = hmacMask }, unalignedPayload, []),
            ("AesEcb+NoPad+Range", new DecryptionProfile { Id = "c-ecb-np", Algorithm = "aes-ecb", KeyHex = "AABBCCDDEEFF00112233445566778899", Padding = "none", RangeStart = 31, RangeLength = 250_000 }, unalignedPayload, []),
            ("AesCtr+LE+Range+Mask", new DecryptionProfile { Id = "c-ctr-le", Algorithm = "aes-ctr", KeyHex = "0F1E2D3C4B5A69788796A5B4C3D2E1F0", IvFromStreamPrefix = true, CounterStart = 7, CounterLittleEndian = true, RangeStart = 64, RangeLength = 220_000, HeaderMask = xorshiftMask }, unalignedPayload, ivPrefix16),
            ("AesCtr+BE", new DecryptionProfile { Id = "c-ctr-be", Algorithm = "aes-ctr", KeyHex = "0F1E2D3C4B5A69788796A5B4C3D2E1F0", IvHex = "0102030405060708090A0B0C0D0E0F10", CounterStart = 3, CounterLittleEndian = false }, unalignedPayload, []),
            ("ChaCha20+Range+Mask", new DecryptionProfile { Id = "c-chacha", Algorithm = "chacha20", KeyHex = "000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F", IvFromStreamPrefix = true, CounterStart = 5, RangeStart = 19, RangeLength = 210_000, HeaderMask = xorshiftMask }, unalignedPayload, noncePrefix12),
            ("Rijndael128+Pkcs7", new DecryptionProfile { Id = "c-rij128", Algorithm = "rijndael-cbc", BlockSizeBits = 128, KeyHex = "00112233445566778899AABBCCDDEEFF", IvHex = "102030405060708090A0B0C0D0E0F000", Padding = "pkcs7" }, unalignedPayload, []),
            ("Rijndael192+Pkcs7+Mask", new DecryptionProfile { Id = "c-rij192", Algorithm = "rijndael-cbc", BlockSizeBits = 192, KeyHex = "00112233445566778899AABBCCDDEEFF0011223344556677", IvHex = "102030405060708090A0B0C0D0E0F0001122334455667788", Padding = "pkcs7", HeaderMask = xorshiftMask }, unalignedPayload, []),
            ("Rijndael256+NoPad", new DecryptionProfile { Id = "c-rij256-np", Algorithm = "rijndael-cbc", BlockSizeBits = 256, KeyHex = "00112233445566778899AABBCCDDEEFF102132435465768798A9BACBDCEDFE0F", IvHex = "F0E1D2C3B4A5968778695A4B3C2D1E0F0F1E2D3C4B5A69788796A5B4C3D2E1F0", Padding = "none" }, alignedPayload, []),
            ("Rijndael256+Pkcs7+Empty", new DecryptionProfile { Id = "c-rij256-e", Algorithm = "rijndael-cbc", BlockSizeBits = 256, KeyHex = "00112233445566778899AABBCCDDEEFF102132435465768798A9BACBDCEDFE0F", IvHex = "F0E1D2C3B4A5968778695A4B3C2D1E0F0F1E2D3C4B5A69788796A5B4C3D2E1F0", Padding = "pkcs7" }, [], []),
        ];

        foreach (var (name, profile, plain, prefix) in cases)
        {
            Assert.True(
                SymmetricBundleEncryptor.TryEncrypt(plain, profile, "target.bundle", prefix, out byte[] expected, out string? errMem),
                $"{name} TryEncrypt failed: {errMem}");

            using var src = new ShortReadStream(plain, maxReadPerCall: 4093);
            using var dst = new MemoryStream();
            Assert.True(
                SymmetricBundleEncryptor.TryEncryptStream(src, dst, profile, "target.bundle", prefix, out long written, out string? errStream),
                $"{name} TryEncryptStream failed: {errStream}");

            Assert.Equal(expected.LongLength, written);
            Assert.Equal(expected.LongLength, dst.Length);
            Assert.True(expected.AsSpan().SequenceEqual(dst.ToArray()), $"{name} stream output diverged from TryEncrypt.");
        }
    }

    private sealed record FixturePayload(
        string CabName,
        long NotesPathId,
        string UnityRevision,
        byte[] Payload,
        (string Path, long Offset, long Size, uint Flags)[] Nodes);

    private static FixturePayload LoadRealFixtureBundlePayload()
    {
        string fixturePath = UnityFixtureCorpus.File("6000.7/fixture/StandaloneWindows64/lz4/fixture");
        using var fs = File.OpenRead(fixturePath);
        using var reader = FileReader.OpenPlain(fixturePath, fs);
        using var bundle = UnityFsBundleRepacker.OpenStreamingBundle(reader, fs.Length);
        var cabNode = Assert.Single(bundle.DirectoryNodes, n => (n.flags & 4) != 0);
        byte[] payload = new byte[checked((int)bundle.BlocksStream!.Length)];
        bundle.BlocksStream.Position = 0;
        bundle.BlocksStream.ReadExactly(payload);
        var nodes = bundle.DirectoryNodes
            .Select(n => (n.path, n.offset, n.size, n.flags))
            .ToArray();

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(fixturePath);
        var sf = Assert.Single(manager.assetsFileList);
        var notes = Assert.Single(sf.Objects.OfType<TextAsset>(), t => t.m_Name == "notes");
        return new FixturePayload(cabNode.path, notes.m_PathID, bundle.m_Header.unityRevision, payload, nodes);
    }

    private static (int UncompressedSize, byte[] Encoded)[] EncodePayloadBlocks(byte[] payload, Func<ReadOnlySpan<byte>, byte[]> encode)
    {
        var blocks = new System.Collections.Generic.List<(int, byte[])>();
        for (int pos = 0; pos < payload.Length; pos += ChunkSize)
        {
            int len = Math.Min(ChunkSize, payload.Length - pos);
            blocks.Add((len, encode(payload.AsSpan(pos, len))));
        }
        return blocks.ToArray();
    }

    private static byte[] CreateDeterministicBlock(byte fillByte, ReadOnlySpan<byte> marker, bool atEnd)
    {
        byte[] block = new byte[ChunkSize];
        block.AsSpan().Fill(fillByte);
        if (!marker.IsEmpty)
        {
            int pos = atEnd ? ChunkSize - marker.Length : 0;
            marker.CopyTo(block.AsSpan(pos));
        }
        return block;
    }

    private static byte[] EncodeLz4Block(ReadOnlySpan<byte> raw)
    {
        byte[] dst = new byte[LZ4Codec.MaximumOutputSize(raw.Length)];
        int written = LZ4Codec.Encode(raw, dst, LZ4Level.L00_FAST);
        Assert.True(written > 0);
        return dst.AsSpan(0, written).ToArray();
    }

    private static byte[] EncodeZstdBlock(ReadOnlySpan<byte> raw)
    {
        byte[] dst = new byte[checked((int)ZstandardEncoder.GetMaxCompressedLength(raw.Length))];
        Assert.True(ZstandardEncoder.TryCompress(raw, dst, out int written, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2));
        return dst.AsSpan(0, written).ToArray();
    }

    private static void WriteLargeLz4UnityFsBundle(
        string path,
        uint bundleVersion,
        string unityRevision,
        int fillerBlockCount,
        byte[] headLz4,
        byte[] midLz4,
        byte[] tailLz4,
        (string Path, long Offset, long Size, uint Flags)[] fixtureNodes,
        (int UncompressedSize, byte[] Encoded)[] fixtureLz4Blocks)
    {
        bool explicitOffsets = bundleVersion == 9;
        long fillerLogicalSize = (long)fillerBlockCount * ChunkSize;
        int totalBlocks = fillerBlockCount + fixtureLz4Blocks.Length;

        using var tableStream = new MemoryStream();
        tableStream.Write(new byte[16]);
        WriteInt32BE(tableStream, totalBlocks);

        long runningOffset = 0;
        for (int i = 0; i < fillerBlockCount; i++)
        {
            byte[] encoded = i == 0 ? headLz4 : (i == fillerBlockCount - 1 ? tailLz4 : midLz4);
            if (explicitOffsets) runningOffset = Align16(runningOffset);
            WriteUInt32BE(tableStream, (uint)ChunkSize);
            WriteUInt32BE(tableStream, (uint)encoded.Length);
            WriteUInt16BE(tableStream, (ushort)UnityFsCompressionMode.Lz4);
            if (explicitOffsets) WriteInt64BE(tableStream, runningOffset);
            runningOffset += encoded.Length;
        }

        foreach (var (uncompSize, encoded) in fixtureLz4Blocks)
        {
            if (explicitOffsets) runningOffset = Align16(runningOffset);
            WriteUInt32BE(tableStream, (uint)uncompSize);
            WriteUInt32BE(tableStream, (uint)encoded.Length);
            WriteUInt16BE(tableStream, (ushort)UnityFsCompressionMode.Lz4);
            if (explicitOffsets) WriteInt64BE(tableStream, runningOffset);
            runningOffset += encoded.Length;
        }
        if (explicitOffsets) runningOffset = Align16(runningOffset);

        WriteInt32BE(tableStream, fixtureNodes.Length + 1);
        WriteInt64BE(tableStream, 0L);
        WriteInt64BE(tableStream, fillerLogicalSize);
        WriteUInt32BE(tableStream, 0u);
        WriteNullTerminatedUtf8(tableStream, "filler.resS");

        foreach (var node in fixtureNodes)
        {
            WriteInt64BE(tableStream, fillerLogicalSize + node.Offset);
            WriteInt64BE(tableStream, node.Size);
            WriteUInt32BE(tableStream, node.Flags);
            WriteNullTerminatedUtf8(tableStream, node.Path);
        }

        byte[] rawTable = tableStream.ToArray();
        byte[] compressedTable = EncodeLz4Block(rawTable);

        using var headerPrefix = new MemoryStream();
        WriteNullTerminatedUtf8(headerPrefix, "UnityFS");
        WriteUInt32BE(headerPrefix, bundleVersion);
        WriteNullTerminatedUtf8(headerPrefix, "5.x.x");
        WriteNullTerminatedUtf8(headerPrefix, unityRevision);
        byte[] prefixBytes = headerPrefix.ToArray();

        long headerEnd = Align16(prefixBytes.Length + 20);
        long dataStart = Align16(headerEnd + compressedTable.Length);
        long totalFileSize = dataStart + runningOffset;
        ArchiveFlags flags = BaseBundleFlags | (ArchiveFlags)UnityFsCompressionMode.Lz4;

        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.SequentialScan);
        fs.Write(prefixBytes);
        WriteInt64BE(fs, totalFileSize);
        WriteUInt32BE(fs, (uint)compressedTable.Length);
        WriteUInt32BE(fs, (uint)rawTable.Length);
        WriteUInt32BE(fs, (uint)flags);
        WriteZeros(fs, (int)(headerEnd - fs.Position));
        fs.Write(compressedTable);
        WriteZeros(fs, (int)(dataStart - fs.Position));

        Span<byte> pad = stackalloc byte[16];
        pad.Clear();
        for (int i = 0; i < fillerBlockCount; i++)
        {
            byte[] encoded = i == 0 ? headLz4 : (i == fillerBlockCount - 1 ? tailLz4 : midLz4);
            if (explicitOffsets)
            {
                int p = (int)((-(fs.Position - dataStart)) & 15L);
                if (p != 0) fs.Write(pad[..p]);
            }
            fs.Write(encoded);
        }

        foreach (var (_, encoded) in fixtureLz4Blocks)
        {
            if (explicitOffsets)
            {
                int p = (int)((-(fs.Position - dataStart)) & 15L);
                if (p != 0) fs.Write(pad[..p]);
            }
            fs.Write(encoded);
        }
        if (explicitOffsets)
        {
            int p = (int)((-(fs.Position - dataStart)) & 15L);
            if (p != 0) fs.Write(pad[..p]);
        }

        Assert.Equal(totalFileSize, fs.Position);
    }

    private static bool TryWriteSparseUncompressedV9Bundle(
        string path,
        string unityRevision,
        int sparseBlockCount,
        uint sparseBlockSize,
        (string Path, long Offset, long Size, uint Flags)[] fixtureNodes,
        byte[] fixturePayload)
    {
        long fillerBytes = (long)sparseBlockCount * sparseBlockSize;
        long fixturePhysicalOffset = fillerBytes;
        long payloadStorageEnd = Align16(fixturePhysicalOffset + fixturePayload.Length);

        using var tableStream = new MemoryStream();
        tableStream.Write(new byte[16]);
        WriteInt32BE(tableStream, sparseBlockCount + 1);
        for (int i = 0; i < sparseBlockCount; i++)
        {
            WriteUInt32BE(tableStream, sparseBlockSize);
            WriteUInt32BE(tableStream, sparseBlockSize);
            WriteUInt16BE(tableStream, (ushort)UnityFsCompressionMode.None);
            WriteInt64BE(tableStream, (long)i * sparseBlockSize);
        }
        WriteUInt32BE(tableStream, (uint)fixturePayload.Length);
        WriteUInt32BE(tableStream, (uint)fixturePayload.Length);
        WriteUInt16BE(tableStream, (ushort)UnityFsCompressionMode.None);
        WriteInt64BE(tableStream, fixturePhysicalOffset);

        WriteInt32BE(tableStream, fixtureNodes.Length + 1);
        WriteInt64BE(tableStream, 0L);
        WriteInt64BE(tableStream, fillerBytes);
        WriteUInt32BE(tableStream, 0u);
        WriteNullTerminatedUtf8(tableStream, "filler.resS");

        foreach (var node in fixtureNodes)
        {
            WriteInt64BE(tableStream, fillerBytes + node.Offset);
            WriteInt64BE(tableStream, node.Size);
            WriteUInt32BE(tableStream, node.Flags);
            WriteNullTerminatedUtf8(tableStream, node.Path);
        }

        byte[] rawTable = tableStream.ToArray();
        using var headerPrefix = new MemoryStream();
        WriteNullTerminatedUtf8(headerPrefix, "UnityFS");
        WriteUInt32BE(headerPrefix, 9u);
        WriteNullTerminatedUtf8(headerPrefix, "5.x.x");
        WriteNullTerminatedUtf8(headerPrefix, unityRevision);
        byte[] prefixBytes = headerPrefix.ToArray();

        long headerEnd = Align16(prefixBytes.Length + 20);
        long dataStart = Align16(headerEnd + rawTable.Length);
        long totalFileSize = dataStart + payloadStorageEnd;
        ArchiveFlags flags = BaseBundleFlags;

        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        if (!TryEnableSparseFile(fs.SafeFileHandle))
        {
            fs.Dispose();
            if (File.Exists(path)) File.Delete(path);
            return false;
        }

        fs.Write(prefixBytes);
        WriteInt64BE(fs, totalFileSize);
        WriteUInt32BE(fs, (uint)rawTable.Length);
        WriteUInt32BE(fs, (uint)rawTable.Length);
        WriteUInt32BE(fs, (uint)flags);
        WriteZeros(fs, (int)(headerEnd - fs.Position));
        fs.Write(rawTable);
        WriteZeros(fs, (int)(dataStart - fs.Position));

        for (int i = 0; i < sparseBlockCount; i++)
        {
            fs.Position = dataStart + (long)i * sparseBlockSize;
            fs.Write(Encoding.ASCII.GetBytes($"SPARSE-BLOCK-{i}-HEADER"));
        }

        fs.Position = dataStart + fixturePhysicalOffset;
        fs.Write(fixturePayload);
        fs.SetLength(totalFileSize);
        fs.Flush();
        return true;
    }

    private static void WriteZstdUnityFsBundle(
        string path,
        uint bundleVersion,
        string unityRevision,
        bool blocksInfoAtEnd,
        (string Path, long Offset, long Size, uint Flags)[] fixtureNodes,
        byte[] fixturePayload)
    {
        bool explicitOffsets = bundleVersion == 9;

        using var blocksData = new MemoryStream();
        var blockEntries = new System.Collections.Generic.List<(uint Uncomp, uint Comp, long Offset)>();
        for (int pos = 0; pos < fixturePayload.Length; pos += ChunkSize)
        {
            int len = Math.Min(ChunkSize, fixturePayload.Length - pos);
            byte[] encoded = EncodeZstdBlock(fixturePayload.AsSpan(pos, len));
            if (explicitOffsets)
            {
                int p = (int)((-blocksData.Position) & 15L);
                if (p != 0) WriteZeros(blocksData, p);
            }
            long blockOffset = blocksData.Position;
            blocksData.Write(encoded);
            blockEntries.Add(((uint)len, (uint)encoded.Length, blockOffset));
        }
        if (explicitOffsets)
        {
            int p = (int)((-blocksData.Position) & 15L);
            if (p != 0) WriteZeros(blocksData, p);
        }
        byte[] storageBlob = blocksData.ToArray();

        using var tableStream = new MemoryStream();
        tableStream.Write(new byte[16]);
        WriteInt32BE(tableStream, blockEntries.Count);
        foreach (var (uncomp, comp, offset) in blockEntries)
        {
            WriteUInt32BE(tableStream, uncomp);
            WriteUInt32BE(tableStream, comp);
            WriteUInt16BE(tableStream, (ushort)UnityFsCompressionMode.Zstd);
            if (explicitOffsets) WriteInt64BE(tableStream, offset);
        }

        WriteInt32BE(tableStream, fixtureNodes.Length);
        foreach (var node in fixtureNodes)
        {
            WriteInt64BE(tableStream, node.Offset);
            WriteInt64BE(tableStream, node.Size);
            WriteUInt32BE(tableStream, node.Flags);
            WriteNullTerminatedUtf8(tableStream, node.Path);
        }

        byte[] rawTable = tableStream.ToArray();
        byte[] compressedTable = EncodeZstdBlock(rawTable);

        using var headerPrefix = new MemoryStream();
        WriteNullTerminatedUtf8(headerPrefix, "UnityFS");
        WriteUInt32BE(headerPrefix, bundleVersion);
        WriteNullTerminatedUtf8(headerPrefix, "5.x.x");
        WriteNullTerminatedUtf8(headerPrefix, unityRevision);
        byte[] prefixBytes = headerPrefix.ToArray();

        ArchiveFlags flags = BaseBundleFlags | (ArchiveFlags)UnityFsCompressionMode.Zstd | (blocksInfoAtEnd ? ArchiveFlags.BlocksInfoAtTheEnd : 0);
        long headerEnd = Align16(prefixBytes.Length + 20);
        long dataStart = blocksInfoAtEnd ? headerEnd : Align16(headerEnd + compressedTable.Length);
        long totalFileSize = dataStart + storageBlob.Length + (blocksInfoAtEnd ? compressedTable.Length : 0);

        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        fs.Write(prefixBytes);
        WriteInt64BE(fs, totalFileSize);
        WriteUInt32BE(fs, (uint)compressedTable.Length);
        WriteUInt32BE(fs, (uint)rawTable.Length);
        WriteUInt32BE(fs, (uint)flags);
        WriteZeros(fs, (int)(headerEnd - fs.Position));
        if (!blocksInfoAtEnd)
        {
            fs.Write(compressedTable);
            WriteZeros(fs, (int)(dataStart - fs.Position));
        }
        fs.Write(storageBlob);
        if (blocksInfoAtEnd)
        {
            fs.Write(compressedTable);
        }
        Assert.Equal(totalFileSize, fs.Position);
    }

    private static void WriteSingleBlockLzmaBundleHeaderOnlyPayload(string path, uint declaredUncompressedBytes)
    {
        // Minimal 16-byte placeholder LZMA block payload: metadata probe must never decompress it.
        byte[] dummyLzmaBlock = [0x5D, 0x00, 0x00, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];

        using var tableStream = new MemoryStream();
        tableStream.Write(new byte[16]);
        WriteInt32BE(tableStream, 1);
        WriteUInt32BE(tableStream, declaredUncompressedBytes);
        WriteUInt32BE(tableStream, (uint)dummyLzmaBlock.Length);
        WriteUInt16BE(tableStream, (ushort)CompressionType.Lzma);
        WriteInt64BE(tableStream, 0L);

        WriteInt32BE(tableStream, 1);
        WriteInt64BE(tableStream, 0L);
        WriteInt64BE(tableStream, declaredUncompressedBytes);
        WriteUInt32BE(tableStream, 0u);
        WriteNullTerminatedUtf8(tableStream, "large-lzma.resS");

        byte[] rawTable = tableStream.ToArray();
        using var headerPrefix = new MemoryStream();
        WriteNullTerminatedUtf8(headerPrefix, "UnityFS");
        WriteUInt32BE(headerPrefix, 9u);
        WriteNullTerminatedUtf8(headerPrefix, "5.x.x");
        WriteNullTerminatedUtf8(headerPrefix, "7000.0.0a22");
        byte[] prefixBytes = headerPrefix.ToArray();

        long headerEnd = Align16(prefixBytes.Length + 20);
        long dataStart = Align16(headerEnd + rawTable.Length);
        long totalFileSize = dataStart + dummyLzmaBlock.Length;

        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        fs.Write(prefixBytes);
        WriteInt64BE(fs, totalFileSize);
        WriteUInt32BE(fs, (uint)rawTable.Length);
        WriteUInt32BE(fs, (uint)rawTable.Length);
        WriteUInt32BE(fs, (uint)BaseBundleFlags);
        WriteZeros(fs, (int)(headerEnd - fs.Position));
        fs.Write(rawTable);
        WriteZeros(fs, (int)(dataStart - fs.Position));
        fs.Write(dummyLzmaBlock);
    }

    private static uint ReferenceBitwiseCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
            }
        }
        return crc ^ 0xFFFFFFFFu;
    }

    private static long Align16(long value) => (value + 15L) & ~15L;

    private static void WriteZeros(Stream stream, int count)
    {
        if (count <= 0) return;
        Span<byte> zeros = stackalloc byte[Math.Min(count, 64)];
        zeros.Clear();
        int remaining = count;
        while (remaining > 0)
        {
            int take = Math.Min(remaining, zeros.Length);
            stream.Write(zeros[..take]);
            remaining -= take;
        }
    }

    private static void WriteNullTerminatedUtf8(Stream stream, string value)
    {
        stream.Write(Encoding.UTF8.GetBytes(value));
        stream.WriteByte(0);
    }

    private static void WriteUInt16BE(Stream stream, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteInt32BE(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteUInt32BE(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteInt64BE(Stream stream, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        stream.Write(buf);
    }

    private static bool TryEnableSparseFile(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        const uint FsctlSetSparse = 0x000900C4u;
        return DeviceIoControl(handle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    private sealed class ShortReadStream(byte[] data, int maxReadPerCall) : MemoryStream(data, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, Math.Min(count, maxReadPerCall));

        public override int Read(Span<byte> buffer) =>
            base.Read(buffer[..Math.Min(buffer.Length, maxReadPerCall)]);
    }
}
