#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.CLI;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public sealed class MalformedAndTruncatedCorpusTests
    {
        // =========================================================================
        // A. UnityFS Bundle corruption & truncation
        // =========================================================================

        [Theory]
        [InlineData(8)]  // cut right after "UnityFS\0"
        [InlineData(10)] // cut mid-version uint32
        [InlineData(26)] // cut mid-unityRevision / before size field
        [InlineData(38)] // cut inside size/blocksInfoSize/flags header tail
        public void UnityFs_TruncatedHeader_ThrowsEndOfStreamAndAssetsManagerSkipsCleanly(int truncatedLength)
        {
            var validBundle = BuildValidTextBundle("CAB-hdr01", "HeaderCheck", "payload", CompressionType.None, CompressionType.None);
            var truncated = validBundle.AsSpan(0, truncatedLength).ToArray();

            using (var ms = new MemoryStream(truncated))
            using (var reader = new FileReader("truncated_header.bundle", ms))
            {
                Assert.Equal(FileType.BundleFile, reader.FileType);
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }

            AssertAssetsManagerSkipsMalformedFileCleanly("truncated_header.bundle", truncated);
        }

        [Fact]
        public void UnityFs_TruncatedBlocksInfoDirectory_FailsCleanlyAcrossLayouts()
        {
            var validInline = BuildValidTextBundle("CAB-bi01", "InlineBi", "hello inline blocks info", CompressionType.Lz4, CompressionType.Lz4, blocksInfoAtEnd: false);
            int headerEnd = FindUnityFsHeaderEndOffset(validInline);

            // 1) Inline compressed blocks-info cut in half (no block payload present)
            var inlineCut = validInline.AsSpan(0, headerEnd + 8).ToArray();
            using (var ms = new MemoryStream(inlineCut))
            using (var reader = new FileReader("inline_cut_bi.bundle", ms))
            {
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }

            // 2) BlocksInfoAtTheEnd cut 6 bytes off the end so trailing blocks-info is damaged
            var validTail = BuildValidTextBundle("CAB-bi02", "TailBi", "hello trailing blocks info", CompressionType.Lz4, CompressionType.Lz4, blocksInfoAtEnd: true);
            var tailCut = validTail.AsSpan(0, validTail.Length - 6).ToArray();
            using (var ms = new MemoryStream(tailCut))
            using (var reader = new FileReader("tail_cut_bi.bundle", ms))
            {
                var ex = Assert.ThrowsAny<Exception>(() => new BundleFile(reader));
                Assert.True(ex is IOException or InvalidDataException or EndOfStreamException, $"Unexpected exception type: {ex.GetType().Name}");
            }

            // 3) Uncompressed blocks-info truncated mid-hash (only 10 bytes)
            var shortBi = new byte[10];
            var shortBiBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)shortBi.Length,
                uncompressedBlocksInfoSize: (uint)shortBi.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: shortBi);
            using (var ms = new MemoryStream(shortBiBundle))
            using (var reader = new FileReader("short_uncompressed_bi.bundle", ms))
            {
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }

            // 4) Uncompressed blocks-info declaring 100 storage blocks inside 24 bytes
            using (var biMs = new MemoryStream())
            {
                biMs.Write(new byte[16]); // hash
                WriteInt32BE(biMs, 100);  // impossible block count
                biMs.Write(new byte[4]);
                var bi = biMs.ToArray();
                var bundle = BuildUnityFsV6RawHeader(0, (uint)bi.Length, (uint)bi.Length, ArchiveFlags.BlocksAndDirectoryInfoCombined, bi);
                using var ms = new MemoryStream(bundle);
                using var reader = new FileReader("truncated_block_table.bundle", ms);
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }

            AssertAssetsManagerSkipsMalformedFileCleanly("inline_cut_bi.bundle", inlineCut);
        }

        [Fact]
        public void UnityFs_ImpossibleUncompressedSize_TriggersGuardWithoutLargeAllocation()
        {
            const uint twoGiB = 0x8000_0000u; // 2,147,483,648 bytes
            var smallPayload = CreateDeterministicPayload(32, seed: 7);

            // 1) Malicious uncompressedBlocksInfoSize = 2 GiB from 32-byte payload
            var maliciousHeaderBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 128,
                compressedBlocksInfoSize: (uint)smallPayload.Length,
                uncompressedBlocksInfoSize: twoGiB,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined | (ArchiveFlags)CompressionType.Lz4,
                trailingBytes: smallPayload);

            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            using (var ms = new MemoryStream(maliciousHeaderBundle))
            using (var reader = new FileReader("malicious_bi_2gib.bundle", ms))
            {
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }
            long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            Assert.True(allocAfter - allocBefore < 16L * 1024 * 1024, $"Unexpectedly high allocation: {allocAfter - allocBefore} bytes");

            // 2) Malicious StorageBlock uncompressedSize = 2 GiB (> int.MaxValue) with 32-byte LZ4 payload
            var lz4BlockInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize: twoGiB, compressedSize: (uint)smallPayload.Length, flags: (StorageBlockFlags)CompressionType.Lz4) },
                new[] { (offset: 0L, size: 16L, flags: 4u, path: "CAB-oom/data") });
            var lz4OomBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)lz4BlockInfo.Length,
                uncompressedBlocksInfoSize: (uint)lz4BlockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(lz4BlockInfo, smallPayload));

            allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            using (var ms = new MemoryStream(lz4OomBundle))
            using (var reader = new FileReader("malicious_lz4_block_2gib.bundle", ms))
            {
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }
            allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            Assert.True(allocAfter - allocBefore < 16L * 1024 * 1024, $"Unexpectedly high allocation: {allocAfter - allocBefore} bytes");

            // 3) Malicious StorageBlock uncompressedSize = 2 GiB with Zstd frame magic and 32-byte payload
            var zstdLikePayload = new byte[32];
            BinaryPrimitives.WriteUInt32LittleEndian(zstdLikePayload, 0xFD2FB528u);
            var zstdBlockInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize: twoGiB, compressedSize: (uint)zstdLikePayload.Length, flags: (StorageBlockFlags)5) },
                new[] { (offset: 0L, size: 16L, flags: 4u, path: "CAB-oom-zstd/data") });
            var zstdOomBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)zstdBlockInfo.Length,
                uncompressedBlocksInfoSize: (uint)zstdBlockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(zstdBlockInfo, zstdLikePayload));

            allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            using (var ms = new MemoryStream(zstdOomBundle))
            using (var reader = new FileReader("malicious_zstd_block_2gib.bundle", ms))
            {
                Assert.Throws<IOException>(() => new BundleFile(reader));
            }
            allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            Assert.True(allocAfter - allocBefore < 16L * 1024 * 1024, $"Unexpectedly high allocation: {allocAfter - allocBefore} bytes");

            // 4) Malicious LZMA dictionary size = 2 GiB in a 32-byte LZMA block payload
            var lzmaEvilPayload = new byte[32];
            lzmaEvilPayload[0] = 0x5D; // lc=3, lp=0, pb=2
            BinaryPrimitives.WriteUInt32LittleEndian(lzmaEvilPayload.AsSpan(1, 4), twoGiB);
            var lzmaBlockInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize: 1024u, compressedSize: (uint)lzmaEvilPayload.Length, flags: (StorageBlockFlags)CompressionType.Lzma) },
                new[] { (offset: 0L, size: 16L, flags: 4u, path: "CAB-oom-lzma/data") });
            var lzmaOomBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)lzmaBlockInfo.Length,
                uncompressedBlocksInfoSize: (uint)lzmaBlockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(lzmaBlockInfo, lzmaEvilPayload));

            allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            using (var ms = new MemoryStream(lzmaOomBundle))
            using (var reader = new FileReader("malicious_lzma_dict_2gib.bundle", ms))
            {
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }
            allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            Assert.True(allocAfter - allocBefore < 16L * 1024 * 1024, $"Unexpectedly high allocation: {allocAfter - allocBefore} bytes");
            // 5) Malicious sub-2GiB StorageBlock uncompressedSize (0x7FFF_0000 ~2 GiB) from 32-byte LZ4 payload (sequential & parallel)
            const uint nearlyTwoGiB = 0x7FFF_0000u;
            var sub2gLz4BlockInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize: nearlyTwoGiB, compressedSize: (uint)smallPayload.Length, flags: (StorageBlockFlags)CompressionType.Lz4) },
                new[] { (offset: 0L, size: 16L, flags: 4u, path: "CAB-oom-lz4-sub2g/data") });
            var sub2gLz4Bundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)sub2gLz4BlockInfo.Length,
                uncompressedBlocksInfoSize: (uint)sub2gLz4BlockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(sub2gLz4BlockInfo, smallPayload));

            allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            using (var ms = new MemoryStream(sub2gLz4Bundle))
            using (var reader = new FileReader("malicious_lz4_sub2g.bundle", ms))
            {
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }
            allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            Assert.True(allocAfter - allocBefore < 16L * 1024 * 1024, $"Unexpectedly high allocation: {allocAfter - allocBefore} bytes");

            // 6) Malicious sub-2GiB StorageBlock uncompressedSize across 4 blocks (parallel path) before SetLength
            var parallelSub2gBlocks = Enumerable.Range(0, 4)
                .Select(_ => (uncompressedSize: 0x1000_0000u, compressedSize: (uint)smallPayload.Length, flags: (StorageBlockFlags)CompressionType.Lz4))
                .ToArray();
            var parallelSub2gBlockInfo = BuildBlocksInfoBytes(
                parallelSub2gBlocks,
                new[] { (offset: 0L, size: 16L, flags: 4u, path: "CAB-oom-parallel/data") });
            var parallelSub2gBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)parallelSub2gBlockInfo.Length,
                uncompressedBlocksInfoSize: (uint)parallelSub2gBlockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(parallelSub2gBlockInfo, Enumerable.Repeat(smallPayload, 4).SelectMany(x => x).ToArray()));

            allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            using (var ms = new MemoryStream(parallelSub2gBundle))
            using (var reader = new FileReader("malicious_parallel_lz4.bundle", ms))
            {
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader, decompressionCache: null, allowParallelDecompression: true));
            }
            allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            Assert.True(allocAfter - allocBefore < 16L * 1024 * 1024, $"Unexpectedly high allocation: {allocAfter - allocBefore} bytes");

            // 7) Malicious sub-2GiB StorageBlock uncompressedSize (0x7FFF_0000) with Zstd frame magic and 32-byte payload
            var sub2gZstdBlockInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize: nearlyTwoGiB, compressedSize: (uint)zstdLikePayload.Length, flags: (StorageBlockFlags)5) },
                new[] { (offset: 0L, size: 16L, flags: 4u, path: "CAB-oom-zstd-sub2g/data") });
            var sub2gZstdBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)sub2gZstdBlockInfo.Length,
                uncompressedBlocksInfoSize: (uint)sub2gZstdBlockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(sub2gZstdBlockInfo, zstdLikePayload));

            allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            using (var ms = new MemoryStream(sub2gZstdBundle))
            using (var reader = new FileReader("malicious_zstd_sub2g.bundle", ms))
            {
                Assert.Throws<IOException>(() => new BundleFile(reader));
            }
            allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            Assert.True(allocAfter - allocBefore < 16L * 1024 * 1024, $"Unexpectedly high allocation: {allocAfter - allocBefore} bytes");
        }

        [Theory]
        [InlineData(1024, false)] // sequential path (< 4 blocks)
        [InlineData(256, true)]   // parallel path (>= 4 blocks)
        public void UnityFs_CorruptedLz4BlockPayload_ThrowsIOExceptionInSequentialAndParallelPaths(int splitBlockSize, bool allowParallel)
        {
            var payload = CreateCompressiblePayload(2048, seed: 13);
            var bundleBytes = BuildUnityFsV6Bundle(
                new[] { ("CAB-corrupt-lz4/data.bin", payload, 4u) },
                CompressionType.None,
                CompressionType.Lz4,
                blocksInfoAtEnd: false,
                splitBlockSize: splitBlockSize);

            // Corrupt the last 16 bytes of the compressed stream with invalid LZ4 tokens/match offsets
            for (int i = bundleBytes.Length - 16; i < bundleBytes.Length; i++)
            {
                bundleBytes[i] = 0xFF;
            }

            using (var ms = new MemoryStream(bundleBytes))
            using (var reader = new FileReader("corrupted_lz4.bundle", ms))
            {
                Assert.Throws<IOException>(() => new BundleFile(reader, decompressionCache: null, allowParallelDecompression: allowParallel));
            }

            AssertAssetsManagerSkipsMalformedFileCleanly("corrupted_lz4.bundle", bundleBytes);
        }

        [Theory]
        [InlineData(2048, false)] // sequential single-block path
        [InlineData(256, true)]   // parallel multi-block path (>= 4 blocks)
        public void UnityFs_TruncatedLz4BlockStream_ThrowsEndOfStream(int splitBlockSize, bool allowParallel)
        {
            var payload = CreateCompressiblePayload(2048, seed: 23);
            var validBundle = BuildUnityFsV6Bundle(
                new[] { ("CAB-trunc-lz4/data.bin", payload, 4u) },
                CompressionType.Lz4,
                CompressionType.Lz4,
                blocksInfoAtEnd: false,
                splitBlockSize: splitBlockSize);

            var truncated = validBundle.AsSpan(0, validBundle.Length - 10).ToArray();

            using (var ms = new MemoryStream(truncated))
            using (var reader = new FileReader("truncated_lz4.bundle", ms))
            {
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader, decompressionCache: null, allowParallelDecompression: allowParallel));
            }

            AssertAssetsManagerSkipsMalformedFileCleanly("truncated_lz4.bundle", truncated);
        }

        [Fact]
        public void UnityFs_TruncatedLzmaBlockStream_FailsCleanlyWithoutHanging()
        {
            // 1) LZMA block truncated before 5-byte properties header (compressedSize = 32, only 3 bytes in stream)
            var shortLzmaBlockInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize: 256u, compressedSize: 32u, flags: (StorageBlockFlags)CompressionType.Lzma) },
                new[] { (offset: 0L, size: 16L, flags: 4u, path: "CAB-trunc-lzma/short") });
            var shortLzmaBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)shortLzmaBlockInfo.Length,
                uncompressedBlocksInfoSize: (uint)shortLzmaBlockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(shortLzmaBlockInfo, new byte[] { 0x5D, 0x00, 0x00 }));

            using (var ms = new MemoryStream(shortLzmaBundle))
            using (var reader = new FileReader("truncated_lzma_props.bundle", ms))
            {
                var ex = Assert.ThrowsAny<Exception>(() => new BundleFile(reader));
                Assert.Contains("lzma", ex.Message, StringComparison.OrdinalIgnoreCase);
            }

            // 2) LZMA block declaring compressedSize < 5
            var tinyLzmaBlockInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize: 64u, compressedSize: 4u, flags: (StorageBlockFlags)CompressionType.Lzma) },
                new[] { (offset: 0L, size: 16L, flags: 4u, path: "CAB-trunc-lzma/tiny") });
            var tinyLzmaBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)tinyLzmaBlockInfo.Length,
                uncompressedBlocksInfoSize: (uint)tinyLzmaBlockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(tinyLzmaBlockInfo, new byte[4]));

            using (var ms = new MemoryStream(tinyLzmaBundle))
            using (var reader = new FileReader("tiny_lzma_block.bundle", ms))
            {
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }

            // 3) Real committed LZMA UnityFS fixture truncated mid-block (cut to 35% of total length) AND near-EOF (cut by 2 bytes)
            var lzmaFixtureBytes = File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lzma/fixture"));
            var midTruncatedLzma = lzmaFixtureBytes.AsSpan(0, lzmaFixtureBytes.Length * 35 / 100).ToArray();

            using (var ms = new MemoryStream(midTruncatedLzma))
            using (var reader = new FileReader("truncated_mid_lzma.bundle", ms))
            {
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }

            var nearEofTruncatedLzma = lzmaFixtureBytes.AsSpan(0, lzmaFixtureBytes.Length - 2).ToArray();
            using (var ms = new MemoryStream(nearEofTruncatedLzma))
            using (var reader = new FileReader("truncated_near_eof_lzma.bundle", ms))
            {
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }

            // 4) LZMA decoder handles lc=0, lp=0 properties cleanly without IndexOutOfRangeException
            var lc0Decoder = new SevenZip.Compression.LZMA.Decoder();
            lc0Decoder.SetDecoderProperties(new byte[] { 0x00, 0x00, 0x10, 0x00, 0x00 }); // lc=0, lp=0, pb=0, dict=4096
            using (var truncatedLc0In = new MemoryStream(new byte[] { 0x00, 0x00 }))
            using (var lc0Out = new MemoryStream())
            {
                Assert.Throws<EndOfStreamException>(() => lc0Decoder.Code(truncatedLc0In, lc0Out, 2, 16, null));
            }

            var tempDir = CreateTempDir("lzma_mid_trunc");
            try
            {
                var path = Path.Combine(tempDir, "truncated_mid_lzma.bundle");
                File.WriteAllBytes(path, midTruncatedLzma);

                using var am = new AssetsManager();
                var exception = Record.Exception(() => am.LoadFiles(path));
                Assert.Null(exception);
                Assert.Empty(am.assetsFileList);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void UnityFs_TruncatedZstdBlockStream_ThrowsEndOfStreamOrIOException()
        {
            const int customZstdId = 5;
            var payload = CreateCompressiblePayload(2048, seed: 31);
            var compressed = CompressZstd(payload);
            Assert.True(compressed.Length > 16);

            // 1) Stream truncated before declared compressedSize -> EndOfStreamException
            var validBlockInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize: (uint)payload.Length, compressedSize: (uint)compressed.Length, flags: (StorageBlockFlags)customZstdId) },
                new[] { (offset: 0L, size: (long)payload.Length, flags: 4u, path: "CAB-zstd-eof/data") });
            var truncatedStreamBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)validBlockInfo.Length,
                uncompressedBlocksInfoSize: (uint)validBlockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(validBlockInfo, compressed.AsSpan(0, compressed.Length - 8).ToArray()));

            using (var ms = new MemoryStream(truncatedStreamBundle))
            using (var reader = new FileReader("truncated_zstd_eof.bundle", ms))
            {
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }

            // 2) Truncated Zstd frame inside matching compressedSize -> IOException wrapping ZstdException
            var truncatedFrame = compressed.AsSpan(0, compressed.Length / 2).ToArray();
            var frameBlockInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize: (uint)payload.Length, compressedSize: (uint)truncatedFrame.Length, flags: (StorageBlockFlags)customZstdId) },
                new[] { (offset: 0L, size: (long)payload.Length, flags: 4u, path: "CAB-zstd-frame/data") });
            var truncatedFrameBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)frameBlockInfo.Length,
                uncompressedBlocksInfoSize: (uint)frameBlockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(frameBlockInfo, truncatedFrame));

            using (var ms = new MemoryStream(truncatedFrameBundle))
            using (var reader = new FileReader("truncated_zstd_frame.bundle", ms))
            {
                var ex = Assert.Throws<IOException>(() => new BundleFile(reader));
                Assert.Contains("Zstd", ex.Message, StringComparison.OrdinalIgnoreCase);
            }

            AssertAssetsManagerSkipsMalformedFileCleanly("truncated_zstd_frame.bundle", truncatedFrameBundle);
        }

        [Theory]
        [InlineData((ushort)CompressionType.Lzham)] // 4: unsupported LZHAM
        [InlineData((ushort)7)]                     // 7: undefined compression id
        [InlineData((ushort)0x3F)]                  // 63: all mask bits set
        public void UnityFs_InvalidCompressionFlags_ThrowsIOException(ushort unknownCompressionId)
        {
            var payload = CreateDeterministicPayload(128, seed: 17);

            // 1) Unknown compression flags on StorageBlock
            var blockInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize: (uint)payload.Length, compressedSize: (uint)payload.Length, flags: (StorageBlockFlags)unknownCompressionId) },
                new[] { (offset: 0L, size: (long)payload.Length, flags: 4u, path: "CAB-badflag/data") });
            var badBlockFlagsBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)blockInfo.Length,
                uncompressedBlocksInfoSize: (uint)blockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(blockInfo, payload));

            using (var ms = new MemoryStream(badBlockFlagsBundle))
            using (var reader = new FileReader("bad_block_flags.bundle", ms))
            {
                var ex = Assert.Throws<IOException>(() => new BundleFile(reader));
                Assert.Contains("Unsupported compression type", ex.Message, StringComparison.Ordinal);
            }

            // 2) Unknown compression flags on ArchiveFlags header blocks-info
            var badHeaderFlagsBundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)blockInfo.Length,
                uncompressedBlocksInfoSize: (uint)blockInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined | (ArchiveFlags)unknownCompressionId,
                trailingBytes: Concat(blockInfo, payload));

            using (var ms = new MemoryStream(badHeaderFlagsBundle))
            using (var reader = new FileReader("bad_header_flags.bundle", ms))
            {
                var ex = Assert.Throws<IOException>(() => new BundleFile(reader));
                Assert.Contains("Unsupported compression type", ex.Message, StringComparison.Ordinal);
            }

            AssertAssetsManagerSkipsMalformedFileCleanly("bad_block_flags.bundle", badBlockFlagsBundle);
        }

        [Theory]
        [InlineData(0L, 256L)]          // size > decompressed total (128)
        [InlineData(100L, 64L)]         // offset + size > decompressed total
        [InlineData(200L, 0L)]          // offset > decompressed total
        [InlineData(-8L, 16L)]          // negative offset
        [InlineData(0L, -16L)]          // negative size
        [InlineData(long.MaxValue, 8L)] // int64 overflow
        public void UnityFs_DirectoryNodeOutOfBounds_ThrowsInvalidDataException(long badOffset, long badSize)
        {
            var blockData = CreateDeterministicPayload(128, seed: 47);
            var blocksInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize: (uint)blockData.Length, compressedSize: (uint)blockData.Length, flags: (StorageBlockFlags)CompressionType.None) },
                new[] { (offset: badOffset, size: badSize, flags: 4u, path: "CAB-oob/node.assets") });

            var bundle = BuildUnityFsV6RawHeader(
                declaredTotalSize: 0,
                compressedBlocksInfoSize: (uint)blocksInfo.Length,
                uncompressedBlocksInfoSize: (uint)blocksInfo.Length,
                flags: ArchiveFlags.BlocksAndDirectoryInfoCombined,
                trailingBytes: Concat(blocksInfo, blockData));

            using var ms = new MemoryStream(bundle);
            using var reader = new FileReader("node_oob.bundle", ms);
            Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
        }

        // =========================================================================
        // B. SerializedFile & TypeTree corruption & truncation
        // =========================================================================

        [Fact]
        public void SerializedFile_TruncatedHeadersFormat22And23_FailCleanly()
        {
            // 1) Format 22 cut at 16 bytes (before endianness & large-file header fields)
            var validV22 = SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "sample", "text") }, out _);
            var cutV22At16 = validV22.AsSpan(0, 16).ToArray();
            using (var ms = new MemoryStream(cutV22At16))
            using (var reader = new FileReader("trunc_v22_16b.assets", ms))
            {
                Assert.Equal(FileType.ResourceFile, reader.FileType);
                Assert.Throws<EndOfStreamException>(() => new SerializedFile(reader, new AssetsManager()));
            }

            // 2) Format 23 cut mid-header at 32 bytes (inside 48-byte large header)
            var validV23 = BuildFormat23SerializedFile(embedTypeTree: true, typeTreeBlock: BuildFormat23TextAssetTthmBlock());
            var cutV23At32 = validV23.AsSpan(0, 32).ToArray();
            using (var ms = new MemoryStream(cutV23At32))
            using (var reader = new FileReader("trunc_v23_32b.assets", ms))
            {
                Assert.Equal(FileType.ResourceFile, reader.FileType);
                Assert.Throws<EndOfStreamException>(() => new SerializedFile(reader, new AssetsManager()));
            }

            // 3a) Format 23 with full 48-byte header declaring fileSize/dataOffset = actual length (60) while original metadataSize overlaps dataOffset
            var cutV23OverlapMeta = validV23.AsSpan(0, 60).ToArray();
            BinaryPrimitives.WriteInt64BigEndian(cutV23OverlapMeta.AsSpan(24, 8), cutV23OverlapMeta.Length);
            BinaryPrimitives.WriteInt64BigEndian(cutV23OverlapMeta.AsSpan(32, 8), cutV23OverlapMeta.Length);
            using (var ms = new MemoryStream(cutV23OverlapMeta))
            using (var reader = new FileReader("trunc_v23_meta_overlap.assets", ms))
            {
                Assert.Equal(FileType.AssetsFile, reader.FileType);
                Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
            }

            // 3b) Format 23 with consistent metadataSize (48 + 12 == dataOffset == 60) still cut mid-metadata
            var cutV23MidMeta = (byte[])cutV23OverlapMeta.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(cutV23MidMeta.AsSpan(20, 4), (uint)(cutV23MidMeta.Length - 48));
            using (var ms = new MemoryStream(cutV23MidMeta))
            using (var reader = new FileReader("trunc_v23_meta.assets", ms))
            {
                Assert.Equal(FileType.AssetsFile, reader.FileType);
                Assert.Throws<EndOfStreamException>(() => new SerializedFile(reader, new AssetsManager()));
            }

            AssertAssetsManagerSkipsMalformedFileCleanly("trunc_v23_meta_overlap.assets", cutV23OverlapMeta);
            AssertAssetsManagerSkipsMalformedFileCleanly("trunc_v23_meta.assets", cutV23MidMeta);
        }

        [Theory]
        [InlineData(15u)]
        [InlineData(16u)]
        [InlineData(22u)]
        public void SerializedFile_ObjectTableMustFitDeclaredMetadataIncludingEntryAlignment(uint version)
        {
            byte[] bytes = version == 22
                ? SyntheticSerializedFile.BuildTextAssets([(1, "First", "a"), (2, "Second", "b")], out _)
                : BuildFormat15Or16TextAssets(version);
            using var manager = new AssetsManager();
            using (var valid = new FileReader("complete.assets", new MemoryStream(bytes)))
            {
                var file = new SerializedFile(valid, manager);
                Assert.Equal(2, file.m_Objects.Count);
            }

            // Leave all physical bytes intact and declare the metadata to end one byte before the last entry ends.
            int metadataSizeOffset = version == 22 ? 20 : 0;
            uint bytesAfterTable = version == 22 ? 13u : 9u;
            var sizeField = bytes.AsSpan(metadataSizeOffset, sizeof(uint));
            BinaryPrimitives.WriteUInt32BigEndian(sizeField, BinaryPrimitives.ReadUInt32BigEndian(sizeField) - bytesAfterTable - 1);

            using var invalid = new FileReader("short-metadata.assets", new MemoryStream(bytes));
            var error = Assert.Throws<InvalidDataException>(() => new SerializedFile(invalid, manager));
            Assert.Contains("Invalid object count 2", error.Message);
        }

        [Fact]
        public void SerializedFile_InvalidDataOffsetPastEof_IsGuardedAtProbeAndObjectRead()
        {
            var bytes = SyntheticSerializedFile.BuildTextAssets(new[] { (10L, "Note", "hello") }, out _);

            // Corrupt Format 22 64-bit m_DataOffset (header offset 32..39) to point past EOF
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), bytes.Length + 4096L);

            using (var ms = new MemoryStream(bytes))
            using (var reader = new FileReader("invalid_data_offset.assets", ms))
            {
                // Header probe rejects dataOffset > actualFileSize so AssetsManager will not misclassify it
                Assert.Equal(FileType.ResourceFile, reader.FileType);

                // Direct SerializedFile construction now also rejects out-of-bounds m_DataOffset immediately
                Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
            }

            // Negative m_DataOffset is also rejected immediately
            var negativeOffsetBytes = SyntheticSerializedFile.BuildTextAssets(new[] { (11L, "Neg", "hello") }, out _);
            BinaryPrimitives.WriteInt64BigEndian(negativeOffsetBytes.AsSpan(32, 8), -64L);
            using (var ms = new MemoryStream(negativeOffsetBytes))
            using (var reader = new FileReader("negative_data_offset.assets", ms))
            {
                Assert.Equal(FileType.ResourceFile, reader.FileType);
                Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
            }

            AssertAssetsManagerSkipsMalformedFileCleanly("invalid_data_offset.assets", bytes);
        }

        [Fact]
        public void SerializedFile_ObjectRangeExceedingEof_RecoversHealthySiblingAndIsolatesCorruptObject()
        {
            // Build a valid Format 22 SerializedFile with two TextAssets, then corrupt the second object's byteStart/byteSize
            var sfBytes = BuildFormat22TwoTextAssetsWithCorruptSecondObjectRange(
                healthyPathId: 101,
                healthyName: "HealthyNote",
                healthyScript: "intact content",
                corruptPathId: 102);

            using (var ms = new MemoryStream(sfBytes))
            using (var reader = new FileReader("oob_object.assets", ms))
            {
                Assert.Equal(FileType.AssetsFile, reader.FileType);
                var sf = new SerializedFile(reader, new AssetsManager());
                Assert.Equal(2, sf.m_Objects.Count);

                var healthyInfo = sf.m_Objects[0];
                var healthyObj = Assert.IsType<TextAsset>(AssetsManager.CreateObjectFromReader(new ObjectReader(sf.reader, sf, healthyInfo)));
                Assert.Equal("HealthyNote", healthyObj.m_Name);
                Assert.Equal("intact content", Encoding.UTF8.GetString(healthyObj.m_Script));

                var corruptInfo = sf.m_Objects[1];
                Assert.True(corruptInfo.byteStart + corruptInfo.byteSize > sfBytes.Length);
                Assert.Throws<EndOfStreamException>(() => AssetsManager.CreateObjectFromReader(new ObjectReader(sf.reader, sf, corruptInfo)));

                // ObjectReader.ReadBytes must guard against stream EOF before allocating a full corrupt byteSize array
                var rawReader = new ObjectReader(sf.reader, sf, corruptInfo);
                rawReader.Reset();
                Assert.Throws<EndOfStreamException>(() => rawReader.ReadBytes((int)corruptInfo.byteSize));
            }

            // AssetsManager eager & lazy modes must both recover HealthyNote cleanly without crashing
            var tempDir = CreateTempDir("oob_obj_am");
            try
            {
                var path = Path.Combine(tempDir, "oob_object.assets");
                File.WriteAllBytes(path, sfBytes);

                using (var eager = new AssetsManager { LazyLoading = false })
                {
                    eager.LoadFiles(path);
                    var text = Assert.Single(eager.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>());
                    Assert.Equal("HealthyNote", text.m_Name);
                    Assert.Equal("intact content", Encoding.UTF8.GetString(text.m_Script));
                }

                using (var lazy = new AssetsManager { LazyLoading = true })
                {
                    lazy.LoadFiles(path);
                    var handles = lazy.ProjectIndex.GetHandles().ToList();
                    Assert.Equal(2, handles.Count);

                    var healthyHandle = Assert.Single(handles, h => h.PathID == 101);
                    var resolvedHealthy = Assert.IsType<TextAsset>(lazy.ResolveHandle(healthyHandle));
                    Assert.Equal("intact content", Encoding.UTF8.GetString(resolvedHealthy.m_Script));

                    var corruptHandle = Assert.Single(handles, h => h.PathID == 102);
                    Assert.Null(lazy.ResolveHandle(corruptHandle));
                }
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(1)]
        [InlineData(999)]
        public void SerializedFile_InvalidTypeIndexInObjectTable_ThrowsInvalidDataException(int badTypeIndex)
        {
            var bytes = BuildFormat22WithSingleObjectTypeIndex(badTypeIndex);

            using (var ms = new MemoryStream(bytes))
            using (var reader = new FileReader("bad_type_index.assets", ms))
            {
                Assert.Equal(FileType.AssetsFile, reader.FileType);
                var ex = Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("references type index", ex.Message, StringComparison.Ordinal);
            }

            AssertAssetsManagerSkipsMalformedFileCleanly("bad_type_index.assets", bytes);
        }

        [Fact]
        public void SerializedFile_TruncatedInlineTypeTreeNodes_ThrowsInvalidDataException()
        {
            // 1) Declaring 5000 inline TypeTree nodes inside a tiny (~110-byte) Format 22 file
            var hugeNodeCountBytes = BuildFormat22InlineTypeTreeFile(declaredNodeCount: 5000, declaredStringBufferSize: 16, rawTypeTreeTail: new byte[16]);
            using (var ms = new MemoryStream(hugeNodeCountBytes))
            using (var reader = new FileReader("tt_5000_nodes.assets", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("TypeTree node count 5000", ex.Message, StringComparison.Ordinal);
            }

            // 2) Declaring 1 node with an out-of-range stringBufferSize (100000 bytes in small file)
            var hugeStringBufBytes = BuildFormat22InlineTypeTreeFile(declaredNodeCount: 0, declaredStringBufferSize: 100000, rawTypeTreeTail: new byte[16]);
            using (var ms = new MemoryStream(hugeStringBufBytes))
            using (var reader = new FileReader("tt_huge_strbuf.assets", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("TypeTree string buffer byte count", ex.Message, StringComparison.Ordinal);
            }

            // 3) Valid 1-node inline TypeTree whose m_TypeStrOffset points past string buffer end
            var badOffsetTail = new byte[32 + 8]; // 1 node (32 bytes with refTypeHash) + 8-byte string buffer
            BinaryPrimitives.WriteUInt32LittleEndian(badOffsetTail.AsSpan(4, 4), 4096u); // invalid m_TypeStrOffset
            var badStringOffsetBytes = BuildFormat22InlineTypeTreeFile(declaredNodeCount: 1, declaredStringBufferSize: 8, rawTypeTreeTail: badOffsetTail);
            using (var ms = new MemoryStream(badStringOffsetBytes))
            using (var reader = new FileReader("tt_bad_stroffset.assets", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("Invalid TypeTree string offset", ex.Message, StringComparison.Ordinal);
            }

            AssertAssetsManagerSkipsMalformedFileCleanly("tt_5000_nodes.assets", hugeNodeCountBytes);
        }

        [Fact]
        public void SerializedFile_Format23TthmCorruption_ThrowsInvalidDataException()
        {
            var validBlock = BuildFormat23TextAssetTthmBlock();

            // 1) Truncated tthm payload: blockSize declared > remaining file bytes
            var truncatedPayloadFile = BuildFormat23SerializedFile(embedTypeTree: true, typeTreeBlock: validBlock, overrideDeclaredBlockSize: (uint)(validBlock.Length + 5000));
            using (var ms = new MemoryStream(truncatedPayloadFile))
            using (var reader = new FileReader("tthm_truncated.assets", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("Invalid TypeTree data block size", ex.Message, StringComparison.Ordinal);
            }

            // 2) Truncated tthm payload smaller than 16-byte header (8 bytes)
            var shortBlockFile = BuildFormat23SerializedFile(embedTypeTree: true, typeTreeBlock: validBlock.AsSpan(0, 8).ToArray());
            using (var ms = new MemoryStream(shortBlockFile))
            using (var reader = new FileReader("tthm_short_hdr.assets", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("Invalid TypeTree data block size", ex.Message, StringComparison.Ordinal);
            }

            // 3) Bad magic
            var badMagic = (byte[])validBlock.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badMagic.AsSpan(0, 4), 0xDEADBEEFu);
            var badMagicFile = BuildFormat23SerializedFile(embedTypeTree: true, typeTreeBlock: badMagic);
            using (var ms = new MemoryStream(badMagicFile))
            using (var reader = new FileReader("tthm_bad_magic.assets", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("expected 'tthm' header", ex.Message, StringComparison.Ordinal);
            }

            // 4) Unsupported version (e.g. version 99)
            var badVersion = (byte[])validBlock.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badVersion.AsSpan(4, 4), 99u);
            var badVersionFile = BuildFormat23SerializedFile(embedTypeTree: true, typeTreeBlock: badVersion);
            using (var ms = new MemoryStream(badVersionFile))
            using (var reader = new FileReader("tthm_bad_version.assets", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("Unsupported TypeTree data version 99", ex.Message, StringComparison.Ordinal);
            }

            // 5) Truncated string buffer: header claims original stringBufferSize, but block is cut short by 10 bytes
            var truncatedStrings = validBlock.AsSpan(0, validBlock.Length - 10).ToArray();
            var truncatedStringsFile = BuildFormat23SerializedFile(embedTypeTree: true, typeTreeBlock: truncatedStrings);
            using (var ms = new MemoryStream(truncatedStringsFile))
            using (var reader = new FileReader("tthm_trunc_strings.assets", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("do not fill", ex.Message, StringComparison.Ordinal);
            }

            // 6) Truncated string buffer with matching blockSize where a node string offset points out of bounds
            var badStrOffsetBlock = (byte[])validBlock.Clone();
            // First node starts at offset 16; m_TypeStrOffset is at node + 4 => offset 20
            BinaryPrimitives.WriteUInt32LittleEndian(badStrOffsetBlock.AsSpan(20, 4), 65535u);
            var badStrOffsetFile = BuildFormat23SerializedFile(embedTypeTree: true, typeTreeBlock: badStrOffsetBlock);
            using (var ms = new MemoryStream(badStrOffsetFile))
            using (var reader = new FileReader("tthm_bad_stroffset.assets", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, new AssetsManager()));
                Assert.Contains("Invalid TypeTree string offset", ex.Message, StringComparison.Ordinal);
            }

            // 7) Corrupted tthm entry inside an external typetrees.bin archive
            var hashHex = Convert.ToHexString(DefaultTypeTreeHash).ToLowerInvariant();
            var corruptArchiveBytes = BuildUnityFsV6Bundle(
                new[] { (hashHex, truncatedStrings, 0u) },
                CompressionType.None,
                CompressionType.None,
                blocksInfoAtEnd: false,
                splitBlockSize: 4096);
            using (var ms = new MemoryStream(corruptArchiveBytes))
            using (var reader = new FileReader("corrupt_typetrees.bin", ms))
            using (var bundle = new BundleFile(reader))
            {
                Assert.True(TypeTreeStore.IsTypeTreeArchive(bundle));
                var store = new TypeTreeStore();
                Assert.Throws<InvalidDataException>(() => store.AddArchive(bundle, "corrupt_typetrees.bin"));
            }

            AssertAssetsManagerSkipsMalformedFileCleanly("tthm_bad_magic.assets", badMagicFile);
        }

        [Fact]
        public void SerializedFile_Format23MissingExternalTypeTreeArchive_OpensCleanlyWithExternalCount()
        {
            var extractedBytes = BuildFormat23SerializedFile(embedTypeTree: true, typeTreeBlock: Array.Empty<byte>());

            using (var ms = new MemoryStream(extractedBytes))
            using (var reader = new FileReader("extracted_no_archive.assets", ms))
            {
                var sf = new SerializedFile(reader, new AssetsManager());
                Assert.Equal(SerializedFileFormatVersion.ExtractableTypeTree, sf.header.m_Version);
                Assert.Equal(1, sf.ExternalTypeTreeCount);
                var type = Assert.Single(sf.m_Types);
                Assert.Null(type.m_Type);
                Assert.Equal(DefaultTypeTreeHash, type.m_TypeTreeHash);
            }

            // Load via AssetsManager & CLI without typetrees.bin: must not crash and built-in TextAsset still reads/exports
            var tempDir = CreateTempDir("f23_missing_ttbin");
            try
            {
                var assetsPath = Path.Combine(tempDir, "extracted.assets");
                var outDir = Path.Combine(tempDir, "out");
                var reportPath = Path.Combine(tempDir, "report.json");
                File.WriteAllBytes(assetsPath, extractedBytes);

                using (var am = new AssetsManager())
                {
                    am.LoadFiles(assetsPath);
                    var sf = Assert.Single(am.assetsFileList);
                    Assert.Equal(1, sf.ExternalTypeTreeCount);
                    var text = Assert.Single(sf.Objects.OfType<TextAsset>());
                    Assert.Equal("hello", text.m_Name);
                    Assert.Equal("abc", Encoding.UTF8.GetString(text.m_Script));
                }

                var (exit, _, stderr) = RunCli("export", assetsPath, "--output", outDir, "--type", "TextAsset", "--report", reportPath);
                Assert.True(exit == CliRunner.ExitSuccess, stderr);
                Assert.Equal("abc", File.ReadAllText(Path.Combine(outDir, "TextAsset", "hello.txt")));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // =========================================================================
        // C. External streamed resources (.resS & .resource) missing or truncated
        // =========================================================================

        [Fact]
        public void Texture2D_MissingResSSidecar_ReadsMetadataAndFailsDecodeAndExportCleanly()
        {
            var tempDir = CreateTempDir("tex_missing_ress");
            try
            {
                const string missingSidecar = "missing_textures.resS";
                var sfBytes = BuildFormat22StreamedTexture2DFile(
                    pathId: 201,
                    textureName: "StreamedAlbedo",
                    width: 4,
                    height: 4,
                    format: TextureFormat.RGBA32,
                    streamOffset: 0,
                    streamSize: 64,
                    streamPath: missingSidecar);

                var assetsPath = Path.Combine(tempDir, "tex_missing.assets");
                File.WriteAllBytes(assetsPath, sfBytes);

                using (var am = new AssetsManager())
                {
                    am.LoadFiles(assetsPath);
                    var sf = Assert.Single(am.assetsFileList);
                    var tex = Assert.Single(sf.Objects.OfType<Texture2D>());

                    // Metadata must be completely intact
                    Assert.Equal("StreamedAlbedo", tex.m_Name);
                    Assert.Equal(4, tex.m_Width);
                    Assert.Equal(4, tex.m_Height);
                    Assert.Equal(TextureFormat.RGBA32, tex.m_TextureFormat);
                    Assert.NotNull(tex.m_StreamData);
                    Assert.Equal(missingSidecar, tex.m_StreamData!.path);
                    Assert.Equal(64u, tex.m_StreamData.size);

                    // Direct resource read fails with FileNotFoundException
                    Assert.Throws<FileNotFoundException>(() => tex.image_data.GetData());

                    // Converter and image helpers fail cleanly (false / null) without crashing or returning garbage
                    var converter = new Texture2DConverter(tex);
                    Assert.False(converter.DecodeTexture2D(new byte[4 * 4 * 4]));
                    Assert.Null(tex.ConvertToImage(flip: true));
                    Assert.Null(tex.ConvertToStream(ImageFormat.Png, flip: true));
                }

                // CLI export must finish cleanly, skip the missing streamed texture, and record MissingStreamedResource
                var outDir = Path.Combine(tempDir, "out");
                var reportPath = Path.Combine(tempDir, "report.json");
                var (exit, _, _) = RunCli("export", assetsPath, "--output", outDir, "--type", "Texture2D", "--report", reportPath);

                Assert.Equal(CliRunner.ExitSuccess, exit);
                Assert.True(File.Exists(reportPath));
                using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
                var root = doc.RootElement;
                Assert.Equal(0, root.GetProperty("exportedCount").GetInt32());
                Assert.Equal(1, root.GetProperty("skippedCount").GetInt32());
                Assert.Equal(0, root.GetProperty("failedCount").GetInt32());
                var missingDeps = root.GetProperty("missingDependencies").EnumerateArray().Select(e => e.GetString()).ToList();
                Assert.Contains(missingSidecar, missingDeps);
                var diag = Assert.Single(root.GetProperty("diagnostics").EnumerateArray().ToList());
                Assert.Equal("MissingStreamedResource", diag.GetProperty("code").GetString());
                Assert.Equal("Skipped", diag.GetProperty("outcome").GetString());
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void Texture2D_TruncatedResSSidecar_ReadsMetadataAndFailsDecodeAndExportCleanly()
        {
            var tempDir = CreateTempDir("tex_trunc_ress");
            try
            {
                const string sidecarName = "truncated_textures.resS";
                var sfBytes = BuildFormat22StreamedTexture2DFile(
                    pathId: 202,
                    textureName: "TruncatedAlbedo",
                    width: 4,
                    height: 4,
                    format: TextureFormat.RGBA32,
                    streamOffset: 16,
                    streamSize: 64,
                    streamPath: sidecarName);

                var assetsPath = Path.Combine(tempDir, "tex_trunc.assets");
                var sidecarPath = Path.Combine(tempDir, sidecarName);
                File.WriteAllBytes(assetsPath, sfBytes);
                // Required end is offset(16) + size(64) = 80 bytes; write only 32 bytes
                File.WriteAllBytes(sidecarPath, CreateDeterministicPayload(32, seed: 5));

                using (var am = new AssetsManager())
                {
                    am.LoadFiles(assetsPath);
                    var sf = Assert.Single(am.assetsFileList);
                    var tex = Assert.Single(sf.Objects.OfType<Texture2D>());

                    Assert.Equal("TruncatedAlbedo", tex.m_Name);
                    Assert.Equal(4, tex.m_Width);
                    Assert.Equal(4, tex.m_Height);
                    Assert.Equal(TextureFormat.RGBA32, tex.m_TextureFormat);

                    // Direct read rejects truncated sidecar with EndOfStreamException
                    Assert.Throws<EndOfStreamException>(() => tex.image_data.GetData());
                    Assert.Throws<EndOfStreamException>(() => tex.image_data.GetData(new byte[64]));

                    // Decode & image conversion fail cleanly without returning garbage
                    var converter = new Texture2DConverter(tex);
                    Assert.False(converter.DecodeTexture2D(new byte[4 * 4 * 4]));
                    Assert.Null(tex.ConvertToImage(flip: true));
                }

                // CLI export finishes cleanly and skips the truncated texture
                var outDir = Path.Combine(tempDir, "out");
                var reportPath = Path.Combine(tempDir, "report.json");
                var (exit, _, _) = RunCli("export", assetsPath, "--output", outDir, "--type", "Texture2D", "--report", reportPath);

                Assert.Equal(CliRunner.ExitSuccess, exit);
                using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
                var root = doc.RootElement;
                Assert.Equal(0, root.GetProperty("exportedCount").GetInt32());
                Assert.Equal(1, root.GetProperty("skippedCount").GetInt32());
                Assert.Equal(0, root.GetProperty("failedCount").GetInt32());
                Assert.False(Directory.Exists(Path.Combine(outDir, "Texture2D")));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void AudioClip_MissingResourceSidecar_ReadsMetadataAndFailsRetrievalAndExportCleanly()
        {
            var tempDir = CreateTempDir("audio_missing_res");
            try
            {
                const string missingResource = "missing_audio.resource";
                var sfBytes = BuildFormat22StreamedAudioClipFile(
                    pathId: 301,
                    clipName: "MissingSfx",
                    channels: 1,
                    frequency: 44100,
                    bitsPerSample: 16,
                    lengthSeconds: 0.5f,
                    compressionFormat: AudioCompressionFormat.PCM,
                    resourcePath: missingResource,
                    resourceOffset: 0,
                    resourceSize: 128);

                var assetsPath = Path.Combine(tempDir, "audio_missing.assets");
                File.WriteAllBytes(assetsPath, sfBytes);

                using (var am = new AssetsManager())
                {
                    am.LoadFiles(assetsPath);
                    var sf = Assert.Single(am.assetsFileList);
                    var clip = Assert.Single(sf.Objects.OfType<AudioClip>());

                    // Metadata reads cleanly
                    Assert.Equal("MissingSfx", clip.m_Name);
                    Assert.Equal(1, clip.m_Channels);
                    Assert.Equal(44100, clip.m_Frequency);
                    Assert.Equal(AudioCompressionFormat.PCM, clip.m_CompressionFormat);
                    Assert.Equal(missingResource, clip.m_Source);
                    Assert.Equal(128L, clip.m_Size);

                    // Direct retrieval and WAV conversion fail cleanly with FileNotFoundException
                    Assert.Throws<FileNotFoundException>(() => clip.m_AudioData.GetData());
                    var converter = new AudioClipConverter(clip);
                    Assert.True(converter.IsSupport);
                    Assert.Throws<FileNotFoundException>(() => converter.ConvertToWav());
                }

                // CLI export catches the missing sidecar cleanly and records MissingStreamedResource (matching Texture2D)
                var outDir = Path.Combine(tempDir, "out");
                var reportPath = Path.Combine(tempDir, "report.json");
                var (exit, _, _) = RunCli("export", assetsPath, "--output", outDir, "--type", "AudioClip", "--report", reportPath);

                Assert.Equal(CliRunner.ExitSuccess, exit);
                using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
                var root = doc.RootElement;
                Assert.Equal(0, root.GetProperty("exportedCount").GetInt32());
                Assert.Equal(1, root.GetProperty("skippedCount").GetInt32());
                Assert.Equal(0, root.GetProperty("failedCount").GetInt32());
                var missingDeps = root.GetProperty("missingDependencies").EnumerateArray().Select(e => e.GetString()).ToList();
                Assert.Contains(missingResource, missingDeps);
                var diag = Assert.Single(root.GetProperty("diagnostics").EnumerateArray());
                Assert.Equal("MissingStreamedResource", diag.GetProperty("code").GetString());
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void AudioClip_TruncatedResourceSidecar_ReadsMetadataAndFailsDecodeAndExportCleanly()
        {
            var tempDir = CreateTempDir("audio_trunc_res");
            try
            {
                // 1) Sidecar file shorter than declared offset + size
                const string truncatedSidecar = "truncated_audio.resource";
                var sfBytes = BuildFormat22StreamedAudioClipFile(
                    pathId: 302,
                    clipName: "TruncatedSfx",
                    channels: 2,
                    frequency: 48000,
                    bitsPerSample: 16,
                    lengthSeconds: 1.0f,
                    compressionFormat: AudioCompressionFormat.PCM,
                    resourcePath: truncatedSidecar,
                    resourceOffset: 32,
                    resourceSize: 256);

                var assetsPath = Path.Combine(tempDir, "audio_trunc.assets");
                File.WriteAllBytes(assetsPath, sfBytes);
                File.WriteAllBytes(Path.Combine(tempDir, truncatedSidecar), CreateDeterministicPayload(64, seed: 11));

                using (var am = new AssetsManager())
                {
                    am.LoadFiles(assetsPath);
                    var clip = Assert.Single(am.assetsFileList.SelectMany(f => f.Objects).OfType<AudioClip>());
                    Assert.Equal("TruncatedSfx", clip.m_Name);
                    Assert.Equal(2, clip.m_Channels);
                    Assert.Equal(48000, clip.m_Frequency);

                    Assert.Throws<EndOfStreamException>(() => clip.m_AudioData.GetData());
                    Assert.Throws<EndOfStreamException>(() => new AudioClipConverter(clip).ConvertToWav());
                }

                var outDir = Path.Combine(tempDir, "out");
                var reportPath = Path.Combine(tempDir, "report.json");
                var (exit, _, _) = RunCli("export", assetsPath, "--output", outDir, "--type", "AudioClip", "--report", reportPath);
                Assert.Equal(CliRunner.ExitSuccess, exit);
                using (var doc = JsonDocument.Parse(File.ReadAllText(reportPath)))
                {
                    var root = doc.RootElement;
                    Assert.Equal(0, root.GetProperty("exportedCount").GetInt32());
                    Assert.Equal(1, root.GetProperty("skippedCount").GetInt32());
                    Assert.Equal(0, root.GetProperty("failedCount").GetInt32());
                    var missingDeps = root.GetProperty("missingDependencies").EnumerateArray().Select(e => e.GetString()).ToList();
                    Assert.Contains(truncatedSidecar, missingDeps);
                    var diag = Assert.Single(root.GetProperty("diagnostics").EnumerateArray());
                    Assert.Equal("MissingStreamedResource", diag.GetProperty("code").GetString());
                }

                // 2) Exact-length sidecar containing a truncated FSB5 header -> ConvertToWav returns null cleanly
                const string truncatedFsbName = "truncated_fsb5.resource";
                var truncatedFsbBytes = Encoding.ASCII.GetBytes("FSB5").Concat(new byte[16]).ToArray();
                var sfFsbBytes = BuildFormat22StreamedAudioClipFile(
                    pathId: 303,
                    clipName: "TruncatedFsb",
                    channels: 1,
                    frequency: 44100,
                    bitsPerSample: 16,
                    lengthSeconds: 0.1f,
                    compressionFormat: AudioCompressionFormat.PCM,
                    resourcePath: truncatedFsbName,
                    resourceOffset: 0,
                    resourceSize: truncatedFsbBytes.Length);

                var fsbAssetsPath = Path.Combine(tempDir, "audio_trunc_fsb.assets");
                File.WriteAllBytes(fsbAssetsPath, sfFsbBytes);
                File.WriteAllBytes(Path.Combine(tempDir, truncatedFsbName), truncatedFsbBytes);

                using (var am = new AssetsManager())
                {
                    am.LoadFiles(fsbAssetsPath);
                    var clip = Assert.Single(am.assetsFileList.SelectMany(f => f.Objects).OfType<AudioClip>());
                    Assert.Equal(truncatedFsbBytes, clip.m_AudioData.GetData());
                    Assert.Null(new AudioClipConverter(clip).ConvertToWav());
                }
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // =========================================================================
        // D. Multi-bundle, ZIP/APK & UnityArchive truncation
        // =========================================================================

        [Fact]
        public void MultiBundle_ValidFirstSegmentWithTruncatedSecondSegment_RecoversFirstSegmentCleanly()
        {
            var tempDir = CreateTempDir("multibundle_trunc");
            try
            {
                var segment1 = BuildValidTextBundle("CAB-seg1/data.assets", "SegmentOne", "first segment survived", CompressionType.Lz4, CompressionType.Lz4);
                var segment2Full = BuildValidTextBundle("CAB-seg2/data.assets", "SegmentTwo", "second segment content", CompressionType.Lz4, CompressionType.Lz4);

                // 1) Segment 2 truncated mid-header (12 bytes)
                var truncHeaderCombined = Concat(segment1, segment2Full.AsSpan(0, 12).ToArray());
                var path1 = Path.Combine(tempDir, "multi_seg2_trunc_hdr.bundle");
                File.WriteAllBytes(path1, truncHeaderCombined);

                using (var am = new AssetsManager())
                {
                    am.LoadFiles(path1);
                    var text = Assert.Single(am.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>());
                    Assert.Equal("SegmentOne", text.m_Name);
                    Assert.Equal("first segment survived", Encoding.UTF8.GetString(text.m_Script));
                }

                // 2) Segment 2 truncated mid-block while preserving original declared header size (> remaining bytes)
                var truncBlockCombined = Concat(segment1, segment2Full.AsSpan(0, segment2Full.Length - 16).ToArray());
                var path2 = Path.Combine(tempDir, "multi_seg2_trunc_blk.bundle");
                File.WriteAllBytes(path2, truncBlockCombined);

                using (var am = new AssetsManager())
                {
                    am.LoadFiles(path2);
                    var text = Assert.Single(am.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>());
                    Assert.Equal("SegmentOne", text.m_Name);
                    Assert.Equal("first segment survived", Encoding.UTF8.GetString(text.m_Script));
                }

                // 3) Segment 2 truncated mid-block with its declared header size patched to match truncated slice length
                //    so FindFollowingSegments discovers Segment 2 and LoadBundleFile isolates the EndOfStreamException
                var seg2PatchedTrunc = segment2Full.AsSpan(0, segment2Full.Length - 12).ToArray();
                int seg2SizeOffset = FindUnityFsSizeFieldOffset(seg2PatchedTrunc);
                BinaryPrimitives.WriteInt64BigEndian(seg2PatchedTrunc.AsSpan(seg2SizeOffset, 8), seg2PatchedTrunc.Length);
                var patchedCombined = Concat(segment1, seg2PatchedTrunc);
                var path3 = Path.Combine(tempDir, "multi_seg2_patched_trunc.bundle");
                File.WriteAllBytes(path3, patchedCombined);

                using (var am = new AssetsManager())
                {
                    am.LoadFiles(path3);
                    var text = Assert.Single(am.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>());
                    Assert.Equal("SegmentOne", text.m_Name);
                    Assert.Equal("first segment survived", Encoding.UTF8.GetString(text.m_Script));
                }
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void ZipAndApk_TruncatedOrCorruptedCentralDirectoryAndEntries_HandledCleanly()
        {
            var tempDir = CreateTempDir("zip_apk_corrupt");
            try
            {
                var validBundle = BuildValidTextBundle("CAB-apk-ok/data.assets", "ApkSurvivor", "valid apk entry", CompressionType.Lz4, CompressionType.Lz4);

                // 1) Truncated ZIP/APK missing End-of-Central-Directory record
                var validZipBytes = BuildZipBytes(new[]
                {
                    ("assets/bin/Data/CAB-apk-ok", validBundle, CompressionLevel.NoCompression)
                });
                var truncatedZip = validZipBytes.AsSpan(0, validZipBytes.Length / 2).ToArray();
                Assert.Null(ZipStoredEntryIndex.TryCreate(new MemoryStream(truncatedZip)));

                var truncZipPath = Path.Combine(tempDir, "truncated.apk");
                File.WriteAllBytes(truncZipPath, truncatedZip);
                using (var am = new AssetsManager())
                {
                    var ex = Record.Exception(() => am.LoadFiles(truncZipPath));
                    Assert.Null(ex);
                    Assert.Empty(am.assetsFileList);
                }

                // 2) Corrupted central directory header signature (flip "PK\x01\x02" bytes)
                var corruptedCd = (byte[])validZipBytes.Clone();
                int cdSigIndex = FindSequence(corruptedCd, new byte[] { 0x50, 0x4B, 0x01, 0x02 });
                Assert.True(cdSigIndex >= 0);
                corruptedCd[cdSigIndex] = 0x00;
                Assert.Null(ZipStoredEntryIndex.TryCreate(new MemoryStream(corruptedCd)));

                var badCdPath = Path.Combine(tempDir, "bad_cd.zip");
                File.WriteAllBytes(badCdPath, corruptedCd);
                using (var am = new AssetsManager())
                {
                    var ex = Record.Exception(() => am.LoadFiles(badCdPath));
                    Assert.Null(ex);
                    Assert.Empty(am.assetsFileList);
                }

                // 3) APK with valid stored bundle + corrupted deflated entry + truncated stored bundle entry
                var truncatedBundleEntry = validBundle.AsSpan(0, validBundle.Length - 14).ToArray();
                var mixedApkBytes = BuildZipBytes(new[]
                {
                    ("assets/bin/Data/CAB-apk-ok", validBundle, CompressionLevel.NoCompression),
                    ("assets/bin/Data/CAB-apk-deflate-corrupt", validBundle, CompressionLevel.Optimal),
                    ("assets/bin/Data/CAB-apk-trunc-bundle", truncatedBundleEntry, CompressionLevel.NoCompression)
                });

                // Corrupt the deflated entry's compressed stream bytes inside the ZIP local data region
                var deflateMarker = Encoding.UTF8.GetBytes("assets/bin/Data/CAB-apk-deflate-corrupt");
                int localDeflateNameIdx = FindSequence(mixedApkBytes, deflateMarker);
                Assert.True(localDeflateNameIdx > 0);
                int deflateDataStart = localDeflateNameIdx + deflateMarker.Length;
                for (int i = 0; i < 16 && deflateDataStart + i < mixedApkBytes.Length; i++)
                {
                    mixedApkBytes[deflateDataStart + i] ^= 0xA5;
                }

                var mixedApkPath = Path.Combine(tempDir, "mixed.apk");
                File.WriteAllBytes(mixedApkPath, mixedApkBytes);
                using (var am = new AssetsManager())
                {
                    var ex = Record.Exception(() => am.LoadFiles(mixedApkPath));
                    Assert.Null(ex);
                    var text = Assert.Single(am.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>());
                    Assert.Equal("ApkSurvivor", text.m_Name);
                    Assert.Equal("valid apk entry", Encoding.UTF8.GetString(text.m_Script));
                }
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void UnityArchive_TruncatedHeaderAndEntryTable_HandledCleanly()
        {
            // Cut right after "UnityArchive\0" (13 bytes, missing version/headerOffset)
            var cutMidHeader = Encoding.ASCII.GetBytes("UnityArchive\0");
            using (var ms = new MemoryStream(cutMidHeader))
            using (var reader = new FileReader("trunc_hdr.unity3d", ms))
            {
                Assert.Equal(FileType.BundleFile, reader.FileType);
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }
            AssertAssetsManagerSkipsMalformedFileCleanly("trunc_hdr.unity3d", cutMidHeader);

            // Truncated v6 header followed by short trailing bytes throws EndOfStreamException
            using var tableMs = new MemoryStream();
            tableMs.Write(Encoding.ASCII.GetBytes("UnityArchive\0"));
            WriteUInt32BE(tableMs, 6u);
            tableMs.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
            tableMs.Write(Encoding.ASCII.GetBytes("2019.4.40f1\0"));
            WriteInt32BE(tableMs, 100);
            tableMs.Write(new byte[] { 0x01, 0x02, 0x03, 0x04 });
            var truncV6Header = tableMs.ToArray();

            using (var ms = new MemoryStream(truncV6Header))
            using (var reader = new FileReader("trunc_v6.unity3d", ms))
            {
                Assert.Equal(FileType.BundleFile, reader.FileType);
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }
            AssertAssetsManagerSkipsMalformedFileCleanly("trunc_v6.unity3d", truncV6Header);

            // Truncated v5 headerOffset (only 4 high zero bytes present)
            using var v5TruncOffsetMs = new MemoryStream();
            v5TruncOffsetMs.Write(Encoding.ASCII.GetBytes("UnityArchive\0"));
            WriteUInt32BE(v5TruncOffsetMs, 0u);
            var v5TruncOffset = v5TruncOffsetMs.ToArray();
            using (var ms = new MemoryStream(v5TruncOffset))
            using (var reader = new FileReader("trunc_v5_offset.unity3d", ms))
            {
                Assert.Equal(FileType.BundleFile, reader.FileType);
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }
            AssertAssetsManagerSkipsMalformedFileCleanly("trunc_v5_offset.unity3d", v5TruncOffset);

            // Truncated v5 header GUID
            using var v5TruncGuidMs = new MemoryStream();
            v5TruncGuidMs.Write(Encoding.ASCII.GetBytes("UnityArchive\0"));
            WriteInt64BE(v5TruncGuidMs, 21L);
            WriteUInt32BE(v5TruncGuidMs, 5u);
            v5TruncGuidMs.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
            v5TruncGuidMs.Write(Encoding.ASCII.GetBytes("2019.4.40f1\0"));
            v5TruncGuidMs.Write(new byte[8]);
            var v5TruncGuid = v5TruncGuidMs.ToArray();
            using (var ms = new MemoryStream(v5TruncGuid))
            using (var reader = new FileReader("trunc_v5_guid.unity3d", ms))
            {
                Assert.Equal(FileType.BundleFile, reader.FileType);
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }
            AssertAssetsManagerSkipsMalformedFileCleanly("trunc_v5_guid.unity3d", v5TruncGuid);

            // Truncated v5 node table declaring 100 nodes in a small buffer
            using var v5TruncNodesMs = new MemoryStream();
            v5TruncNodesMs.Write(Encoding.ASCII.GetBytes("UnityArchive\0"));
            WriteInt64BE(v5TruncNodesMs, 21L);
            WriteUInt32BE(v5TruncNodesMs, 5u);
            v5TruncNodesMs.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
            v5TruncNodesMs.Write(Encoding.ASCII.GetBytes("2019.4.40f1\0"));
            v5TruncNodesMs.Write(new byte[16]); // guid
            WriteUInt32BE(v5TruncNodesMs, 0u);   // reserved1
            WriteUInt32BE(v5TruncNodesMs, 0u);   // reserved2
            uint storageOffset = (uint)(v5TruncNodesMs.Position + 4 - 21L);
            WriteUInt32BE(v5TruncNodesMs, storageOffset);
            WriteUInt32BE(v5TruncNodesMs, 100u); // dataOffset
            WriteUInt32BE(v5TruncNodesMs, 100u); // numNodes
            v5TruncNodesMs.Write(new byte[16]);
            var v5TruncNodes = v5TruncNodesMs.ToArray();
            using (var ms = new MemoryStream(v5TruncNodes))
            using (var reader = new FileReader("trunc_v5_nodes.unity3d", ms))
            {
                Assert.Equal(FileType.BundleFile, reader.FileType);
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }
            AssertAssetsManagerSkipsMalformedFileCleanly("trunc_v5_nodes.unity3d", v5TruncNodes);

            // Truncated v5 block table declaring 100 blocks in a small buffer
            using var v5TruncBlocksMs = new MemoryStream();
            v5TruncBlocksMs.Write(Encoding.ASCII.GetBytes("UnityArchive\0"));
            WriteInt64BE(v5TruncBlocksMs, 21L);
            WriteUInt32BE(v5TruncBlocksMs, 5u);
            v5TruncBlocksMs.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
            v5TruncBlocksMs.Write(Encoding.ASCII.GetBytes("2019.4.40f1\0"));
            v5TruncBlocksMs.Write(new byte[16]); // guid
            WriteUInt32BE(v5TruncBlocksMs, 0u);   // reserved1
            WriteUInt32BE(v5TruncBlocksMs, 0u);   // reserved2
            uint blocksStorageOffset = (uint)(v5TruncBlocksMs.Position + 4 - 21L);
            WriteUInt32BE(v5TruncBlocksMs, blocksStorageOffset);
            WriteUInt32BE(v5TruncBlocksMs, 100u); // dataOffset
            WriteUInt32BE(v5TruncBlocksMs, 0u);   // numNodes
            WriteUInt32BE(v5TruncBlocksMs, 100u); // numBlocks
            v5TruncBlocksMs.Write(new byte[16]);
            var v5TruncBlocks = v5TruncBlocksMs.ToArray();
            using (var ms = new MemoryStream(v5TruncBlocks))
            using (var reader = new FileReader("trunc_v5_blocks.unity3d", ms))
            {
                Assert.Equal(FileType.BundleFile, reader.FileType);
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }
            AssertAssetsManagerSkipsMalformedFileCleanly("trunc_v5_blocks.unity3d", v5TruncBlocks);
        }

        // =========================================================================
        // E. Folder-level resilience (AssetsManager & AssetStudio.CLI)
        // =========================================================================

        [Fact]
        public void MixedFolder_IndexesReadableFilesAndReportsCliLoadFailures()
        {
            var tempDir = CreateTempDir("mixed_folder_resilience");
            try
            {
                var inputDir = Path.Combine(tempDir, "input");
                Directory.CreateDirectory(inputDir);

                var validBundle = BuildValidTextBundle("CAB-folder-ok/data.assets", "FolderSurvivor", "folder survived corruption", CompressionType.Lz4, CompressionType.Lz4);
                var corruptLz4 = BuildUnityFsV6Bundle(
                    new[] { ("CAB-folder-corrupt/bad.assets", CreateCompressiblePayload(2048, seed: 53), 4u) },
                    CompressionType.None,
                    CompressionType.Lz4,
                    blocksInfoAtEnd: false,
                    splitBlockSize: 1024);
                for (int i = corruptLz4.Length - 16; i < corruptLz4.Length; i++)
                {
                    corruptLz4[i] = 0xFF;
                }
                using (var checkMs = new MemoryStream(corruptLz4))
                using (var checkReader = new FileReader("03_corrupted_lz4.bundle", checkMs))
                {
                    Assert.Throws<IOException>(() => new BundleFile(checkReader));
                }

                var validV23 = BuildFormat23SerializedFile(embedTypeTree: true, typeTreeBlock: BuildFormat23TextAssetTthmBlock());
                var badTthmBlock = BuildFormat23TextAssetTthmBlock();
                BinaryPrimitives.WriteUInt32LittleEndian(badTthmBlock.AsSpan(0, 4), 0x11223344u);
                var corruptV23 = BuildFormat23SerializedFile(embedTypeTree: true, typeTreeBlock: badTthmBlock);

                var validZip = BuildZipBytes(new[] { ("assets/bin/Data/entry", validBundle, CompressionLevel.NoCompression) });

                File.WriteAllBytes(Path.Combine(inputDir, "01_valid.bundle"), validBundle);
                File.WriteAllBytes(Path.Combine(inputDir, "02_truncated_header.bundle"), validBundle.AsSpan(0, 10).ToArray());
                File.WriteAllBytes(Path.Combine(inputDir, "03_corrupted_lz4.bundle"), corruptLz4);
                File.WriteAllBytes(Path.Combine(inputDir, "04_truncated_sf_v22.assets"), SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "a", "b") }, out _).AsSpan(0, 16).ToArray());
                File.WriteAllBytes(Path.Combine(inputDir, "05_corrupted_tthm_v23.assets"), corruptV23);
                File.WriteAllBytes(Path.Combine(inputDir, "06_truncated_archive.apk"), validZip.AsSpan(0, validZip.Length / 2).ToArray());
                File.WriteAllBytes(Path.Combine(inputDir, "07_truncated_unityarchive.unity3d"), Encoding.ASCII.GetBytes("UnityArchive\0"));

                // 1) AssetsManager.LoadFolder (eager) recovers the valid bundle cleanly
                using (var eager = new AssetsManager { LazyLoading = false })
                {
                    var ex = Record.Exception(() => eager.LoadFolder(inputDir));
                    Assert.Null(ex);
                    var text = Assert.Single(eager.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>());
                    Assert.Equal("FolderSurvivor", text.m_Name);
                    Assert.Equal("folder survived corruption", Encoding.UTF8.GetString(text.m_Script));
                }

                // 2) AssetsManager.LoadFolder (lazy) indexes and resolves the valid bundle cleanly
                using (var lazy = new AssetsManager { LazyLoading = true })
                {
                    var ex = Record.Exception(() => lazy.LoadFolder(inputDir));
                    Assert.Null(ex);
                    var handle = Assert.Single(lazy.ProjectIndex.GetHandles());
                    Assert.Equal("FolderSurvivor", handle.Name);
                    var resolved = Assert.IsType<TextAsset>(lazy.ResolveHandle(handle));
                    Assert.Equal("folder survived corruption", Encoding.UTF8.GetString(resolved.m_Script));
                }

                // 3) CLI scan --format json finishes cleanly across all 7 files
                var (scanExit, scanStdout, scanStderr) = RunCli("scan", inputDir, "--format", "json");
                Assert.True(scanExit == CliRunner.ExitSuccess, scanStderr);
                using (var scanDoc = JsonDocument.Parse(scanStdout))
                {
                    Assert.Equal(7, scanDoc.RootElement.GetProperty("totalFiles").GetInt32());
                }

                // Listing and export must not report a complete result for a partially unreadable input.
                var (listExit, listStdout, listStderr) = RunCli("list", inputDir, "--format", "json");
                Assert.Equal(CliRunner.ExitRuntimeError, listExit);
                Assert.Contains("Error listing", listStderr);
                Assert.Empty(listStdout);

                var outDir1 = Path.Combine(tempDir, "out_clean");
                var reportPath1 = Path.Combine(tempDir, "report_clean.json");
                var (exportExit1, _, exportStderr1) = RunCli("export", inputDir, "--output", outDir1, "--type", "TextAsset", "--report", reportPath1);
                Assert.Equal(CliRunner.ExitRuntimeError, exportExit1);
                Assert.Contains("Error exporting", exportStderr1);
                Assert.False(File.Exists(Path.Combine(outDir1, "TextAsset", "FolderSurvivor.txt")));

                // A readable input with missing streaming sidecars still gets per-asset diagnostics.
                inputDir = Path.Combine(tempDir, "missing_sidecars");
                Directory.CreateDirectory(inputDir);
                File.WriteAllBytes(Path.Combine(inputDir, "01_valid.bundle"), validBundle);
                File.WriteAllBytes(
                    Path.Combine(inputDir, "08_missing_tex.assets"),
                    BuildFormat22StreamedTexture2DFile(401, "MissingTex", 4, 4, TextureFormat.RGBA32, 0, 64, "absent_tex.resS"));
                File.WriteAllBytes(
                    Path.Combine(inputDir, "09_missing_audio.assets"),
                    BuildFormat22StreamedAudioClipFile(402, "MissingClip", 1, 44100, 16, 0.25f, AudioCompressionFormat.PCM, "absent_audio.resource", 0, 128));

                var outDir2 = Path.Combine(tempDir, "out_mixed");
                var reportPath2 = Path.Combine(tempDir, "report_mixed.json");
                var (exportExit2, _, _) = RunCli("export", inputDir, "--output", outDir2, "--type", "TextAsset,Texture2D,AudioClip", "--report", reportPath2);

                Assert.Equal(CliRunner.ExitSuccess, exportExit2);
                Assert.Equal("folder survived corruption", File.ReadAllText(Path.Combine(outDir2, "TextAsset", "FolderSurvivor.txt")));

                using (var reportDoc2 = JsonDocument.Parse(File.ReadAllText(reportPath2)))
                {
                    var root = reportDoc2.RootElement;
                    Assert.Equal("Completed", root.GetProperty("status").GetString());
                    Assert.Equal(1, root.GetProperty("exportedCount").GetInt32());
                    Assert.Equal(2, root.GetProperty("skippedCount").GetInt32());
                    Assert.Equal(0, root.GetProperty("failedCount").GetInt32());
                    var missingDeps = root.GetProperty("missingDependencies").EnumerateArray().Select(e => e.GetString()).ToList();
                    Assert.Contains("absent_tex.resS", missingDeps);
                    Assert.Contains("absent_audio.resource", missingDeps);
                    var diagCodes = root.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("code").GetString()).ToList();
                    Assert.Equal(2, diagCodes.Count(c => c == "MissingStreamedResource"));
                }

                // Keep validV23 referenced so it serves as sanity control
                Assert.True(validV23.Length > 48);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // =========================================================================
        // Deterministic Synthetic Builders & Helpers
        // =========================================================================

        private static readonly byte[] DefaultTypeTreeHash = Enumerable.Range(0xA0, 16).Select(i => (byte)i).ToArray();
        private const uint TthmMagic = 0x7474686Du;

        private static void AssertAssetsManagerSkipsMalformedFileCleanly(string fileName, byte[] bytes)
        {
            var tempDir = CreateTempDir("am_skip");
            try
            {
                var path = Path.Combine(tempDir, fileName);
                File.WriteAllBytes(path, bytes);

                using var am = new AssetsManager();
                var exception = Record.Exception(() => am.LoadFiles(path));
                Assert.Null(exception);
                Assert.Empty(am.assetsFileList);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        private static (int Exit, string Stdout, string Stderr) RunCli(params string[] args)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = CliRunner.Run(args, stdout, stderr);
            return (exit, stdout.ToString(), stderr.ToString());
        }

        private static byte[] BuildValidTextBundle(
            string nodePath,
            string assetName,
            string script,
            CompressionType blocksInfoCompression,
            CompressionType blockCompression,
            bool blocksInfoAtEnd = false)
        {
            var serialized = SyntheticSerializedFile.BuildTextAssets(new[] { (1L, assetName, script) }, out _);
            return BuildUnityFsV6Bundle(
                new[] { (nodePath, serialized, 4u) },
                blocksInfoCompression,
                blockCompression,
                blocksInfoAtEnd,
                splitBlockSize: 512);
        }

        private static byte[] BuildUnityFsV6Bundle(
            IReadOnlyList<(string Path, byte[] Payload, uint Flags)> nodes,
            CompressionType blocksInfoCompression,
            CompressionType blockCompression,
            bool blocksInfoAtEnd,
            int splitBlockSize)
        {
            using var combined = new MemoryStream();
            var dirEntries = new List<(long offset, long size, uint flags, string path)>(nodes.Count);
            foreach (var node in nodes)
            {
                long offset = combined.Position;
                combined.Write(node.Payload, 0, node.Payload.Length);
                dirEntries.Add((offset, node.Payload.Length, node.Flags, node.Path));
            }
            var rawBlocks = combined.ToArray();

            var blockInfos = new List<(uint uncompressedSize, uint compressedSize, StorageBlockFlags flags)>();
            using var compressedBlocksStream = new MemoryStream();
            int cursor = 0;
            while (cursor < rawBlocks.Length || blockInfos.Count == 0)
            {
                int chunkLen = Math.Min(splitBlockSize, rawBlocks.Length - cursor);
                var slice = rawBlocks.AsSpan(cursor, chunkLen).ToArray();
                byte[] stored = CompressLz4OrRaw(slice, blockCompression);
                compressedBlocksStream.Write(stored, 0, stored.Length);
                blockInfos.Add(((uint)chunkLen, (uint)stored.Length, (StorageBlockFlags)blockCompression));
                cursor += chunkLen;
                if (rawBlocks.Length == 0)
                {
                    break;
                }
            }
            var compressedBlocksData = compressedBlocksStream.ToArray();

            var uncompressedBlocksInfo = BuildBlocksInfoBytes(blockInfos, dirEntries);
            var compressedBlocksInfo = CompressLz4OrRaw(uncompressedBlocksInfo, blocksInfoCompression);

            var flags = (ArchiveFlags)blocksInfoCompression | ArchiveFlags.BlocksAndDirectoryInfoCombined;
            if (blocksInfoAtEnd)
            {
                flags |= ArchiveFlags.BlocksInfoAtTheEnd;
            }

            byte[] body = blocksInfoAtEnd
                ? Concat(compressedBlocksData, compressedBlocksInfo)
                : Concat(compressedBlocksInfo, compressedBlocksData);

            var probe = BuildUnityFsV6RawHeader(0, (uint)compressedBlocksInfo.Length, (uint)uncompressedBlocksInfo.Length, flags, body);
            return BuildUnityFsV6RawHeader(probe.Length, (uint)compressedBlocksInfo.Length, (uint)uncompressedBlocksInfo.Length, flags, body);
        }

        private static byte[] CompressLz4OrRaw(byte[] input, CompressionType compressionType)
        {
            if (compressionType == CompressionType.None || input.Length == 0)
            {
                return input;
            }

            var level = compressionType == CompressionType.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
            var dst = new byte[LZ4Codec.MaximumOutputSize(input.Length)];
            int encoded = LZ4Codec.Encode(input, 0, input.Length, dst, 0, dst.Length, level);
            Assert.True(encoded > 0);
            return dst.AsSpan(0, encoded).ToArray();
        }

        private static byte[] CompressZstd(byte[] input)
        {
            var output = new byte[checked((int)ZstandardEncoder.GetMaxCompressedLength(input.Length))];
            Assert.True(ZstandardEncoder.TryCompress(input, output, out int written, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2));
            return output.AsSpan(0, written).ToArray();
        }

        private static byte[] BuildBlocksInfoBytes(
            IReadOnlyList<(uint uncompressedSize, uint compressedSize, StorageBlockFlags flags)> blocks,
            IReadOnlyList<(long offset, long size, uint flags, string path)> nodes)
        {
            using var ms = new MemoryStream();
            ms.Write(new byte[16]); // uncompressedDataHash
            WriteInt32BE(ms, blocks.Count);
            foreach (var b in blocks)
            {
                WriteUInt32BE(ms, b.uncompressedSize);
                WriteUInt32BE(ms, b.compressedSize);
                WriteUInt16BE(ms, (ushort)b.flags);
            }
            WriteInt32BE(ms, nodes.Count);
            foreach (var n in nodes)
            {
                WriteInt64BE(ms, n.offset);
                WriteInt64BE(ms, n.size);
                WriteUInt32BE(ms, n.flags);
                WriteNullTerminatedUtf8(ms, n.path);
            }
            return ms.ToArray();
        }

        private static byte[] BuildUnityFsV6RawHeader(
            long declaredTotalSize,
            uint compressedBlocksInfoSize,
            uint uncompressedBlocksInfoSize,
            ArchiveFlags flags,
            byte[] trailingBytes)
        {
            using var ms = new MemoryStream();
            WriteNullTerminatedUtf8(ms, "UnityFS");
            WriteUInt32BE(ms, 6u);
            WriteNullTerminatedUtf8(ms, "5.x.x");
            WriteNullTerminatedUtf8(ms, "2022.3.20f1");
            WriteInt64BE(ms, declaredTotalSize);
            WriteUInt32BE(ms, compressedBlocksInfoSize);
            WriteUInt32BE(ms, uncompressedBlocksInfoSize);
            WriteUInt32BE(ms, (uint)flags);
            ms.Write(trailingBytes, 0, trailingBytes.Length);
            return ms.ToArray();
        }

        private static int FindUnityFsSizeFieldOffset(byte[] bundle)
        {
            int pos = 8 + 4; // "UnityFS\0" + version
            for (int i = 0; i < 2; i++)
            {
                while (pos < bundle.Length && bundle[pos] != 0) pos++;
                pos++;
            }
            return pos;
        }

        private static int FindUnityFsHeaderEndOffset(byte[] bundle)
        {
            return FindUnityFsSizeFieldOffset(bundle) + 8 + 4 + 4 + 4;
        }

        private static byte[] BuildFormat15Or16TextAssets(uint version)
        {
            const int headerSize = 20;
            const int payloadSize = 8; // Empty m_Name and m_Script.
            using var file = new MemoryStream();
            using var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
            writer.Write(new byte[headerSize]);
            writer.Write("5.4.0f1\0"u8);
            writer.Write((int)BuildTarget.StandaloneWindows64);
            writer.Write(false); // TypeTrees disabled.
            writer.Write(1);
            writer.Write((int)ClassIDType.TextAsset);
            if (version == 16)
            {
                writer.Write(false); // Type is not stripped.
            }
            writer.Write(new byte[16]); // Type hash.
            writer.Write(2);
            for (int i = 0; i < 2; i++)
            {
                AlignStream(writer, file, 4);
                writer.Write(i + 1L);
                writer.Write(i * payloadSize);
                writer.Write(payloadSize);
                writer.Write(version == 15 ? (int)ClassIDType.TextAsset : 0);
                if (version == 15)
                {
                    writer.Write((ushort)ClassIDType.TextAsset);
                }
                writer.Write((short)-1); // Script index.
                writer.Write(false); // Object is not stripped.
            }
            writer.Write(0); // Script types.
            writer.Write(0); // Externals.
            writer.Write((byte)0); // User information.
            uint metadataSize = (uint)(file.Position - headerSize);
            AlignStream(writer, file, 16);
            uint dataOffset = (uint)file.Position;
            writer.Write(new byte[2 * payloadSize]);

            byte[] bytes = file.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes, metadataSize);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), (uint)bytes.Length);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), version);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(12), dataOffset);
            return bytes;
        }

        private static byte[] BuildFormat22TwoTextAssetsWithCorruptSecondObjectRange(
            long healthyPathId,
            string healthyName,
            string healthyScript,
            long corruptPathId)
        {
            const int headerSize = 48;
            var healthyBlob = EncodeTextAssetBlob(healthyName, healthyScript);

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes("2022.3.20f1\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(false); // no TypeTrees
            bw.Write(1);     // typeCount
            bw.Write((int)ClassIDType.TextAsset);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(new byte[16]);

            bw.Write(2); // objectCount
            // Object 1: healthy
            AlignStream(bw, ms, 4);
            bw.Write(healthyPathId);
            bw.Write(0L);
            bw.Write((uint)healthyBlob.Length);
            bw.Write(0);

            // Object 2: starts at healthyBlob end, declares 4096 bytes while only 2 bytes exist at EOF
            long secondStart = (healthyBlob.Length + 7) & ~7;
            AlignStream(bw, ms, 4);
            bw.Write(corruptPathId);
            bw.Write(secondStart);
            bw.Write(4096u);
            bw.Write(0);

            bw.Write(0); // script types
            bw.Write(0); // externals
            bw.Write(0); // ref types
            bw.Write((byte)0); // userInformation
            uint metadataSize = (uint)(ms.Position - headerSize);
            AlignStream(bw, ms, 16);
            long dataOffset = ms.Position;

            bw.Write(healthyBlob);
            while ((ms.Position - dataOffset) % 8 != 0) bw.Write((byte)0);
            bw.Write(new byte[] { 0x05, 0x00 }); // only 2 trailing bytes for object 2
            bw.Flush();

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 22u);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static byte[] BuildFormat22WithSingleObjectTypeIndex(int typeIndex)
        {
            const int headerSize = 48;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes("2022.3.20f1\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(false); // m_EnableTypeTree
            bw.Write(1);     // 1 defined type (valid index is only 0)
            bw.Write((int)ClassIDType.TextAsset);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(new byte[16]);

            bw.Write(1); // 1 object
            AlignStream(bw, ms, 4);
            bw.Write(77L); // PathID
            bw.Write(0L);  // byteStart
            bw.Write(8u);  // byteSize
            bw.Write(typeIndex); // malicious type index

            bw.Write(0); // script types
            bw.Write(0); // externals
            bw.Write(0); // ref types
            bw.Write((byte)0);
            uint metadataSize = (uint)(ms.Position - headerSize);
            AlignStream(bw, ms, 16);
            long dataOffset = ms.Position;
            bw.Write(new byte[8]);
            bw.Flush();

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 22u);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static byte[] BuildFormat22InlineTypeTreeFile(int declaredNodeCount, int declaredStringBufferSize, byte[] rawTypeTreeTail)
        {
            const int headerSize = 48;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes("2022.3.20f1\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(true); // m_EnableTypeTree = true
            bw.Write(1);    // typeCount
            bw.Write((int)ClassIDType.TextAsset);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(new byte[16]);
            bw.Write(declaredNodeCount);
            bw.Write(declaredStringBufferSize);
            bw.Write(rawTypeTreeTail);
            bw.Flush();

            var bytes = ms.ToArray();
            uint metadataSize = (uint)(bytes.Length - headerSize);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 22u);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), bytes.Length);
            return bytes;
        }

        private static byte[] BuildFormat23TextAssetTthmBlock()
        {
            var strings = new List<string>();
            var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
            int OffsetOf(string s)
            {
                if (!offsets.TryGetValue(s, out var o))
                {
                    o = strings.Sum(x => x.Length + 1);
                    offsets[s] = o;
                    strings.Add(s);
                }
                return o;
            }

            var nodes = new (int Level, string Type, string Name, int Size, byte Flags, int Meta)[]
            {
                (0, "TextAsset", "Base", -1, 0, 0x8000),
                (1, "string", "m_Name", -1, 0, 0x8000),
                (2, "Array", "Array", -1, 1, 0x4000),
                (3, "int", "size", 4, 0, 0),
                (3, "char", "data", 1, 0, 0),
                (1, "string", "m_Script", -1, 0, 0x8000),
                (2, "Array", "Array", -1, 1, 0x4000),
                (3, "int", "size", 4, 0, 0),
                (3, "char", "data", 1, 0, 0),
            };

            using var nodeMs = new MemoryStream();
            using (var bw = new BinaryWriter(nodeMs, Encoding.UTF8, leaveOpen: true))
            {
                for (int i = 0; i < nodes.Length; i++)
                {
                    var n = nodes[i];
                    bw.Write((ushort)1);
                    bw.Write((byte)n.Level);
                    bw.Write(n.Flags);
                    bw.Write((uint)OffsetOf(n.Type));
                    bw.Write((uint)OffsetOf(n.Name));
                    bw.Write(n.Size);
                    bw.Write(i);
                    bw.Write(n.Meta);
                    bw.Write(0UL);
                }
            }
            var stringBuffer = Encoding.ASCII.GetBytes(string.Concat(strings.Select(s => s + "\0")));

            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(TthmMagic);
                bw.Write(23u);
                bw.Write(nodes.Length);
                bw.Write(stringBuffer.Length);
                bw.Write(nodeMs.ToArray());
                bw.Write(stringBuffer);
            }
            return ms.ToArray();
        }

        private static byte[] BuildFormat23SerializedFile(bool embedTypeTree, byte[]? typeTreeBlock, uint? overrideDeclaredBlockSize = null)
        {
            const int headerSize = 48;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes("6000.5.10f1\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(embedTypeTree);
            bw.Write(1); // typeCount
            bw.Write((int)ClassIDType.TextAsset);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(new byte[16]);
            if (embedTypeTree)
            {
                bw.Write(DefaultTypeTreeHash);
                bw.Write(overrideDeclaredBlockSize ?? (uint)typeTreeBlock!.Length);
                bw.Write(typeTreeBlock!);
                bw.Write(0); // type dependencies
            }

            var objData = EncodeTextAssetBlob("hello", "abc");

            bw.Write(1); // objectCount
            AlignStream(bw, ms, 4);
            bw.Write(1L); // pathId
            bw.Write(0L); // byteStart
            bw.Write((uint)objData.Length);
            bw.Write(0);  // type index
            bw.Write(0);  // script types
            bw.Write(0);  // externals
            bw.Write(0);  // ref types
            bw.Write((byte)0); // userInformation
            uint metadataSize = (uint)(ms.Position - headerSize);
            AlignStream(bw, ms, 16);
            long dataOffset = ms.Position;
            bw.Write(objData);
            bw.Flush();

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 23u);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static byte[] BuildFormat22StreamedTexture2DFile(
            long pathId,
            string textureName,
            int width,
            int height,
            TextureFormat format,
            long streamOffset,
            uint streamSize,
            string streamPath)
        {
            using var objMs = new MemoryStream();
            using (var bw = new BinaryWriter(objMs, Encoding.UTF8, leaveOpen: true))
            {
                // NamedObject
                WriteAlignedString(bw, objMs, textureName);
                // Texture (2022.3.20f1)
                bw.Write(0);     // m_ForcedFallbackFormat
                bw.Write(false); // m_DownscaleFallback
                bw.Write(false); // m_IsAlphaChannelOptional
                AlignStream(bw, objMs, 4);
                // Texture2D (2022.3.20f1)
                bw.Write(width);
                bw.Write(height);
                bw.Write((int)streamSize); // m_CompleteImageSize
                bw.Write(0);               // m_MipsStripped
                bw.Write((int)format);
                bw.Write(1);               // m_MipCount
                bw.Write(true);            // m_IsReadable
                bw.Write(false);           // m_IsPreProcessed
                bw.Write(false);           // m_IgnoreMipmapLimit
                AlignStream(bw, objMs, 4);
                WriteAlignedString(bw, objMs, string.Empty); // m_MipmapLimitGroupName
                bw.Write(false);           // m_StreamingMipmaps
                AlignStream(bw, objMs, 4);
                bw.Write(0);               // m_StreamingMipmapsPriority
                bw.Write(1);               // m_ImageCount
                bw.Write(2);               // m_TextureDimension (2D)
                // GLTextureSettings
                bw.Write(1);               // m_FilterMode
                bw.Write(1);               // m_Aniso
                bw.Write(0f);              // m_MipBias
                bw.Write(0);               // m_WrapU
                bw.Write(0);               // m_WrapV
                bw.Write(0);               // m_WrapW
                bw.Write(0);               // m_LightmapFormat
                bw.Write(1);               // m_ColorSpace
                bw.Write(0);               // m_PlatformBlob length
                AlignStream(bw, objMs, 4);
                bw.Write(0);               // image_data_size = 0 -> streamed
                // StreamingInfo (2020.1+)
                bw.Write(streamOffset);
                bw.Write(streamSize);
                WriteAlignedString(bw, objMs, streamPath);
                bw.Flush();
            }

            return BuildFormat22SingleObjectFile((int)ClassIDType.Texture2D, pathId, objMs.ToArray());
        }

        private static byte[] BuildFormat22StreamedAudioClipFile(
            long pathId,
            string clipName,
            int channels,
            int frequency,
            int bitsPerSample,
            float lengthSeconds,
            AudioCompressionFormat compressionFormat,
            string resourcePath,
            long resourceOffset,
            long resourceSize)
        {
            using var objMs = new MemoryStream();
            using (var bw = new BinaryWriter(objMs, Encoding.UTF8, leaveOpen: true))
            {
                WriteAlignedString(bw, objMs, clipName);
                bw.Write(0); // m_LoadType
                bw.Write(channels);
                bw.Write(frequency);
                bw.Write(bitsPerSample);
                bw.Write(lengthSeconds);
                bw.Write(false); // m_IsTrackerFormat
                AlignStream(bw, objMs, 4);
                bw.Write(0);     // m_SubsoundIndex
                bw.Write(true);  // m_PreloadAudioData
                bw.Write(false); // m_LoadInBackground
                bw.Write(false); // m_Legacy3D
                AlignStream(bw, objMs, 4);
                WriteAlignedString(bw, objMs, resourcePath);
                bw.Write(resourceOffset);
                bw.Write(resourceSize);
                bw.Write((int)compressionFormat);
                bw.Flush();
            }

            return BuildFormat22SingleObjectFile((int)ClassIDType.AudioClip, pathId, objMs.ToArray());
        }

        private static byte[] BuildFormat22SingleObjectFile(int classId, long pathId, byte[] objectBlob)
        {
            const int headerSize = 48;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes("2022.3.20f1\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(false); // no TypeTrees
            bw.Write(1);     // typeCount
            bw.Write(classId);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(new byte[16]);

            bw.Write(1); // objectCount
            AlignStream(bw, ms, 4);
            bw.Write(pathId);
            bw.Write(0L);
            bw.Write((uint)objectBlob.Length);
            bw.Write(0);

            bw.Write(0); // script types
            bw.Write(0); // externals
            bw.Write(0); // ref types
            bw.Write((byte)0); // userInformation
            uint metadataSize = (uint)(ms.Position - headerSize);
            AlignStream(bw, ms, 16);
            long dataOffset = ms.Position;
            bw.Write(objectBlob);
            bw.Flush();

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 22u);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static byte[] EncodeTextAssetBlob(string name, string script)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, ms, name);
            WriteAlignedString(bw, ms, script);
            bw.Flush();
            return ms.ToArray();
        }

        private static void WriteAlignedString(BinaryWriter writer, MemoryStream stream, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            writer.Write(bytes.Length);
            writer.Write(bytes);
            AlignStream(writer, stream, 4);
        }

        private static void AlignStream(BinaryWriter writer, MemoryStream stream, int alignment)
        {
            while (stream.Position % alignment != 0)
            {
                writer.Write((byte)0);
            }
        }

        private static byte[] BuildZipBytes(IReadOnlyList<(string EntryName, byte[] Data, CompressionLevel Level)> entries)
        {
            using var ms = new MemoryStream();
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (entryName, data, level) in entries)
                {
                    using var stream = archive.CreateEntry(entryName, level).Open();
                    stream.Write(data, 0, data.Length);
                }
            }
            return ms.ToArray();
        }

        private static int FindSequence(byte[] haystack, byte[] needle)
        {
            return haystack.AsSpan().IndexOf(needle);
        }

        private static byte[] CreateDeterministicPayload(int length, int seed)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                data[i] = (byte)((i * 37 + seed * 13 + 7) & 0xFF);
            }
            return data;
        }

        private static byte[] CreateCompressiblePayload(int length, int seed)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                data[i] = (byte)(((i / 16) * 19 + seed + (i % 4)) & 0xFF);
            }
            return data;
        }

        private static byte[] Concat(byte[] a, byte[] b)
        {
            var combined = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, combined, 0, a.Length);
            Buffer.BlockCopy(b, 0, combined, a.Length, b.Length);
            return combined;
        }

        private static void WriteNullTerminatedUtf8(Stream stream, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            stream.Write(bytes, 0, bytes.Length);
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

        private static string CreateTempDir(string suffix)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"AssetStudio_MalformedCorpus_{suffix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
