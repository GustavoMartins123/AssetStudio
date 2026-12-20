#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests
{
    [CollectionDefinition("ObfuscatedBundleStaticState", DisableParallelization = true)]
    public sealed class ObfuscatedBundleStaticStateCollection
    {
    }

    [Collection("ObfuscatedBundleStaticState")]
    public sealed class ObfuscatedBundleContainerTests : IDisposable
    {
        private readonly string _workRoot;

        public ObfuscatedBundleContainerTests()
        {
            _workRoot = Path.Combine(
                Path.GetTempPath(),
                "AssetStudioObfuscatedBundleTests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_workRoot);
        }

        public void Dispose()
        {
            UnityFsBlockStream.TrimGlobalCache(0);
            try
            {
                if (Directory.Exists(_workRoot))
                {
                    Directory.Delete(_workRoot, recursive: true);
                }
            }
            catch
            {
            }
        }

        [Fact]
        public void ScatterOfbBlockCipher_MatchesIndependentStepByStepOfbReference_AcrossAllLengths()
        {
            byte[] sBox = CreateSyntheticBijectiveSBox(multiplier: 73, offset: 29);
            byte[] key = CreateDeterministicBytes(16, seed: 0x11);
            byte[] iv = CreateDeterministicBytes(16, seed: 0xA5);
            const ulong feedbackXor = 0x0123456789ABCDEFUL;

            var cipher = new ScatterOfbBlockCipher(sBox, key, iv, feedbackXor);
            byte[] referenceKeystream = ComputeIndependentStepByStepOfbKeystream(sBox, key, iv, feedbackXor);
            Assert.Equal(referenceKeystream, cipher.Keystream.ToArray());

            var fromPrecomputed = new ScatterOfbBlockCipher(referenceKeystream);
            Assert.Equal(referenceKeystream, fromPrecomputed.Keystream.ToArray());

            int[] testLengths =
            {
                0, 1, 2, 7, 15, 16, 17, 31, 32, 64, 127, 128, 255, 256,
                257, 272, 300, 512, 1024, 2048, 4096, 4097, 8192
            };

            foreach (int len in testLengths)
            {
                byte[] original = CreateDeterministicBytes(len, seed: (byte)(len & 0xFF));
                byte[] actual = (byte[])original.Clone();
                byte[] expected = (byte[])original.Clone();
                byte[] viaPrecomputed = (byte[])original.Clone();

                cipher.TransformInPlace(actual);
                ApplyIndependentScatterOfbReference(expected, referenceKeystream, ScatterOfbBlockCipher.DefaultStride);
                fromPrecomputed.TransformInPlace(viaPrecomputed);

                Assert.Equal(expected, actual);
                Assert.Equal(expected, viaPrecomputed);

                // Symmetric XOR: applying a second time restores original bytes exactly.
                cipher.TransformInPlace(actual);
                Assert.Equal(original, actual);
            }
        }

        [Fact]
        public void ScatterOfbBlockCipher_ThreadSafeUnderHeavyParallelStress()
        {
            byte[] sBox = CreateSyntheticBijectiveSBox(multiplier: 97, offset: 41);
            byte[] key = CreateDeterministicBytes(16, seed: 0x42);
            byte[] iv = CreateDeterministicBytes(16, seed: 0x7E);
            const ulong feedbackXor = 0xFEDCBA9876543210UL;

            var cipher = new ScatterOfbBlockCipher(sBox, key, iv, feedbackXor);
            byte[] referenceKeystream = ComputeIndependentStepByStepOfbKeystream(sBox, key, iv, feedbackXor);

            Parallel.For(0, 512, i =>
            {
                int len = 17 + (i * 13) % 6144;
                byte[] plain = CreateDeterministicBytes(len, seed: (byte)(i & 0xFF));
                byte[] actual = (byte[])plain.Clone();
                byte[] expected = (byte[])plain.Clone();

                cipher.TransformInPlace(actual);
                ApplyIndependentScatterOfbReference(expected, referenceKeystream, ScatterOfbBlockCipher.DefaultStride);
                Assert.Equal(expected, actual);

                cipher.TransformInPlace(actual);
                Assert.Equal(plain, actual);
            });
        }

        [Theory]
        [InlineData(Lz4VariantTokenLayout.Standard)]
        [InlineData(Lz4VariantTokenLayout.InterleavedBigEndian)]
        [InlineData(Lz4VariantTokenLayout.SwappedNibbleBigEndian)]
        public void InterleavedLz4BlockCodec_RoundTrip_LiteralsMatchesOverlappingRleAndLongDistances(
            Lz4VariantTokenLayout layout)
        {
            var codec = new InterleavedLz4BlockCodec(codecId: 5, layout: layout);

            var payloads = new List<byte[]>
            {
                Array.Empty<byte>(),
                new byte[] { 0x5A },
                CreateDeterministicBytes(15, seed: 0x03),
                CreateDeterministicBytes(310, seed: 0x77), // High-entropy literals > 255
                BuildRepeatingBytes(2048, pattern: new byte[] { 0xCC }), // Distance=1 overlapping RLE (>255 match len)
                BuildRepeatingBytes(1500, pattern: new byte[] { 0x11, 0x22, 0x33 }), // Distance=3 periodic overlap
                BuildRepeatingBytes(900, pattern: new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70 }), // Distance=7
                BuildLongDistanceStructuredPayload(12 * 1024) // Back-references > 4096 (multi-byte BE offset)
            };

            foreach (byte[] payload in payloads)
            {
                byte[] compressed = InterleavedLz4BlockCodec.Compress(payload, layout);

                // Zero-allocation span path
                byte[] dst = new byte[payload.Length];
                Assert.True(InterleavedLz4BlockCodec.TryDecodeInto(compressed, dst, layout, out int written));
                Assert.Equal(payload.Length, written);
                Assert.Equal(payload, dst);

                // Growable zero-cap exact path
                Assert.True(InterleavedLz4BlockCodec.TryDecodeExact(compressed, payload.Length, layout, out byte[] exact));
                Assert.Equal(payload, exact);

                // Provider interface + streaming path
                if (payload.Length > 0)
                {
                    byte[] providerDst = new byte[payload.Length];
                    Assert.Equal(payload.Length, codec.Decompress(compressed, providerDst, codecId: 5));
                    Assert.Equal(payload, providerDst);
                }

                using var ms = new MemoryStream();
                codec.DecompressToStream(compressed, ms, payload.Length, codecId: 5);
                Assert.Equal(payload, ms.ToArray());
            }
        }

        [Fact]
        public void InterleavedLz4BlockCodec_CorruptAndBombInputs_FailClosedWithoutOom()
        {
            // Bogus 2 GiB declared uncompressed size with tiny malformed payload must fail fast without OOM.
            byte[] bombPayload = { 0xFF, 0xFF, 0xFF, 0x01, 0x00, 0x01 };
            Assert.False(InterleavedLz4BlockCodec.TryDecodeExact(
                bombPayload,
                expectedDecompressedSize: 2_000_000_000L,
                Lz4VariantTokenLayout.InterleavedBigEndian,
                out _));

            using (var ms = new MemoryStream())
            {
                Assert.Throws<IOException>(() =>
                    InterleavedLz4BlockCodec.Instance.DecompressToStream(bombPayload, ms, 2_000_000_000L, codecId: 5));
            }

            // Zero match offset (invalid)
            byte[] zeroOffset =
            {
                InterleavedLz4BlockCodec.EncodeToken(4, 4, Lz4VariantTokenLayout.InterleavedBigEndian),
                0x41, 0x42, 0x43, 0x44,
                0x00, 0x00
            };
            Assert.False(InterleavedLz4BlockCodec.TryDecodeInto(zeroOffset, new byte[12], Lz4VariantTokenLayout.InterleavedBigEndian, out _));

            // Match offset exceeding output position
            byte[] badOffset =
            {
                InterleavedLz4BlockCodec.EncodeToken(4, 4, Lz4VariantTokenLayout.InterleavedBigEndian),
                0x41, 0x42, 0x43, 0x44,
                0x00, 0x05
            };
            Assert.False(InterleavedLz4BlockCodec.TryDecodeInto(badOffset, new byte[12], Lz4VariantTokenLayout.InterleavedBigEndian, out _));

            // Truncated literal run
            byte[] truncatedLiterals =
            {
                InterleavedLz4BlockCodec.EncodeToken(8, 0, Lz4VariantTokenLayout.InterleavedBigEndian),
                0x01, 0x02, 0x03
            };
            Assert.False(InterleavedLz4BlockCodec.TryDecodeInto(truncatedLiterals, new byte[8], Lz4VariantTokenLayout.InterleavedBigEndian, out _));

            // Truncated match offset (only 1 byte left after literals)
            byte[] truncatedOffset =
            {
                InterleavedLz4BlockCodec.EncodeToken(2, 0, Lz4VariantTokenLayout.InterleavedBigEndian),
                0xAA, 0xBB,
                0x00
            };
            Assert.False(InterleavedLz4BlockCodec.TryDecodeInto(truncatedOffset, new byte[8], Lz4VariantTokenLayout.InterleavedBigEndian, out _));
        }

        [Fact]
        public void InterleavedLz4BlockCodec_BlockCompressionRegistryIntegration_RegisterAndUnregisterCleanly()
        {
            const int codecId = 5;
            byte[] payload = BuildLongDistanceStructuredPayload(4096);
            byte[] compressed = InterleavedLz4BlockCodec.Compress(payload, Lz4VariantTokenLayout.InterleavedBigEndian);

            using (BlockCompressionRegistry.Register(codecId, InterleavedLz4BlockCodec.Instance))
            {
                Assert.True(BlockCompressionRegistry.HasExplicitCodecRegistration(codecId));

                byte[] decoded = new byte[payload.Length];
                BlockCompressionRegistry.DecompressBlock(codecId, compressed, decoded);
                Assert.Equal(payload, decoded);

                using var ms = new MemoryStream();
                BlockCompressionRegistry.DecompressBlockToStream(codecId, compressed, ms, payload.Length);
                Assert.Equal(payload, ms.ToArray());
            }

            Assert.False(BlockCompressionRegistry.HasExplicitCodecRegistration(codecId));
        }

        [Fact]
        public void ObfuscatedBundleReader_Header64BitSizeOver4GiB_PreservesFull64BitOffsetsWithoutTruncation()
        {
            var profile = CreateSyntheticProfileA("synthetic-64bit-size");
            const long declaredSizeOver4GiB = 0x0000_0001_5555_1234L; // ~5.72 GiB
            const uint compBlocksInfo = 1234u;
            const uint uncompBlocksInfo = 4567u;
            const uint encFlags = 9u; // >= 7 => 48-byte extended header
            var archiveFlags = ArchiveFlags.BlocksAndDirectoryInfoCombined
                | ArchiveFlags.BlocksInfoAtTheEnd
                | (ArchiveFlags)CompressionType.Lz4HC;

            byte[] headerBytes = EncodeSyntheticHeader(
                profile,
                w0: 0xCAFEBABEu,
                bundleSize: declaredSizeOver4GiB,
                compressedBlocksInfoSize: compBlocksInfo,
                uncompressedBlocksInfoSize: uncompBlocksInfo,
                encFlags: encFlags,
                archiveFlags: archiveFlags);

            Assert.Equal(48, headerBytes.Length);
            Assert.True(ObfuscatedBundleReader.TryParseHeader(
                headerBytes,
                totalStreamLength: 0,
                profile,
                requireExactSizeMatch: false,
                out var header,
                out uint parsedEncFlags,
                out long blocksInfoOffset,
                out long dataBlocksOffset));

            Assert.Equal("UnityFS", header.signature);
            Assert.Equal(declaredSizeOver4GiB, header.size);
            Assert.Equal(compBlocksInfo, header.compressedBlocksInfoSize);
            Assert.Equal(uncompBlocksInfo, header.uncompressedBlocksInfoSize);
            Assert.Equal(encFlags, parsedEncFlags);
            Assert.Equal(archiveFlags, header.flags);
            Assert.Equal(declaredSizeOver4GiB - compBlocksInfo, blocksInfoOffset);
            Assert.Equal(48L, dataBlocksOffset);
        }

        [Theory]
        [InlineData(ObfuscatedHeaderFieldLayout.LayoutA)]
        [InlineData(ObfuscatedHeaderFieldLayout.LayoutB)]
        public void ObfuscatedBundleReader_LongNodePathOver100Chars_DecodesWithout64ByteTruncation(
            ObfuscatedHeaderFieldLayout layout)
        {
            var profile = layout == ObfuscatedHeaderFieldLayout.LayoutA
                ? CreateSyntheticProfileA("synthetic-long-path-a")
                : CreateSyntheticProfileB("synthetic-long-path-b");

            string longPath =
                "assets/synthetic_bundle_dir_alpha/nested_subfolder_beta/deep_archive_gamma/" +
                "CAB-0123456789abcdef0123456789abcdef_extended_path_length_verification_node.resS";
            Assert.True(longPath.Length > 100);

            byte[] payload = BuildLongDistanceStructuredPayload(2048);
            byte[] bundleBytes = BuildSyntheticObfuscatedBundle(
                profile,
                nodes: new[] { (longPath, 4u, payload) },
                blockSpecs: new[] { (payload.Length, profile.CompressedBlockCodecId) },
                encFlags: 3u,
                blocksInfoAtEnd: false,
                needPaddingAtStart: false);

            using var reg = ObfuscatedBundleRegistry.RegisterProfile(profile);
            using var ms = new MemoryStream(bundleBytes, writable: false);
            using var reader = new FileReader("synthetic_long_path.ab", ms);
            Assert.Equal(FileType.BundleFile, reader.FileType);

            using var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lowMemoryThresholdOverride: null, serializedFilesOnly: false, lazyBlockDecompression: false);
            Assert.True(bundle.IsObfuscatedContainer);
            Assert.Single(bundle.fileList);
            Assert.Equal(longPath, bundle.fileList[0].path);
            Assert.Equal(payload, ReadAllBytes(bundle.fileList[0].stream));
        }

        [Theory]
        [InlineData(ObfuscatedHeaderFieldLayout.LayoutA, 3u, false, false, false)]
        [InlineData(ObfuscatedHeaderFieldLayout.LayoutA, 7u, true, true, false)]
        [InlineData(ObfuscatedHeaderFieldLayout.LayoutA, 9u, false, true, true)]
        [InlineData(ObfuscatedHeaderFieldLayout.LayoutB, 2u, false, false, false)]
        [InlineData(ObfuscatedHeaderFieldLayout.LayoutB, 8u, true, true, false)]
        public void ObfuscatedBundle_EndToEnd_HeadersLayoutsFlagsAndMixedCodecs_DecodeBitForBit(
            ObfuscatedHeaderFieldLayout layout,
            uint encFlags,
            bool blocksInfoAtEnd,
            bool needPaddingAtStart,
            bool encryptUncompressedBlocks)
        {
            var profile = layout == ObfuscatedHeaderFieldLayout.LayoutA
                ? CreateSyntheticProfileA($"synthetic-e2e-a-{encFlags}-{blocksInfoAtEnd}-{encryptUncompressedBlocks}", encryptUncompressed: encryptUncompressedBlocks)
                : CreateSyntheticProfileB($"synthetic-e2e-b-{encFlags}-{blocksInfoAtEnd}");

            byte[] node0Data = BuildLongDistanceStructuredPayload(3000);
            byte[] node1Data = CreateDeterministicBytes(1500, seed: 0x3D);
            byte[] node2Data = BuildRepeatingBytes(2500, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });

            // Block 0: custom variant LZ4 (codec 5), Block 1: uncompressed raw (codec 0), Block 2: standard LZ4HC (codec 3)
            byte[] bundleBytes = BuildSyntheticObfuscatedBundle(
                profile,
                nodes: new[]
                {
                    ("CAB-synthetic001", 4u, node0Data),
                    ("CAB-synthetic001.resS", 0u, node1Data),
                    ("archive:/CAB-synthetic002/data.bin", 4u, node2Data)
                },
                blockSpecs: new[]
                {
                    (node0Data.Length, profile.CompressedBlockCodecId),
                    (node1Data.Length, (int)CompressionType.None),
                    (node2Data.Length, (int)CompressionType.Lz4HC)
                },
                encFlags: encFlags,
                blocksInfoAtEnd: blocksInfoAtEnd,
                needPaddingAtStart: needPaddingAtStart);

            using var reg = ObfuscatedBundleRegistry.RegisterProfile(profile);

            // UnityHeaderProbe recognizes the obfuscated bundle header cleanly (no false encryption barrier).
            Assert.True(UnityHeaderProbe.TryParseUnityBundleHeader(
                bundleBytes,
                offset: 0,
                totalStreamLength: bundleBytes.Length,
                out string probeSig,
                out uint probeVer,
                out string probeUnityVer,
                out long probeDeclaredSize,
                requireStrictValidation: true));
            Assert.Equal("UnityFS", probeSig);
            Assert.Equal(6u, probeVer);
            Assert.Equal(profile.DefaultUnityVersion, probeUnityVer);
            Assert.Equal(bundleBytes.Length, probeDeclaredSize);

            using var ms = new MemoryStream(bundleBytes, writable: false);
            using var reader = new FileReader("synthetic_bundle.ab", ms);
            Assert.Equal(FileType.BundleFile, reader.FileType);
            Assert.Null(reader.EncryptionBarrier);

            using var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lowMemoryThresholdOverride: null, serializedFilesOnly: false, lazyBlockDecompression: false);
            Assert.True(bundle.IsObfuscatedContainer);
            Assert.Equal(profile.Id, bundle.ObfuscatedProfileId);
            Assert.Equal(3, bundle.fileList.Length);

            Assert.Equal("CAB-synthetic001", bundle.fileList[0].path);
            Assert.Equal(node0Data, ReadAllBytes(bundle.fileList[0].stream));

            Assert.Equal("CAB-synthetic001.resS", bundle.fileList[1].path);
            Assert.Equal(node1Data, ReadAllBytes(bundle.fileList[1].stream));

            Assert.Equal("archive:/CAB-synthetic002/data.bin", bundle.fileList[2].path);
            Assert.Equal(node2Data, ReadAllBytes(bundle.fileList[2].stream));
        }

        [Fact]
        public void ObfuscatedBundle_ParallelDecompression_DoesNotMutateCallerMemoryStream()
        {
            var profile = CreateSyntheticProfileA("synthetic-parallel", encryptUncompressed: true);

            var nodes = new List<(string Path, uint Flags, byte[] Data)>();
            var specs = new List<(int BlockSize, int CodecId)>();
            for (int i = 0; i < 6; i++)
            {
                byte[] data = i % 3 == 0
                    ? BuildLongDistanceStructuredPayload(2048 + i * 128)
                    : i % 3 == 1
                        ? CreateDeterministicBytes(1024 + i * 64, seed: (byte)(0x20 + i))
                        : BuildRepeatingBytes(1600, new byte[] { (byte)(0x40 + i), (byte)(0x80 + i), 0x55 });
                int codecId = i % 3 == 1 ? (int)CompressionType.None : profile.CompressedBlockCodecId;
                nodes.Add(($"CAB-parallel-{i:D2}", 4u, data));
                specs.Add((data.Length, codecId));
            }

            byte[] bundleBytes = BuildSyntheticObfuscatedBundle(
                profile,
                nodes,
                specs,
                encFlags: 8u,
                blocksInfoAtEnd: true,
                needPaddingAtStart: false);
            byte[] originalSnapshot = (byte[])bundleBytes.Clone();

            using var reg = ObfuscatedBundleRegistry.RegisterProfile(profile);
            using var ms = new MemoryStream(bundleBytes, 0, bundleBytes.Length, writable: false, publiclyVisible: true);
            using var reader = new FileReader("synthetic_parallel.ab", ms);
            using var bundle = new BundleFile(reader, null, allowParallelDecompression: true, lowMemoryThresholdOverride: null, serializedFilesOnly: false, lazyBlockDecompression: false);

            Assert.True(bundle.IsObfuscatedContainer);
            Assert.True(bundle.UsedParallelDecompression);
            Assert.Equal(nodes.Count, bundle.fileList.Length);
            for (int i = 0; i < nodes.Count; i++)
            {
                Assert.Equal(nodes[i].Data, ReadAllBytes(bundle.fileList[i].stream));
            }

            // Verify caller's source MemoryStream buffer was NOT modified in place during cipher transform!
            Assert.Equal(originalSnapshot, bundleBytes);
        }

        [Fact]
        public void ObfuscatedBundle_PartialSerializedNodesOnly_DecompressesOnlySerializedBlocks()
        {
            var profile = CreateSyntheticProfileA("synthetic-partial");

            byte[] serializedPayload = BuildLongDistanceStructuredPayload(2048);
            byte[] resSBlock1 = CreateDeterministicBytes(4096, seed: 0x51);
            byte[] resSBlock2 = CreateDeterministicBytes(4096, seed: 0x52);
            byte[] resSCombined = new byte[resSBlock1.Length + resSBlock2.Length];
            Buffer.BlockCopy(resSBlock1, 0, resSCombined, 0, resSBlock1.Length);
            Buffer.BlockCopy(resSBlock2, 0, resSCombined, resSBlock1.Length, resSBlock2.Length);

            byte[] bundleBytes = BuildSyntheticObfuscatedBundle(
                profile,
                nodes: new[]
                {
                    ("CAB-partial-main", 4u, serializedPayload),
                    ("CAB-partial-main.resS", 0u, resSCombined)
                },
                blockSpecs: new[]
                {
                    (serializedPayload.Length, profile.CompressedBlockCodecId),
                    (resSBlock1.Length, profile.CompressedBlockCodecId),
                    (resSBlock2.Length, profile.CompressedBlockCodecId)
                },
                encFlags: 4u,
                blocksInfoAtEnd: false,
                needPaddingAtStart: false);

            using var reg = ObfuscatedBundleRegistry.RegisterProfile(profile);
            using var ms = new MemoryStream(bundleBytes, writable: false);
            using var reader = new FileReader("synthetic_partial.ab", ms);
            using var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lowMemoryThresholdOverride: null, serializedFilesOnly: true, lazyBlockDecompression: false);

            Assert.True(bundle.IsObfuscatedContainer);
            Assert.True(bundle.UsedPartialDecompression);
            Assert.Equal(1, bundle.DecompressedBlockCount);
            Assert.Single(bundle.fileList);
            Assert.Equal("CAB-partial-main", bundle.fileList[0].path);
            Assert.Equal(serializedPayload, ReadAllBytes(bundle.fileList[0].stream));
        }

        [Fact]
        public void ObfuscatedBundle_LazyBlockOnDemand_ReadsOnlyTouchedBlocks_AndParticipatesInGlobalLru()
        {
            UnityFsBlockStream.TrimGlobalCache(0);
            var profile = CreateSyntheticProfileA("synthetic-lazy");

            var nodes = new List<(string Path, uint Flags, byte[] Data)>();
            var specs = new List<(int BlockSize, int CodecId)>();
            for (int i = 0; i < 5; i++)
            {
                byte[] data = BuildLongDistanceStructuredPayload(4096 + i * 256);
                nodes.Add(($"CAB-lazy-{i:D2}", 4u, data));
                specs.Add((data.Length, profile.CompressedBlockCodecId));
            }

            byte[] bundleBytes = BuildSyntheticObfuscatedBundle(
                profile,
                nodes,
                specs,
                encFlags: 7u,
                blocksInfoAtEnd: true,
                needPaddingAtStart: false);

            string bundlePath = Path.Combine(_workRoot, "synthetic_lazy.ab");
            File.WriteAllBytes(bundlePath, bundleBytes);

            using var reg = ObfuscatedBundleRegistry.RegisterProfile(profile);
            using var reader = new FileReader(bundlePath);
            Assert.Equal(FileType.BundleFile, reader.FileType);

            using var bundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: null,
                serializedFilesOnly: false,
                lazyBlockDecompression: true);

            Assert.True(bundle.IsObfuscatedContainer);
            Assert.True(bundle.UsedLazyBlockDecompression);
            var lazyStream = Assert.IsType<RegisteredCodecBlockStream>(bundle.BlocksStream);
            Assert.Equal(5, lazyStream.BlockCount);

            // Opening the bundle decompresses ZERO storage blocks.
            Assert.Equal(0L, lazyStream.DecompressedBlockReadCount);

            // Reading ONLY node 0 decompresses ONLY block 0; blocks 1..4 remain untouched.
            Assert.Equal(nodes[0].Data, ReadAllBytes(bundle.fileList[0].stream));
            Assert.Equal(1L, lazyStream.DecompressedBlockReadCount);

            // Re-reading node 0 hits the block LRU cache (no extra decompression).
            bundle.fileList[0].stream.Position = 0;
            Assert.Equal(nodes[0].Data, ReadAllBytes(bundle.fileList[0].stream));
            Assert.Equal(1L, lazyStream.DecompressedBlockReadCount);

            // Reading node 3 decompresses ONLY block 3; blocks 1, 2, 4 are never touched.
            Assert.Equal(nodes[3].Data, ReadAllBytes(bundle.fileList[3].stream));
            Assert.Equal(2L, lazyStream.DecompressedBlockReadCount);
            Assert.True(UnityFsBlockStream.GlobalCachedBytes > 0);

            // Evicting via the unified global LRU trims RegisteredCodecBlockStream resident cache to zero.
            UnityFsBlockStream.TrimGlobalCache(0);
            Assert.Equal(0L, UnityFsBlockStream.GlobalCachedBytes);
        }

        [Fact]
        public void ObfuscatedBundle_InsideOuterContainerSubStreamWithSharedHandle_StreamsLazilyZeroCopy()
        {
            var profile = CreateSyntheticProfileB("synthetic-substream-vfs");

            byte[] nodeA = BuildLongDistanceStructuredPayload(3500);
            byte[] nodeB = BuildRepeatingBytes(2800, new byte[] { 0x31, 0x32, 0x33, 0x34, 0x35 });
            byte[] bundleBytes = BuildSyntheticObfuscatedBundle(
                profile,
                nodes: new[]
                {
                    ("CAB-vfs-a", 4u, nodeA),
                    ("CAB-vfs-b.resS", 0u, nodeB)
                },
                blockSpecs: new[]
                {
                    (nodeA.Length, profile.CompressedBlockCodecId),
                    (nodeB.Length, profile.CompressedBlockCodecId)
                },
                encFlags: 8u,
                blocksInfoAtEnd: false,
                needPaddingAtStart: true);

            const int bundleOffset = 1337;
            byte[] outerContainer = new byte[bundleOffset + bundleBytes.Length + 512];
            CreateDeterministicBytes(outerContainer.Length, seed: 0x99).CopyTo(outerContainer, 0);
            Buffer.BlockCopy(bundleBytes, 0, outerContainer, bundleOffset, bundleBytes.Length);

            string containerPath = Path.Combine(_workRoot, "synthetic_pack.chk");
            File.WriteAllBytes(containerPath, outerContainer);

            using var reg = ObfuscatedBundleRegistry.RegisterProfile(profile);
            using var sharedHandle = new SharedFileHandle(containerPath);
            using var slice = new SubStream(sharedHandle, bundleOffset, bundleBytes.Length);
            using var reader = new FileReader($"{containerPath}::entry_0.ab", slice);
            Assert.Equal(FileType.BundleFile, reader.FileType);

            using var bundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: null,
                serializedFilesOnly: false,
                lazyBlockDecompression: true);

            Assert.True(bundle.IsObfuscatedContainer);
            Assert.True(bundle.UsedLazyBlockDecompression);
            var lazyStream = Assert.IsType<RegisteredCodecBlockStream>(bundle.BlocksStream);
            Assert.Equal(0L, lazyStream.DecompressedBlockReadCount);

            Assert.Equal(nodeB, ReadAllBytes(bundle.fileList[1].stream));
            Assert.Equal(1L, lazyStream.DecompressedBlockReadCount);

            Assert.Equal(nodeA, ReadAllBytes(bundle.fileList[0].stream));
            Assert.Equal(2L, lazyStream.DecompressedBlockReadCount);
        }

        [Fact]
        public void ObfuscatedBundleProfile_JsonRoundTripAndValidation_WorkAndRejectInvalidMaterial()
        {
            var original = CreateSyntheticProfileA("synthetic-json-profile");
            string json = JsonSerializer.Serialize(original);
            var roundTripped = JsonSerializer.Deserialize<ObfuscatedBundleProfile>(json);

            Assert.NotNull(roundTripped);
            Assert.True(roundTripped!.Validate(out string? error), error);
            Assert.Equal(original.Id, roundTripped.Id);
            Assert.Equal(original.Size64Xor, roundTripped.Size64Xor);

            var cipherOriginal = original.GetOrCreateBlockCipher();
            var cipherRoundTripped = roundTripped.GetOrCreateBlockCipher();
            Assert.NotNull(cipherOriginal);
            Assert.NotNull(cipherRoundTripped);
            Assert.Equal(cipherOriginal!.Keystream.ToArray(), cipherRoundTripped!.Keystream.ToArray());

            var invalidSBox = original.Clone();
            invalidSBox.SBox256 = null;
            invalidSBox.SBox256Hex = "010203";
            Assert.False(invalidSBox.Validate(out string? sboxErr));
            Assert.Contains("sBox256", sboxErr, StringComparison.OrdinalIgnoreCase);

            var invalidRotate = original.Clone();
            invalidRotate.RotateLeftBits = 20;
            Assert.False(invalidRotate.Validate(out _));

            var invalidHeader = original.Clone();
            invalidHeader.CompactHeaderSize = 32;
            Assert.False(invalidHeader.Validate(out _));
        }

        [Fact]
        public void ObfuscatedBundleRegistry_DoesNotInterceptPlaintextUnityFsOrCorruptPreamble()
        {
            var profile = CreateSyntheticProfileA("synthetic-isolation");
            using var reg = ObfuscatedBundleRegistry.RegisterProfile(profile);

            // Standard plaintext UnityFS header must never match obfuscated reader.
            byte[] plaintextPrefix = new byte[64];
            Encoding.ASCII.GetBytes("UnityFS\0").CopyTo(plaintextPrefix, 0);
            Assert.False(ObfuscatedBundleRegistry.TryMatchHeader(plaintextPrefix, plaintextPrefix.Length, out _));

            // Random non-matching bytes fail closed as ResourceFile without throwing.
            byte[] randomBytes = CreateDeterministicBytes(128, seed: 0xEF);
            using var ms = new MemoryStream(randomBytes, writable: false);
            using var reader = new FileReader("unknown_blob.bin", ms);
            Assert.Equal(FileType.ResourceFile, reader.FileType);
        }

        private static ObfuscatedBundleProfile CreateSyntheticProfileA(string id, bool encryptUncompressed = false)
        {
            byte[] sBox = CreateSyntheticBijectiveSBox(multiplier: 73, offset: 29);
            byte[] key = CreateDeterministicBytes(16, seed: 0x10);
            byte[] iv = CreateDeterministicBytes(16, seed: 0xB0);

            return new ObfuscatedBundleProfile
            {
                Id = id,
                Description = "Synthetic LayoutA test profile",
                DefaultUnityVersion = "5.x.x",
                DefaultUnityRevision = "2021.3.40f1",
                PreambleFormula = ObfuscatedPreambleFormula.ShiftLeftRotateRight,
                PreambleXor0 = 0x13579BDFu,
                PreambleXor1 = 0x2468ACE0u,
                PreambleShiftLeft = 2,
                PreambleRotateBits = 14,
                HeaderLayout = ObfuscatedHeaderFieldLayout.LayoutA,
                CompactHeaderSize = 40,
                ExtendedHeaderSize = 48,
                ExtendedHeaderEncFlagThreshold = 7,
                RotateLeftBits = 14,
                Size32HalfXor = 0x5A3C,
                Size32Xor = 0x11223344u,
                Size64HalfXor = 0x0F1E2D3Cu,
                Size64Xor = 0x0102030405060708UL,
                FlagsXor = 0x00A55A00u,
                CountLittleEndianXor = true,
                BlockCountRawXor = 0x33445566u,
                BlockCountXor = 0x00001234u,
                BlockFlagsRawXor = 0x4242,
                BlockFlagsXor = 0x1991,
                NodeCountRawXor = 0x778899AAu,
                NodeCountXor = 0x00005678u,
                NodeFlagsRawXor = 0x12344321u,
                NodeFlagsXor = 0x00ABCDEFu,
                PathMaskMode = ObfuscatedPathMaskMode.IndexXorMask,
                PathXorMask = 0x5D,
                CompressedBlockCodecId = InterleavedLz4BlockCodec.DefaultCodecId,
                StorageCodecKind = ObfuscatedStorageCodecKind.InterleavedBigEndianLz4,
                EncryptUncompressedBlocks = encryptUncompressed,
                SBox256Hex = Convert.ToHexString(sBox),
                Key16Hex = Convert.ToHexString(key),
                Iv16Hex = Convert.ToHexString(iv),
                FeedbackXor64 = 0x1020304050607080UL
            };
        }

        private static ObfuscatedBundleProfile CreateSyntheticProfileB(string id)
        {
            byte[] sBox = CreateSyntheticBijectiveSBox(multiplier: 113, offset: 67);
            byte[] key = CreateDeterministicBytes(16, seed: 0x33);
            byte[] iv = CreateDeterministicBytes(16, seed: 0xC4);

            return new ObfuscatedBundleProfile
            {
                Id = id,
                Description = "Synthetic LayoutB test profile",
                DefaultUnityVersion = "5.x.x",
                DefaultUnityRevision = "2022.3.12f1",
                PreambleFormula = ObfuscatedPreambleFormula.RotateRightShiftLeft16,
                PreambleXor0 = 0x9E3779B9u,
                PreambleXor1 = 0x7F4A7C15u,
                PreambleRotateBits = 5,
                HeaderLayout = ObfuscatedHeaderFieldLayout.LayoutB,
                CompactHeaderSize = 40,
                ExtendedHeaderSize = 48,
                ExtendedHeaderEncFlagThreshold = 7,
                RotateLeftBits = 3,
                Size32HalfXor = 0x3C5A,
                Size32Xor = 0x55667788u,
                Size64HalfXor = 0x87654321u,
                Size64Xor = 0x1122334455667788UL,
                FlagsXor = 0x005AA500u,
                CountLittleEndianXor = false,
                BlockCountRawXor = 0xA1B2C3D4u,
                BlockCountXor = 0x00004321u,
                BlockFlagsRawXor = 0x2424,
                BlockFlagsXor = 0x8118,
                NodeCountRawXor = 0xD4C3B2A1u,
                NodeCountXor = 0x00008765u,
                NodeFlagsRawXor = 0x43211234u,
                NodeFlagsXor = 0x00FEDCBAu,
                PathMaskMode = ObfuscatedPathMaskMode.ConstantMask,
                PathXorMask = 0xA7,
                CompressedBlockCodecId = InterleavedLz4BlockCodec.DefaultCodecId,
                StorageCodecKind = ObfuscatedStorageCodecKind.SwappedNibbleBigEndianLz4,
                SBox256Hex = Convert.ToHexString(sBox),
                Key16Hex = Convert.ToHexString(key),
                Iv16Hex = Convert.ToHexString(iv),
                FeedbackXor64 = 0x8877665544332211UL
            };
        }

        private static byte[] BuildSyntheticObfuscatedBundle(
            ObfuscatedBundleProfile profile,
            IReadOnlyList<(string Path, uint Flags, byte[] Data)> nodes,
            IReadOnlyList<(int BlockSize, int CodecId)> blockSpecs,
            uint encFlags,
            bool blocksInfoAtEnd,
            bool needPaddingAtStart)
        {
            var cipher = profile.GetOrCreateBlockCipher();
            var variantLayout = profile.StorageCodecKind switch
            {
                ObfuscatedStorageCodecKind.InterleavedBigEndianLz4 => Lz4VariantTokenLayout.InterleavedBigEndian,
                ObfuscatedStorageCodecKind.SwappedNibbleBigEndianLz4 => Lz4VariantTokenLayout.SwappedNibbleBigEndian,
                _ => Lz4VariantTokenLayout.Standard
            };

            // Concatenate node payloads into the unified uncompressed stream.
            using var uncompStream = new MemoryStream();
            var dirNodes = new BundleFile.Node[nodes.Count];
            for (int i = 0; i < nodes.Count; i++)
            {
                dirNodes[i] = new BundleFile.Node
                {
                    path = nodes[i].Path,
                    flags = nodes[i].Flags,
                    offset = uncompStream.Length,
                    size = nodes[i].Data.Length
                };
                uncompStream.Write(nodes[i].Data, 0, nodes[i].Data.Length);
            }
            byte[] fullUncomp = uncompStream.ToArray();

            // Slice into storage blocks, compress, and apply scatter-OFB cipher.
            var blocks = new BundleFile.StorageBlock[blockSpecs.Count];
            using var blocksPayload = new MemoryStream();
            int offset = 0;
            for (int i = 0; i < blockSpecs.Count; i++)
            {
                int blockSize = blockSpecs[i].BlockSize;
                int codecId = blockSpecs[i].CodecId;
                ReadOnlySpan<byte> plainSlice = fullUncomp.AsSpan(offset, blockSize);
                offset += blockSize;

                byte[] encodedBlock;
                if (codecId == (int)CompressionType.None)
                {
                    encodedBlock = plainSlice.ToArray();
                    if (profile.EncryptUncompressedBlocks)
                    {
                        cipher?.TransformInPlace(encodedBlock);
                    }
                }
                else if (codecId == profile.CompressedBlockCodecId && profile.StorageCodecKind != ObfuscatedStorageCodecKind.StandardLz4)
                {
                    encodedBlock = InterleavedLz4BlockCodec.Compress(plainSlice, variantLayout);
                    cipher?.TransformInPlace(encodedBlock);
                }
                else if (codecId == (int)CompressionType.Lz4 || codecId == (int)CompressionType.Lz4HC)
                {
                    byte[] lz4Buf = new byte[LZ4Codec.MaximumOutputSize(blockSize)];
                    int written = LZ4Codec.Encode(plainSlice, lz4Buf, LZ4Level.L00_FAST);
                    encodedBlock = lz4Buf.AsSpan(0, written).ToArray();
                    cipher?.TransformInPlace(encodedBlock);
                }
                else
                {
                    throw new NotSupportedException($"Unsupported synthetic test block codec {codecId}.");
                }

                blocks[i] = new BundleFile.StorageBlock
                {
                    uncompressedSize = (uint)blockSize,
                    compressedSize = (uint)encodedBlock.Length,
                    flags = (StorageBlockFlags)codecId
                };
                blocksPayload.Write(encodedBlock, 0, encodedBlock.Length);
            }
            Assert.Equal(fullUncomp.Length, offset);

            // Build obfuscated blocksInfo + directoryInfo table, LZ4-compress and scatter-OFB encrypt it.
            byte[] rawTable = EncodeSyntheticBlocksAndDirectoryTable(profile, blocks, dirNodes);
            byte[] compTableBuf = new byte[LZ4Codec.MaximumOutputSize(rawTable.Length)];
            int compTableLen = LZ4Codec.Encode(rawTable, compTableBuf, LZ4Level.L00_FAST);
            byte[] compTable = compTableBuf.AsSpan(0, compTableLen).ToArray();
            cipher?.TransformInPlace(compTable);

            int headerLen = encFlags < profile.ExtendedHeaderEncFlagThreshold
                ? profile.CompactHeaderSize
                : profile.ExtendedHeaderSize;

            var archiveFlags = ArchiveFlags.BlocksAndDirectoryInfoCombined | (ArchiveFlags)CompressionType.Lz4;
            if (blocksInfoAtEnd)
            {
                archiveFlags |= ArchiveFlags.BlocksInfoAtTheEnd;
            }
            if (needPaddingAtStart)
            {
                archiveFlags |= ArchiveFlags.BlockInfoNeedPaddingAtStart;
            }

            long prePadPos = blocksInfoAtEnd ? headerLen : headerLen + compTable.Length;
            long paddedPos = needPaddingAtStart ? ((prePadPos + 15L) & ~15L) : prePadPos;
            int padBytes = (int)(paddedPos - prePadPos);

            long totalSize = blocksInfoAtEnd
                ? paddedPos + blocksPayload.Length + compTable.Length
                : paddedPos + blocksPayload.Length;

            byte[] headerBytes = EncodeSyntheticHeader(
                profile,
                w0: 0x12345678u,
                bundleSize: totalSize,
                compressedBlocksInfoSize: (uint)compTable.Length,
                uncompressedBlocksInfoSize: (uint)rawTable.Length,
                encFlags: encFlags,
                archiveFlags: archiveFlags);

            using var outStream = new MemoryStream((int)totalSize);
            outStream.Write(headerBytes, 0, headerBytes.Length);
            if (!blocksInfoAtEnd)
            {
                outStream.Write(compTable, 0, compTable.Length);
            }
            if (padBytes > 0)
            {
                outStream.Write(new byte[padBytes], 0, padBytes);
            }
            blocksPayload.Position = 0;
            blocksPayload.CopyTo(outStream);
            if (blocksInfoAtEnd)
            {
                outStream.Write(compTable, 0, compTable.Length);
            }

            Assert.Equal(totalSize, outStream.Length);
            return outStream.ToArray();
        }

        private static byte[] EncodeSyntheticHeader(
            ObfuscatedBundleProfile profile,
            uint w0,
            long bundleSize,
            uint compressedBlocksInfoSize,
            uint uncompressedBlocksInfoSize,
            uint encFlags,
            ArchiveFlags archiveFlags)
        {
            int headerLen = encFlags < profile.ExtendedHeaderEncFlagThreshold
                ? profile.CompactHeaderSize
                : profile.ExtendedHeaderSize;
            byte[] buf = new byte[headerLen];
            int rot = profile.RotateLeftBits;

            uint w1 = ObfuscatedBundleReader.ComputeExpectedPreambleWord1(w0, profile);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), w0);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), w1);

            (ushort num, ushort num2) = EncodeSplitUInt32(compressedBlocksInfoSize, profile.Size32HalfXor, rot, profile.Size32Xor);
            (ushort num3, ushort num4) = EncodeSplitUInt32(uncompressedBlocksInfoSize, profile.Size32HalfXor, rot, profile.Size32Xor);
            (uint num8, uint num9) = EncodeSplitUInt64((ulong)bundleSize, profile.Size64HalfXor, rot, profile.Size64Xor);

            const uint num6 = 0x5A3C96E1u;
            uint num7 = encFlags ^ num6;
            uint num5 = (uint)archiveFlags ^ num6 ^ profile.FlagsXor;

            if (profile.HeaderLayout == ObfuscatedHeaderFieldLayout.LayoutA)
            {
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), num2);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(10, 4), num6);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(14, 4), num7);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(18, 4), num9);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(22, 4), num5);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(26, 2), num3);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(28, 4), 0u);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(32, 2), num4);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(34, 4), num8);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(38, 2), num);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), num5);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), num3);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), num);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(16, 4), 0u);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(20, 2), num4);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(22, 4), num7);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(26, 4), num8);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), num2);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(32, 4), num6);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(36, 4), num9);
            }

            return buf;
        }

        private static byte[] EncodeSyntheticBlocksAndDirectoryTable(
            ObfuscatedBundleProfile profile,
            BundleFile.StorageBlock[] blocks,
            BundleFile.Node[] nodes)
        {
            using var ms = new MemoryStream();
            int rot = profile.RotateLeftBits;

            WriteObfuscatedCount(ms, (uint)blocks.Length, profile.CountLittleEndianXor, profile.BlockCountRawXor, rot, profile.BlockCountXor);

            for (int i = 0; i < blocks.Length; i++)
            {
                var b = blocks[i];
                (ushort uHiUncomp, ushort uLoUncomp) = EncodeSplitUInt32(b.uncompressedSize, profile.Size32HalfXor, rot, profile.Size32Xor);
                (ushort uHiComp, ushort uLoComp) = EncodeSplitUInt32(b.compressedSize, profile.Size32HalfXor, rot, profile.Size32Xor);
                ushort flagsRaw = EncodeSplitUInt16Flags((ushort)b.flags, uLoUncomp, profile.BlockFlagsRawXor, rot, profile.BlockFlagsXor);

                if (profile.HeaderLayout == ObfuscatedHeaderFieldLayout.LayoutA)
                {
                    WriteU16BE(ms, uHiUncomp); // u0
                    WriteU16BE(ms, uHiComp);   // u1
                    WriteU16BE(ms, uLoUncomp); // u2
                    WriteU16BE(ms, flagsRaw);  // flagsRaw
                    WriteU16BE(ms, uLoComp);   // u4
                }
                else
                {
                    WriteU16BE(ms, flagsRaw);  // flagsRaw
                    WriteU16BE(ms, uLoComp);   // u0
                    WriteU16BE(ms, uLoUncomp); // u1
                    WriteU16BE(ms, uHiUncomp); // u2
                    WriteU16BE(ms, uHiComp);   // u3
                }
            }

            WriteObfuscatedCount(ms, (uint)nodes.Length, profile.CountLittleEndianXor, profile.NodeCountRawXor, rot, profile.NodeCountXor);

            for (int i = 0; i < nodes.Length; i++)
            {
                var n = nodes[i];
                (uint offHi, uint offLo) = EncodeSplitUInt64((ulong)n.offset, profile.Size64HalfXor, rot, profile.Size64Xor);
                (uint szHi, uint szLo) = EncodeSplitUInt64((ulong)n.size, profile.Size64HalfXor, rot, profile.Size64Xor);

                if (profile.HeaderLayout == ObfuscatedHeaderFieldLayout.LayoutA)
                {
                    uint x6 = szHi;
                    uint x7 = offLo;
                    uint x8 = offHi;
                    uint x9 = szLo;
                    uint x5 = EncodeSplitUInt32CountWord(n.flags ^ x6, rot, profile.NodeFlagsXor);
                    uint rawX5 = x5 ^ profile.NodeFlagsRawXor;

                    WriteU32BE(ms, rawX5);
                    WriteU32BE(ms, x6);
                    WriteU32BE(ms, x7);
                    WriteU32BE(ms, x8);
                    WriteMaskedNullTerminatedPath(ms, n.path, profile.PathMaskMode, profile.PathXorMask);
                    WriteU32BE(ms, x9);
                }
                else
                {
                    uint x5 = offLo;
                    uint x6 = szLo;
                    uint x7 = offHi;
                    uint x9 = szHi;
                    uint x8 = EncodeSplitUInt32CountWord(n.flags ^ x6, rot, profile.NodeFlagsXor);
                    uint rawX8 = x8 ^ profile.NodeFlagsRawXor;

                    WriteU32BE(ms, x5);
                    WriteU32BE(ms, x6);
                    WriteU32BE(ms, x7);
                    WriteMaskedNullTerminatedPath(ms, n.path, profile.PathMaskMode, profile.PathXorMask);
                    WriteU32BE(ms, rawX8);
                    WriteU32BE(ms, x9);
                }
            }

            return ms.ToArray();
        }

        private static (ushort Hi, ushort Lo) EncodeSplitUInt32(uint value, ushort halfXor, int rotLeftBits, uint finalXor)
        {
            uint combined = BitOperations.RotateRight(value ^ finalXor, rotLeftBits);
            ushort lo = (ushort)combined;
            ushort hi = (ushort)(combined >> 16);
            ushort hiField = (ushort)(hi ^ lo ^ halfXor);
            return (hiField, lo);
        }

        private static (uint Hi, uint Lo) EncodeSplitUInt64(ulong value, uint halfXor, int rotLeftBits, ulong finalXor)
        {
            ulong combined = BitOperations.RotateRight(value ^ finalXor, rotLeftBits);
            uint lo = (uint)combined;
            uint hi = (uint)(combined >> 32);
            uint hiField = hi ^ lo ^ halfXor;
            return (hiField, lo);
        }

        private static uint EncodeSplitUInt32CountWord(uint value, int rotLeftBits, uint finalXor)
        {
            uint combined = BitOperations.RotateRight(value ^ finalXor, rotLeftBits);
            ushort lo = (ushort)combined;
            ushort hi = (ushort)((ushort)(combined >> 16) ^ lo);
            return ((uint)hi << 16) | lo;
        }

        private static ushort EncodeSplitUInt16Flags(ushort value, ushort saltLo, ushort rawXor, int rotLeftBits, ushort finalXor)
        {
            ushort rotated = (ushort)(value ^ saltLo ^ finalXor);
            int shift = rotLeftBits & 15;
            ushort combined = shift == 0 ? rotated : (ushort)((rotated >> shift) | (rotated << (16 - shift)));
            byte lo = (byte)combined;
            byte hi = (byte)((byte)(combined >> 8) ^ lo);
            ushort unmasked = (ushort)(((ushort)hi << 8) | lo);
            return (ushort)(unmasked ^ rawXor);
        }

        private static void WriteObfuscatedCount(
            Stream dst,
            uint value,
            bool littleEndianXor,
            uint rawXor,
            int rotLeftBits,
            uint finalXor)
        {
            uint word = EncodeSplitUInt32CountWord(value, rotLeftBits, finalXor);
            Span<byte> buf = stackalloc byte[4];
            if (littleEndianXor)
            {
                uint leVal = BinaryPrimitives.ReverseEndianness(word) ^ rawXor;
                BinaryPrimitives.WriteUInt32LittleEndian(buf, leVal);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(buf, word ^ rawXor);
            }
            dst.Write(buf);
        }

        private static void WriteMaskedNullTerminatedPath(
            Stream dst,
            string path,
            ObfuscatedPathMaskMode mode,
            byte xorMask)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(path);
            for (int i = 0; i < utf8.Length; i++)
            {
                byte b = utf8[i];
                if (mode == ObfuscatedPathMaskMode.IndexXorMask)
                {
                    b = (byte)(b ^ ((i ^ xorMask) & 0xFF));
                }
                else if (mode == ObfuscatedPathMaskMode.ConstantMask)
                {
                    b = (byte)(b ^ xorMask);
                }
                dst.WriteByte(b);
            }
            dst.WriteByte(0);
        }

        private static void WriteU16BE(Stream dst, ushort val)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, val);
            dst.Write(b);
        }

        private static void WriteU32BE(Stream dst, uint val)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, val);
            dst.Write(b);
        }

        private static byte[] CreateSyntheticBijectiveSBox(int multiplier, int offset)
        {
            // Odd multiplier modulo 256 guarantees a full bijective permutation of 0..255.
            byte[] sBox = new byte[256];
            for (int i = 0; i < 256; i++)
            {
                sBox[i] = (byte)((i * multiplier + offset) & 0xFF);
            }
            return sBox;
        }

        private static byte[] CreateDeterministicBytes(int length, byte seed)
        {
            byte[] data = new byte[length];
            uint state = (uint)(seed * 0x9E3779B9u + 0x12345u);
            for (int i = 0; i < length; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                data[i] = (byte)(state & 0xFF);
            }
            return data;
        }

        private static byte[] BuildRepeatingBytes(int length, byte[] pattern)
        {
            byte[] data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                data[i] = pattern[i % pattern.Length];
            }
            return data;
        }

        private static byte[] BuildLongDistanceStructuredPayload(int length)
        {
            byte[] data = new byte[length];
            byte[] chunkA = CreateDeterministicBytes(128, seed: 0x61);
            byte[] chunkB = CreateDeterministicBytes(64, seed: 0x62);
            int pos = 0;
            int blockIndex = 0;
            while (pos < length)
            {
                byte[] src = (blockIndex % 5) switch
                {
                    0 => chunkA,
                    3 => chunkB,
                    _ => CreateDeterministicBytes(Math.Min(192, length - pos), seed: (byte)(blockIndex & 0xFF))
                };
                int copy = Math.Min(src.Length, length - pos);
                Buffer.BlockCopy(src, 0, data, pos, copy);
                pos += copy;
                blockIndex++;
            }
            return data;
        }

        private static byte[] ReadAllBytes(Stream s)
        {
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        /// <summary>
        /// Independent textbook step-by-step custom-S-Box AES-128 OFB reference implementation
        /// used strictly to cross-check <see cref="ScatterOfbBlockCipher"/> bit-for-bit.
        /// </summary>
        private static byte[] ComputeIndependentStepByStepOfbKeystream(
            byte[] sBox,
            byte[] key,
            byte[] iv,
            ulong feedbackXor)
        {
            byte[] rcon = { 0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1B, 0x36 };
            byte[][] rk = new byte[11][];
            rk[0] = (byte[])key.Clone();
            for (int r = 1; r <= 10; r++)
            {
                rk[r] = new byte[16];
                rk[r][0] = (byte)(rk[r - 1][0] ^ sBox[rk[r - 1][13]] ^ rcon[r - 1]);
                rk[r][1] = (byte)(rk[r - 1][1] ^ sBox[rk[r - 1][14]]);
                rk[r][2] = (byte)(rk[r - 1][2] ^ sBox[rk[r - 1][15]]);
                rk[r][3] = (byte)(rk[r - 1][3] ^ sBox[rk[r - 1][12]]);
                for (int i = 4; i < 16; i++)
                {
                    rk[r][i] = (byte)(rk[r - 1][i] ^ rk[r][i - 4]);
                }
            }

            static byte GfMul(byte a, byte b)
            {
                byte p = 0;
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((b & 1) != 0) p ^= a;
                    bool hi = (a & 0x80) != 0;
                    a <<= 1;
                    if (hi) a ^= 0x1B;
                    b >>= 1;
                }
                return p;
            }

            byte[] keystream = new byte[256];
            byte[] stateIn = (byte[])iv.Clone();

            for (int blk = 0; blk < 16; blk++)
            {
                byte[] st = new byte[16];
                for (int i = 0; i < 16; i++) st[i] = (byte)(stateIn[i] ^ rk[0][i]);

                for (int r = 1; r <= 10; r++)
                {
                    // SubBytes
                    for (int i = 0; i < 16; i++) st[i] = sBox[st[i]];
                    // ShiftRows (column-major 4x4)
                    byte[] shifted = new byte[16];
                    for (int row = 0; row < 4; row++)
                    {
                        for (int col = 0; col < 4; col++)
                        {
                            shifted[col * 4 + row] = st[((col + row) % 4) * 4 + row];
                        }
                    }
                    st = shifted;

                    // MixColumns (rounds 1..9)
                    if (r < 10)
                    {
                        byte[] mixed = new byte[16];
                        for (int col = 0; col < 4; col++)
                        {
                            int c = col * 4;
                            mixed[c + 0] = (byte)(GfMul(st[c + 0], 2) ^ GfMul(st[c + 1], 3) ^ st[c + 2] ^ st[c + 3]);
                            mixed[c + 1] = (byte)(st[c + 0] ^ GfMul(st[c + 1], 2) ^ GfMul(st[c + 2], 3) ^ st[c + 3]);
                            mixed[c + 2] = (byte)(st[c + 0] ^ st[c + 1] ^ GfMul(st[c + 2], 2) ^ GfMul(st[c + 3], 3));
                            mixed[c + 3] = (byte)(GfMul(st[c + 0], 3) ^ st[c + 1] ^ st[c + 2] ^ GfMul(st[c + 3], 2));
                        }
                        st = mixed;
                    }

                    // AddRoundKey
                    for (int i = 0; i < 16; i++) st[i] ^= rk[r][i];
                }

                Buffer.BlockCopy(st, 0, keystream, blk * 16, 16);

                // Custom OFB feedback
                for (int j = 0; j < 16; j++)
                {
                    byte fbByte = (byte)(feedbackXor >> ((j & 7) << 3));
                    byte x = (byte)(st[j] ^ (byte)(31 * j) ^ fbByte);
                    byte rot = (byte)((x << 3) | (x >> 5));
                    stateIn[j] = sBox[rot];
                }
            }

            return keystream;
        }

        private static void ApplyIndependentScatterOfbReference(byte[] data, byte[] keystream256, int stride)
        {
            if (data.Length == 0)
            {
                return;
            }

            if (data.Length <= 256)
            {
                for (int i = 0; i < data.Length; i++)
                {
                    data[i] ^= keystream256[i];
                }
                return;
            }

            int totalStrides = data.Length / stride;
            int strideCount = Math.Min(totalStrides, 256);
            int take = Math.Min(stride, Math.Max(1, 256 / totalStrides));
            int ksPos = 0;
            for (int s = 0; s < strideCount; s++)
            {
                int baseOffset = s * stride;
                for (int k = 0; k < take; k++)
                {
                    data[baseOffset + k] ^= keystream256[ksPos++];
                }
            }
        }
    }
}
