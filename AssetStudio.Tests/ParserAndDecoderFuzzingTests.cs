#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class ParserAndDecoderFuzzingTests
    {
        private const long MaxSingleIterationAllocationBytes = 16L * 1024 * 1024;
        private const long MaxStrictBombAllocationBytes = 4L * 1024 * 1024;
        private const uint KnownVorbisSetupCrc32 = 0xC04A00F0u;
        private const uint TthmMagic = 0x7474686Du;

        // =========================================================================
        // A. BundleFile deterministic fuzzing & resilience
        // =========================================================================

        [Fact]
        public void BundleFile_SeededMutationAndTruncationSweep_AcrossCompressionsAndLayouts_NeverCrashesOrOverAllocates()
        {
            var smallSerialized = SyntheticSerializedFile.BuildTextAssets(
                new[] { (1L, "SeedDoc", new string('A', 256) + "0123456789abcdef") },
                out _);
            var largerPayload = CreateCompressibleBytes(2048, seed: 101);

            var seeds = new (string Label, byte[] Bytes)[]
            {
                ("unityfs_none_inline", BuildUnityFsV6Bundle(
                    new[] { ("CAB-fuzz-none/data.assets", smallSerialized, 4u) },
                    CompressionType.None, CompressionType.None, blocksInfoAtEnd: false, splitBlockSize: 512)),
                ("unityfs_lz4_single", BuildUnityFsV6Bundle(
                    new[] { ("CAB-fuzz-lz4-1/data.assets", smallSerialized, 4u) },
                    CompressionType.Lz4, CompressionType.Lz4, blocksInfoAtEnd: false, splitBlockSize: 2048)),
                ("unityfs_lz4_parallel6", BuildUnityFsV6Bundle(
                    new[] { ("CAB-fuzz-lz4-6/data.bin", largerPayload, 4u) },
                    CompressionType.Lz4, CompressionType.Lz4, blocksInfoAtEnd: false, splitBlockSize: 340)),
                ("unityfs_lz4hc_tail6", BuildUnityFsV6Bundle(
                    new[] { ("CAB-fuzz-lz4hc-tail/data.bin", largerPayload, 4u) },
                    CompressionType.Lz4HC, CompressionType.Lz4HC, blocksInfoAtEnd: true, splitBlockSize: 340)),
                ("unityfs_zstd_custom5", BuildUnityFsV6ZstdBundle("CAB-fuzz-zstd/data.bin", largerPayload, blocksInfoAtEnd: false)),
                ("unityfs_zstd_tail", BuildUnityFsV6ZstdBundle("CAB-fuzz-zstd-tail/data.bin", largerPayload, blocksInfoAtEnd: true)),
                ("unityfs_v7_padded", BuildUnityFsV7PaddedBundle("CAB-fuzz-v7/data.assets", smallSerialized)),
                ("unityfs_v9_offsets", BuildUnityFsV9Bundle("CAB-fuzz-v9/data.assets", smallSerialized)),
                ("unityfs_lzma_real", File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lzma/fixture"))),
                ("unityraw_legacy", BuildLegacyRawBundle("data.assets", smallSerialized)),
            };

            var rng = new SeededRng(0xB007_1001UL);
            int totalMutations = 0;

            foreach (var (label, seedBytes) in seeds)
            {
                bool isLargeRealLzma = label == "unityfs_lzma_real";
                int mutationIterations = isLargeRealLzma ? 40 : 48;
                int truncationIterations = isLargeRealLzma ? 14 : 16;

                // 1) Truncations across header, metadata, and block payloads
                for (int t = 0; t < truncationIterations; t++)
                {
                    int cutLen = t < 8
                        ? Math.Min(seedBytes.Length - 1, 1 + t * 7)
                        : rng.NextInt(1, seedBytes.Length);
                    var mutated = seedBytes.AsSpan(0, cutLen).ToArray();
                    ExerciseBundleMutation(mutated, $"{label}:trunc#{t}(len={cutLen})", rng, isLargeRealLzma);
                    totalMutations++;
                }

                // 2) Seeded structured & random mutations
                for (int m = 0; m < mutationIterations; m++)
                {
                    byte[] mutated = MutateBuffer(seedBytes, rng, bigEndianBias: true);
                    ExerciseBundleMutation(mutated, $"{label}:mut#{m}", rng, isLargeRealLzma);
                    totalMutations++;
                }
            }

            Assert.True(totalMutations >= 550, $"Expected >= 550 bundle mutations, ran {totalMutations}.");
        }

        [Fact]
        public void BundleFile_SubThresholdAllocationBombs_RejectBeforeAllocatingLargeBuffers()
        {
            var tinyPayload = new byte[32];
            for (int i = 0; i < tinyPayload.Length; i++) tinyPayload[i] = (byte)(i * 7 + 3);
            var tinyZstdLike = new byte[32];
            BinaryPrimitives.WriteUInt32LittleEndian(tinyZstdLike, 0xFD2FB528u);

            // 190 MiB is strictly below BundleFile.LowMemoryThreshold (200 MiB), so a naive MemoryStream(uncompressedSizeSum)
            // would allocate 190 MiB upfront before validating block streams or expansion ratios.
            const uint subThreshold190MiB = 190u * 1024u * 1024u;
            const uint blocksInfo100MiB = 100u * 1024u * 1024u;

            var bombs = new (string Name, byte[] Bytes)[]
            {
                ("blocksInfo_lz4_100MiB", BuildUnityFsV6RawHeader(
                    128, (uint)tinyPayload.Length, blocksInfo100MiB,
                    ArchiveFlags.BlocksAndDirectoryInfoCombined | (ArchiveFlags)CompressionType.Lz4,
                    tinyPayload)),
                ("blocksInfo_lzma_100MiB", BuildUnityFsV6RawHeader(
                    128, (uint)tinyPayload.Length, blocksInfo100MiB,
                    ArchiveFlags.BlocksAndDirectoryInfoCombined | (ArchiveFlags)CompressionType.Lzma,
                    Concat(new byte[] { 0x5D, 0x00, 0x10, 0x00, 0x00 }, tinyPayload.AsSpan(5).ToArray()))),
                ("blocksInfo_zstd_100MiB", BuildUnityFsV6RawHeader(
                    128, (uint)tinyZstdLike.Length, blocksInfo100MiB,
                    ArchiveFlags.BlocksAndDirectoryInfoCombined | (ArchiveFlags)5,
                    tinyZstdLike)),
                ("block_none_190MiB_truncated", BuildSingleBlockBundle(
                    subThreshold190MiB, subThreshold190MiB, (StorageBlockFlags)CompressionType.None, tinyPayload)),
                ("block_lz4_190MiB", BuildSingleBlockBundle(
                    subThreshold190MiB, (uint)tinyPayload.Length, (StorageBlockFlags)CompressionType.Lz4, tinyPayload)),
                ("block_zstd_190MiB", BuildSingleBlockBundle(
                    subThreshold190MiB, (uint)tinyZstdLike.Length, (StorageBlockFlags)5, tinyZstdLike)),
                ("block_lzma_190MiB_truncated", BuildSingleBlockBundle(
                    subThreshold190MiB, 1024u * 1024u, (StorageBlockFlags)CompressionType.Lzma,
                    Concat(new byte[] { 0x5D, 0x00, 0x10, 0x00, 0x00 }, tinyPayload))),
                // Small 512-byte LZMA block declaring a 100 MiB dictionary window in its 5-byte LZMA properties
                ("block_lzma_smallOut_100MiBDict", BuildSingleBlockBundle(
                    512u, 32u, (StorageBlockFlags)CompressionType.Lzma,
                    BuildLzmaHeaderWithDict(100u * 1024u * 1024u, 32))),
            };

            foreach (var (name, bytes) in bombs)
            {
                // Warm-up type initialization before measuring strict allocation delta
                long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                Exception? caught = null;
                try
                {
                    using var ms = new MemoryStream(bytes, writable: false);
                    using var reader = new FileReader(name + ".bundle", ms);
                    using var bundle = new BundleFile(reader, decompressionCache: null, allowParallelDecompression: true);
                }
                catch (Exception ex)
                {
                    caught = ex;
                }
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;

                Assert.NotNull(caught);
                AssertControlledParserException(caught!, name);
                Assert.True(
                    allocDelta < MaxStrictBombAllocationBytes,
                    $"Bundle bomb '{name}' allocated {allocDelta:N0} bytes (budget {MaxStrictBombAllocationBytes:N0}).");
            }
        }

        [Fact]
        public void BundleFile_AssetsManagerLoadFiles_CorruptedSiblingsNeverBlockValidBundle()
        {
            var tempDir = CreateTempDir("bundle_isolation");
            try
            {
                var corruptSeedBundle = BuildUnityFsV6Bundle(
                    new[] { ("CAB-corrupt-seed/corrupt_seed.assets", SyntheticSerializedFile.BuildTextAssets(new[] { (70L, "CorruptSeedAsset", "corrupt seed") }, out _), 4u) },
                    CompressionType.Lz4, CompressionType.Lz4, blocksInfoAtEnd: false, splitBlockSize: 512);
                var validBundle = BuildUnityFsV6Bundle(
                    new[] { ("CAB-healthy/valid_survivor.assets", SyntheticSerializedFile.BuildTextAssets(new[] { (77L, "ValidSurvivorAsset", "survived sibling corruption") }, out _), 4u) },
                    CompressionType.Lz4, CompressionType.Lz4, blocksInfoAtEnd: false, splitBlockSize: 512);

                var rng = new SeededRng(0x51B1_2026UL);
                var paths = new List<string>();
                for (int i = 0; i < 12; i++)
                {
                    byte[] corrupted = i % 3 == 0
                        ? corruptSeedBundle.AsSpan(0, Math.Max(8, rng.NextInt(8, corruptSeedBundle.Length - 1))).ToArray()
                        : MutateBuffer(corruptSeedBundle, rng, bigEndianBias: true);
                    var badPath = Path.Combine(tempDir, $"corrupt_{i:D2}.bundle");
                    File.WriteAllBytes(badPath, corrupted);
                    paths.Add(badPath);
                }

                var goodPath = Path.Combine(tempDir, "valid_survivor.bundle");
                File.WriteAllBytes(goodPath, validBundle);
                paths.Add(goodPath);

                // Eager mode
                using (var eager = new AssetsManager { LazyLoading = false })
                {
                    var ex = Record.Exception(() => eager.LoadFiles(paths.ToArray()));
                    Assert.Null(ex);
                    var survivor = Assert.Single(eager.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>(), t => t.m_Name == "ValidSurvivorAsset");
                    Assert.Equal("survived sibling corruption", Encoding.UTF8.GetString(survivor.m_Script));
                }

                // Lazy mode
                using (var lazy = new AssetsManager { LazyLoading = true })
                {
                    var ex = Record.Exception(() => lazy.LoadFiles(paths.ToArray()));
                    Assert.Null(ex);
                    var handle = Assert.Single(lazy.ProjectIndex.GetHandles(), h => h.Name == "ValidSurvivorAsset");
                    var resolved = Assert.IsType<TextAsset>(lazy.ResolveHandle(handle));
                    Assert.Equal("survived sibling corruption", Encoding.UTF8.GetString(resolved.m_Script));
                }
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // =========================================================================
        // B. SerializedFile deterministic fuzzing (formats 17, 21, 22, 23, 28)
        // =========================================================================

        [Fact]
        public void SerializedFile_SeededMutationAndTruncationSweep_AcrossFormats17To28_NeverCrashesOrOverAllocates()
        {
            var seeds = new List<(string Label, byte[] Bytes)>
            {
                ("sf_v17_synthetic", BuildSyntheticSerializedFile(version: 17, unityVersion: "2018.4.36f1")),
                ("sf_v21_synthetic", BuildSyntheticSerializedFile(version: 21, unityVersion: "2019.4.40f1")),
                ("sf_v22_synthetic", BuildSyntheticSerializedFile(version: 22, unityVersion: "2022.3.20f1")),
                ("sf_v23_tthm", BuildSyntheticFormat23SerializedFile()),
                ("sf_v28_shared", BuildSyntheticFormat28SharedTypeTreesFile()),
                ("sf_v21_real_2019_4", ExtractFirstSerializedFileFromBundle("2019.4/fixture/StandaloneWindows64/lz4/fixture")),
                ("sf_v22_real_2022_3", ExtractFirstSerializedFileFromBundle("2022.3/fixture/StandaloneWindows64/lz4/fixture")),
                ("sf_v23_real_6000_5", ExtractFirstSerializedFileFromBundle("6000.5/fixture/StandaloneWindows64/lz4/fixture")),
                ("sf_v28_real_7000_0", ExtractFirstSerializedFileFromBundle("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture")),
            };

            var rng = new SeededRng(0x5F28_7777UL);
            int totalMutations = 0;

            foreach (var (label, seedBytes) in seeds)
            {
                bool isReal = label.Contains("_real_", StringComparison.Ordinal);
                int truncCount = isReal ? 12 : 16;
                int mutCount = isReal ? 36 : 48;

                // 1) Truncations across header and metadata sections
                for (int t = 0; t < truncCount; t++)
                {
                    int cutLen = t < 8
                        ? Math.Min(seedBytes.Length - 1, 4 + t * 8)
                        : rng.NextInt(1, Math.Min(seedBytes.Length, 4096));
                    ExerciseSerializedFileMutation(seedBytes.AsSpan(0, cutLen).ToArray(), $"{label}:trunc#{t}(len={cutLen})");
                    totalMutations++;
                }

                // 2) Targeted header / endianness / version / count mutations
                var targetedCases = BuildTargetedSerializedFileMutations(seedBytes, label);
                foreach (var (caseName, mutated) in targetedCases)
                {
                    ExerciseSerializedFileMutation(mutated, $"{label}:{caseName}");
                    totalMutations++;
                }

                // 3) Seeded random & structured byte mutations focused on header/metadata
                for (int m = 0; m < mutCount; m++)
                {
                    int focusWindow = Math.Min(seedBytes.Length, isReal ? 4096 : seedBytes.Length);
                    byte[] mutated = MutateBuffer(seedBytes, rng, bigEndianBias: m % 3 == 0, maxOffsetExclusive: focusWindow);
                    ExerciseSerializedFileMutation(mutated, $"{label}:mut#{m}");
                    totalMutations++;
                }
            }

            Assert.True(totalMutations >= 500, $"Expected >= 500 SerializedFile mutations, ran {totalMutations}.");
        }

        [Fact]
        public void SerializedFile_PerObjectFailureIsolation_HealthySiblingsSurviveCorruptedObjectPayloads()
        {
            var healthyA = EncodeTextAssetBlob("AlphaHealthy", "alpha-ok");
            var corruptShort = new byte[] { 0xFF, 0xFF, 0xFF, 0x7F }; // huge string length / truncated
            var healthyB = EncodeTextAssetBlob("BetaHealthy", "beta-ok");

            // Build Format 22 file with 5 objects:
            //   1: healthyA
            //   2: negative byteStart (-128 relative to dataOffset -> before start of file)
            //   3: absurd byteStart (long.MaxValue - 1024)
            //   4: truncated byteSize (claims 4096 bytes at EOF)
            //   5: healthyB
            byte[] sfBytes = BuildFormat22MultiObjectIsolationFile(healthyA, corruptShort, healthyB);

            // Direct ObjectReader checks on the 3 corrupted objects must throw controlled EndOfStreamException/InvalidDataException (NEVER ArgumentOutOfRangeException)
            using (var ms = new MemoryStream(sfBytes, writable: false))
            using (var fr = new FileReader("isolation.assets", ms))
            {
                var sf = new SerializedFile(fr, new AssetsManager());
                Assert.Equal(5, sf.m_Objects.Count);

                foreach (int badIdx in new[] { 1, 2, 3 })
                {
                    var objReader = new ObjectReader(sf.reader, sf, sf.m_Objects[badIdx]);
                    var ex = Record.Exception(() =>
                    {
                        objReader.Reset();
                        AssetsManager.CreateObjectFromReader(objReader);
                    });
                    Assert.NotNull(ex);
                    AssertControlledParserException(ex!, $"corrupt_obj_{badIdx}");
                }
            }

            // AssetsManager (eager & lazy) must load both AlphaHealthy and BetaHealthy intact!
            var tempDir = CreateTempDir("sf_obj_isolation");
            try
            {
                var path = Path.Combine(tempDir, "multi_obj_isolation.assets");
                File.WriteAllBytes(path, sfBytes);

                using (var eager = new AssetsManager { LazyLoading = false })
                {
                    var ex = Record.Exception(() => eager.LoadFiles(path));
                    Assert.Null(ex);
                    var texts = eager.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>().ToDictionary(t => t.m_Name, t => Encoding.UTF8.GetString(t.m_Script));
                    Assert.Equal("alpha-ok", texts["AlphaHealthy"]);
                    Assert.Equal("beta-ok", texts["BetaHealthy"]);
                }

                using (var lazy = new AssetsManager { LazyLoading = true })
                {
                    var ex = Record.Exception(() => lazy.LoadFiles(path));
                    Assert.Null(ex);
                    var handles = lazy.ProjectIndex.GetHandles().ToList();
                    var alpha = Assert.IsType<TextAsset>(lazy.ResolveHandle(Assert.Single(handles, h => h.PathID == 101)));
                    var beta = Assert.IsType<TextAsset>(lazy.ResolveHandle(Assert.Single(handles, h => h.PathID == 105)));
                    Assert.Equal("alpha-ok", Encoding.UTF8.GetString(alpha.m_Script));
                    Assert.Equal("beta-ok", Encoding.UTF8.GetString(beta.m_Script));
                    Assert.Null(lazy.ResolveHandle(Assert.Single(handles, h => h.PathID == 102)));
                    Assert.Null(lazy.ResolveHandle(Assert.Single(handles, h => h.PathID == 103)));
                    Assert.Null(lazy.ResolveHandle(Assert.Single(handles, h => h.PathID == 104)));
                }
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // =========================================================================
        // C. TypeTreeHelper & ManagedReferencesRegistry (v1 / v2 / v3) fuzzing
        // =========================================================================

        [Theory]
        [InlineData(512)]
        [InlineData(2048)]
        public void TypeTreeHelper_DeeplyNestedRecursionBeyondGuard_FailsControlledWithoutStackOverflow(int nestingDepth)
        {
            var nodes = new List<TypeTreeNode>(nestingDepth + 2);
            for (int level = 0; level <= nestingDepth; level++)
            {
                nodes.Add(new TypeTreeNode($"NestedClass_{level}", level == 0 ? "Base" : $"child_{level}", level, align: false));
            }
            nodes.Add(new TypeTreeNode("int", "leaf", nestingDepth + 1, align: false));

            var tree = new TypeTree { m_Nodes = nodes };
            var payload = new byte[16];
            var sf = CreateSyntheticSerializedFileHolder(payload, EndianType.LittleEndian, SerializedFileFormatVersion.LargeFilesSupport, out var info);
            using var reader = new ObjectReader(sf.reader, sf, info);

            Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadType(tree, reader));
            Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadTypeString(tree, reader));

            Assert.False(TypeTreeHelper.TryReadType(tree, reader, out var parsed, out var err));
            Assert.Null(parsed);
            Assert.False(string.IsNullOrWhiteSpace(err));

            var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            reader.Reset();
            int idx = 0;
            Assert.Throws<InvalidDataException>(() => TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref idx));
        }

        [Fact]
        public void TypeTreeHelper_MalformedCollectionAndStringCounts_PreventUnboundedAllocation()
        {
            var arrayTree = BuildIntArrayTypeTree();
            var mapTree = BuildIntStringMapTypeTree();
            var typelessTree = BuildTypelessDataTypeTree();
            var stringTree = BuildSingleStringTypeTree();
            var emptyStructArrayTree = BuildEmptyStructArrayTypeTree();

            int[] maliciousCounts = { -1, int.MinValue, int.MaxValue, 0x7FFF_0000, 10_000_001, 500_000 };

            // 1) Huge/negative counts on a 4-byte remaining stream across Array, map, TypelessData, string
            foreach (int badCount in maliciousCounts)
            {
                var payload = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(payload, badCount);

                foreach (var (name, tree) in new[] { ("array", arrayTree), ("map", mapTree), ("typeless", typelessTree), ("string", stringTree) })
                {
                    var sf = CreateSyntheticSerializedFileHolder(payload, EndianType.LittleEndian, SerializedFileFormatVersion.LargeFilesSupport, out var info);
                    using var reader = new ObjectReader(sf.reader, sf, info);

                    long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                    ExerciseAllTypeTreeOperations(tree, reader, $"{name}_count_{badCount}");
                    long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                    Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"{name} count={badCount} allocated {allocDelta:N0} bytes.");
                }
            }

            // 2) Large object (4 MiB) where map<int, string> declares count = 3_500_000 (passes byteCount*1 <= remaining,
            //    but pre-allocating List<KeyValuePair<object, object>>(3_500_000) would burn 56 MiB immediately!)
            var fourMiBPayload = new byte[4 * 1024 * 1024];
            BinaryPrimitives.WriteInt32LittleEndian(fourMiBPayload, 3_500_000);
            {
                var sf = CreateSyntheticSerializedFileHolder(fourMiBPayload, EndianType.LittleEndian, SerializedFileFormatVersion.LargeFilesSupport, out var info);
                using var reader = new ObjectReader(sf.reader, sf, info);

                long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                ExerciseAllTypeTreeOperations(mapTree, reader, "map_4mib_3_5m_entries");
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"map 4MiB bomb allocated {allocDelta:N0} bytes.");
            }

            // 3) Empty-struct array (0 bytes per element!) inside a 1 MiB object declaring count = 1_000_000
            var oneMiBPayload = new byte[1024 * 1024];
            BinaryPrimitives.WriteInt32LittleEndian(oneMiBPayload, 1_000_000);
            {
                var sf = CreateSyntheticSerializedFileHolder(oneMiBPayload, EndianType.LittleEndian, SerializedFileFormatVersion.LargeFilesSupport, out var info);
                using var reader = new ObjectReader(sf.reader, sf, info);

                long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                ExerciseAllTypeTreeOperations(emptyStructArrayTree, reader, "empty_struct_array_1m");
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"Empty-struct array bomb allocated {allocDelta:N0} bytes.");
            }

            // 4) Negative m_Level in malformed TypeTreeNode must never throw ArgumentOutOfRangeException in ReadTypeString
            var negLevelTree = new TypeTree
            {
                m_Nodes = new List<TypeTreeNode>
                {
                    new TypeTreeNode("Root", "Base", 0, false),
                    new TypeTreeNode("int", "m_Val", -5, false)
                }
            };
            {
                var payload = new byte[4];
                var sf = CreateSyntheticSerializedFileHolder(payload, EndianType.LittleEndian, SerializedFileFormatVersion.LargeFilesSupport, out var info);
                using var reader = new ObjectReader(sf.reader, sf, info);
                ExerciseAllTypeTreeOperations(negLevelTree, reader, "negative_level");
            }
        }

        [Fact]
        public void TypeTreeHelper_ManagedReferencesRegistryV1V2V3_SeededMutationsAndEdgeCases_FailControlled()
        {
            // Build valid v1, v2, and v3 seeds with their TypeTrees and m_RefTypes
            var (v1Tree, v1RefTypes, v1Payload) = BuildManagedReferencesV1Seed();
            var (v2Tree, v2RefTypes, v2Payload) = BuildManagedReferencesV2Seed();
            var (v3Tree, v3RefTypes, v3Payload) = BuildManagedReferencesV3Seed();

            // Sanity: all three valid seeds parse cleanly across ReadType, ReadTypeString, and SkipNode
            VerifyValidRegistrySeed(v1Tree, v1RefTypes, v1Payload, SerializedFileFormatVersion.SupportsRefObject);
            VerifyValidRegistrySeed(v2Tree, v2RefTypes, v2Payload, SerializedFileFormatVersion.LargeFilesSupport);
            VerifyValidRegistrySeed(v3Tree, v3RefTypes, v3Payload, SerializedFileFormatVersion.SharedTypeTrees);

            // Targeted edge cases:
            // 1) v1 missing Terminus sentinel (truncated before Terminus)
            {
                var noTerminus = v1Payload.AsSpan(0, v1Payload.Length - 44).ToArray();
                var sf = CreateSyntheticSerializedFileHolder(noTerminus, EndianType.LittleEndian, SerializedFileFormatVersion.SupportsRefObject, out var info, v1RefTypes);
                using var reader = new ObjectReader(sf.reader, sf, info);
                Assert.Throws<EndOfStreamException>(() => TypeTreeHelper.ReadType(v1Tree, reader));
                Assert.Throws<EndOfStreamException>(() => TypeTreeHelper.ReadTypeString(v1Tree, reader));
                reader.Reset();
                int idx = 0;
                Assert.Throws<EndOfStreamException>(() => TypeTreeHelper.SkipNode(v1Tree.m_Nodes, TypeTreeHelper.GetNextSiblingTable(v1Tree.m_Nodes), reader, ref idx));
            }

            // 2) Cyclic refType in v2 (RefNode contains a ReferencedObject referencing itself) -> depth guard triggers InvalidDataException
            {
                var cyclicRefType = new SerializedType
                {
                    m_KlassName = "CyclicNode",
                    m_NameSpace = "Synthetic.Test",
                    m_AsmName = "SyntheticAsm",
                    m_Type = new TypeTree
                    {
                        m_Nodes = new List<TypeTreeNode>
                        {
                            new TypeTreeNode("CyclicNode", "Base", 0, false),
                            new TypeTreeNode("ReferencedObject", "child", 1, false),
                            new TypeTreeNode("SInt64", "rid", 2, false),
                            new TypeTreeNode("ReferencedManagedType", "type", 2, false),
                            new TypeTreeNode("string", "class", 3, true),
                            new TypeTreeNode("string", "ns", 3, true),
                            new TypeTreeNode("string", "asm", 3, true),
                            new TypeTreeNode("ReferencedObjectData", "data", 2, false),
                        }
                    }
                };

                using var ms = new MemoryStream();
                WriteInt32LE(ms, 2); // registry version 2
                WriteInt32LE(ms, 1); // 1 RefId
                for (int depth = 0; depth < 80; depth++)
                {
                    WriteInt64LE(ms, depth + 1);
                    WriteAlignedStringLE(ms, "CyclicNode");
                    WriteAlignedStringLE(ms, "Synthetic.Test");
                    WriteAlignedStringLE(ms, "SyntheticAsm");
                }
                var cyclicPayload = ms.ToArray();
                var sf = CreateSyntheticSerializedFileHolder(
                    cyclicPayload, EndianType.LittleEndian, SerializedFileFormatVersion.LargeFilesSupport,
                    out var info, new List<SerializedType> { cyclicRefType });
                using var reader = new ObjectReader(sf.reader, sf, info);
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadType(v2Tree, reader));
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadTypeString(v2Tree, reader));
                reader.Reset();
                int idx = 0;
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.SkipNode(v2Tree.m_Nodes, TypeTreeHelper.GetNextSiblingTable(v2Tree.m_Nodes), reader, ref idx));
            }

            // 3) v3 referenced TypeTree with 0 nodes (empty m_Nodes) -> must NOT throw ArgumentOutOfRangeException on tree.m_Nodes[0]!
            {
                var emptyRefType = new List<SerializedType>
                {
                    new SerializedType
                    {
                        m_KlassName = "PayloadRecord",
                        m_NameSpace = "Synthetic.Test",
                        m_AsmName = "SyntheticAsm",
                        m_Type = new TypeTree { m_Nodes = new List<TypeTreeNode>() }
                    }
                };
                var sf = CreateSyntheticSerializedFileHolder(v3Payload, EndianType.LittleEndian, SerializedFileFormatVersion.SharedTypeTrees, out var info, emptyRefType);
                using var reader = new ObjectReader(sf.reader, sf, info);
                ExerciseAllTypeTreeOperations(v3Tree, reader, "v3_empty_ref_nodes");
            }

            // 4) Seeded mutations across v1, v2, and v3 streams (240+ mutations total)
            var rng = new SeededRng(0xAEF3_9001UL);
            var registrySeeds = new (string Name, TypeTree Tree, List<SerializedType> RefTypes, byte[] Payload, SerializedFileFormatVersion Fmt)[]
            {
                ("reg_v1", v1Tree, v1RefTypes, v1Payload, SerializedFileFormatVersion.SupportsRefObject),
                ("reg_v2", v2Tree, v2RefTypes, v2Payload, SerializedFileFormatVersion.LargeFilesSupport),
                ("reg_v3", v3Tree, v3RefTypes, v3Payload, SerializedFileFormatVersion.SharedTypeTrees),
            };

            int mutationCount = 0;
            foreach (var (name, tree, refTypes, payload, fmt) in registrySeeds)
            {
                // Truncations at every structural offset
                for (int t = 0; t < 20; t++)
                {
                    int cut = Math.Min(payload.Length - 1, (payload.Length * (t + 1)) / 21);
                    var truncated = payload.AsSpan(0, cut).ToArray();
                    var sf = CreateSyntheticSerializedFileHolder(truncated, EndianType.LittleEndian, fmt, out var info, refTypes);
                    using var reader = new ObjectReader(sf.reader, sf, info);
                    ExerciseAllTypeTreeOperations(tree, reader, $"{name}:trunc#{t}");
                    mutationCount++;
                }

                // Seeded byte mutations
                for (int m = 0; m < 65; m++)
                {
                    var mutated = MutateBuffer(payload, rng, bigEndianBias: false);
                    var sf = CreateSyntheticSerializedFileHolder(mutated, EndianType.LittleEndian, fmt, out var info, refTypes);
                    using var reader = new ObjectReader(sf.reader, sf, info);
                    long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                    ExerciseAllTypeTreeOperations(tree, reader, $"{name}:mut#{m}");
                    long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                    Assert.True(allocDelta < MaxSingleIterationAllocationBytes, $"{name}:mut#{m} allocated {allocDelta:N0} bytes.");
                    mutationCount++;
                }
            }

            Assert.True(mutationCount >= 250, $"Expected >= 250 registry mutations, ran {mutationCount}.");
        }

        [Fact]
        public void TypeTreeHelper_RealCommittedFixtureObjectPayloads_SeededMutations_FailControlled()
        {
            var fixturePaths = new[]
            {
                "2019.4/fixture/StandaloneWindows64/lz4/fixture",
                "2021.3/fixture/StandaloneWindows64/lz4/fixture",
                "2022.3/fixture/StandaloneWindows64/lz4/fixture",
                "6000.0/fixture/StandaloneWindows64/lz4/fixture",
                "6000.5/fixture/StandaloneWindows64/lz4/fixture",
                "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture",
            };

            var rng = new SeededRng(0x2019_6005UL);
            int totalMutations = 0;

            foreach (var relPath in fixturePaths)
            {
                using var am = new AssetsManager { LazyLoading = true };
                am.LoadFiles(UnityFixtureCorpus.File(relPath));
                var sf = Assert.Single(am.assetsFileList);

                // Pick up to 8 diverse objects with embedded TypeTrees and reasonable payload sizes (<= 8 KiB)
                var candidates = sf.m_Objects
                    .Where(o => o.serializedType?.m_Type?.m_Nodes is { Count: > 1 } && o.byteSize > 0 && o.byteSize <= 8192)
                    .GroupBy(o => o.classID)
                    .Select(g => g.First())
                    .Take(8)
                    .ToList();
                Assert.NotEmpty(candidates);

                foreach (var objInfo in candidates)
                {
                    var rawObj = new byte[objInfo.byteSize];
                    sf.reader.Position = objInfo.byteStart;
                    sf.reader.ReadExactly(rawObj);
                    var tree = objInfo.serializedType!.m_Type!;

                    // 1 truncation + 5 seeded mutations per object
                    for (int k = 0; k < 6; k++)
                    {
                        byte[] mutated = k == 0
                            ? rawObj.AsSpan(0, Math.Max(0, rawObj.Length / 2)).ToArray()
                            : MutateBuffer(rawObj, rng, bigEndianBias: false);

                        var syntheticSf = CreateSyntheticSerializedFileHolder(
                            mutated, sf.reader.Endian, sf.header.m_Version, out var mutatedInfo, sf.m_RefTypes);
                        using var reader = new ObjectReader(syntheticSf.reader, syntheticSf, mutatedInfo);

                        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                        ExerciseAllTypeTreeOperations(tree, reader, $"{relPath}:class{objInfo.classID}:mut#{k}");
                        long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                        Assert.True(allocDelta < MaxSingleIterationAllocationBytes, $"{relPath}:class{objInfo.classID}:mut#{k} allocated {allocDelta:N0} bytes.");
                        totalMutations++;
                    }
                }
            }

            Assert.True(totalMutations >= 200, $"Expected >= 200 real TypeTree payload mutations, ran {totalMutations}.");
        }

        // =========================================================================
        // D. Texture & Audio Decoders deterministic fuzzing
        // =========================================================================

        [Fact]
        public void TextureDecoders_TruncatedNonAlignedAbsurdAndSwitchInputs_NeverCrashOrOverAllocate()
        {
            var formats = new[]
            {
                TextureFormat.RGBA32,
                TextureFormat.RGBAHalf,
                TextureFormat.RGBAFloat,
                TextureFormat.DXT1,
                TextureFormat.DXT5,
                TextureFormat.BC7,
                TextureFormat.ETC2_RGB,
                TextureFormat.ETC2_RGBA8,
                TextureFormat.ASTC_RGBA_4x4,
                TextureFormat.PVRTC_RGBA4,
                TextureFormat.DXT1Crunched,
                TextureFormat.ETC2_RGBA8Crunched,
            };

            var rng = new SeededRng(0x7E87_3D00UL);
            var absurdDims = new (int W, int H)[]
            {
                (-1, 16), (16, -1), (-16, -16), (0, 0), (0, 16), (16, 0),
                (65536, 65536), (int.MaxValue, 1), (1, int.MaxValue),
                (0x4000_0000, 0x4000_0000), (200_000_000, 16),
            };
            var nonAlignedDims = new (int W, int H)[] { (1, 1), (3, 5), (5, 3), (7, 13), (13, 7), (15, 9) };
            var small16 = new byte[16];
            rng.NextBytes(small16);

            int checks = 0;

            foreach (var fmt in formats)
            {
                // 1) Absurd dimensions with tiny 16-byte input -> must return false cleanly with tiny allocation
                foreach (var (w, h) in absurdDims)
                {
                    long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                    var tex = CreateSyntheticTexture2D(w, h, fmt, small16, BuildTarget.StandaloneWindows64, version: Array.Empty<int>());
                    var conv = new Texture2DConverter(tex);
                    Assert.False(conv.CanDecode(), $"Expected CanDecode()==false for {fmt} {w}x{h} with 16B");
                    Assert.False(conv.DecodeTexture2D(new byte[64]), $"Expected DecodeTexture2D(byte[])==false for {fmt} {w}x{h}");
                    Assert.False(conv.DecodeTexture2D(new byte[64].AsSpan()), $"Expected DecodeTexture2D(Span)==false for {fmt} {w}x{h}");
                    long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                    Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"Absurd texture {fmt} {w}x{h} allocated {allocDelta:N0} bytes.");
                    checks++;
                }

                // 2) Truncated & empty buffers on 16x16 texture
                foreach (int len in new[] { 0, 1, 7, 15, 31 })
                {
                    var data = new byte[len];
                    rng.NextBytes(data);
                    var tex = CreateSyntheticTexture2D(16, 16, fmt, data, BuildTarget.StandaloneWindows64, version: Array.Empty<int>());
                    var conv = new Texture2DConverter(tex);
                    var dst = new byte[16 * 16 * 4];
                    _ = conv.CanDecode();
                    _ = conv.DecodeTexture2D(dst);
                    _ = conv.DecodeTexture2D(dst.AsSpan());
                    // Undersized output buffer must always return false safely
                    Assert.False(conv.DecodeTexture2D(new byte[15]));
                    checks++;
                }

                // 3) Non-block-aligned dimensions with seeded random data (full-size and half-size)
                foreach (var (w, h) in nonAlignedDims)
                {
                    int fullLen = ComputeTestTextureByteSize(fmt, w, h);
                    foreach (int len in new[] { fullLen, Math.Max(1, fullLen / 2) })
                    {
                        var data = new byte[len];
                        rng.NextBytes(data);
                        var tex = CreateSyntheticTexture2D(w, h, fmt, data, BuildTarget.StandaloneWindows64, version: new[] { 2022, 3, 20, 1 });
                        var conv = new Texture2DConverter(tex);
                        var dst = new byte[w * h * 4];
                        _ = conv.DecodeTexture2D(dst);
                        checks++;
                    }
                }
            }

            // 4) Texture2DArrayConverter: absurd dimensions, truncated slices, and absurd SliceCount allocation bomb
            {
                var hugeSliceArray = CreateSyntheticTexture2DArray(
                    width: 4, height: 4, depth: 100_000_000, mipCount: 1,
                    format: TextureFormat.RGBA32, dataSize: 64u, payload: new byte[64]);
                var arrConv = new Texture2DArrayConverter(hugeSliceArray);

                long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                var bitmaps = arrConv.ConvertAllSlicesToImages();
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                foreach (var bmp in bitmaps) bmp.Dispose();

                Assert.True(bitmaps.Count <= 1, $"Expected at most 1 slice decoded from 64-byte payload, got {bitmaps.Count}.");
                Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"Texture2DArray SliceCount=100M bomb allocated {allocDelta:N0} bytes.");
                Assert.Null(arrConv.ConvertSliceToImage(-1));
                Assert.Null(arrConv.ConvertSliceToImage(1));
                Assert.Null(arrConv.ConvertSliceToImage(int.MaxValue));
                checks += 4;

                foreach (var (w, h) in absurdDims)
                {
                    var badArr = CreateSyntheticTexture2DArray(w, h, depth: 4, mipCount: 1, TextureFormat.RGBAFloat, 64u, small16);
                    var badConv = new Texture2DArrayConverter(badArr);
                    Assert.Null(badConv.ConvertSliceToImage(0));
                    Assert.Empty(badConv.ConvertAllSlicesToImages());
                    checks++;
                }
            }

            // 5) SwitchTextureDeswizzler: absurd dims, invalid mipLevels (negative & >= 32), mutated m_PlatformBlob & truncated swizzled buffers
            var switchFormats = new[]
            {
                TextureFormat.RGBA32, TextureFormat.RGBAHalf, TextureFormat.RGBAFloat,
                TextureFormat.DXT1, TextureFormat.DXT5, TextureFormat.BC7,
                TextureFormat.ETC2_RGB, TextureFormat.ETC2_RGBA8, TextureFormat.ASTC_RGBA_4x4,
                TextureFormat.PVRTC_RGBA4
            };
            var validBlob = SwitchTextureDeswizzler.CreatePlatformBlob(2);
            var unity2022 = new[] { 2022, 3, 20, 1 };

            foreach (var fmt in switchFormats)
            {
                foreach (var (w, h) in absurdDims)
                {
                    long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                    var res = SwitchTextureDeswizzler.TryDeswizzleMipLevel(small16, fmt, w, h, unity2022, validBlob, mipLevel: 0);
                    Assert.NotEqual(SwitchDeswizzleStatus.Success, res.Status);

                    var swTex = CreateSyntheticTexture2D(w, h, fmt, small16, BuildTarget.Switch, unity2022, validBlob);
                    var conv = new Texture2DConverter(swTex);
                    Assert.False(conv.CanDecode());
                    Assert.False(conv.DecodeTexture2D(new byte[64]));
                    _ = SwitchTextureDeswizzler.ComputeSwitchMipChain(swTex, out _);

                    long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                    Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"Switch absurd {fmt} {w}x{h} allocated {allocDelta:N0} bytes.");
                    checks++;
                }
            }

            // Seeded mutations of Switch platformBlob, mipLevel (including -1, 31, 32, 64, int.MaxValue), and swizzled bytes
            int[] edgeMips = { -1, 0, 1, 5, 31, 32, 64, 1000 };
            for (int i = 0; i < 120; i++)
            {
                var fmt = switchFormats[rng.NextInt(0, switchFormats.Length)];
                int w = rng.NextInt(1, 65);
                int h = rng.NextInt(1, 65);
                int mip = edgeMips[rng.NextInt(0, edgeMips.Length)];
                int blobLen = rng.NextInt(0, 20);
                byte[]? blob = blobLen == 0 ? null : new byte[blobLen];
                if (blob != null) rng.NextBytes(blob);
                int dataLen = rng.NextInt(0, 1024);
                var data = new byte[dataLen];
                rng.NextBytes(data);

                _ = SwitchTextureDeswizzler.ValidateLayout(BuildTarget.Switch, fmt, w, h, unity2022, blob, dataLen, mip);
                _ = SwitchTextureDeswizzler.TryDeswizzleMipLevel(data, fmt, w, h, unity2022, blob, mip);

                var swTex = CreateSyntheticTexture2D(w, h, fmt, data, BuildTarget.Switch, unity2022, blob);
                var conv = new Texture2DConverter(swTex);
                _ = conv.CanDecode();
                _ = conv.DecodeTexture2D(new byte[w * h * 4]);
                _ = SwitchTextureDeswizzler.ComputeSwitchMipChain(swTex, out _);
                checks++;
            }

            Assert.True(checks >= 450, $"Expected >= 450 texture/Switch fuzz checks, ran {checks}.");
        }

        [Fact]
        public void AudioDecoders_SeededFsb5MutationsAndTruncations_NeverCrashOrOverAllocate()
        {
            var seeds = new (string Label, byte[] Bytes)[]
            {
                ("fsb5_pcm8", BuildFsb5SingleSample(UnityAudioCodec.Pcm8, freqId: 8u, chBits: 0u, sampleCount: 64u, Array.Empty<byte>(), CreateDeterministicBytes(64, 1))),
                ("fsb5_pcm16_mono", BuildFsb5SingleSample(UnityAudioCodec.Pcm16, freqId: 8u, chBits: 0u, sampleCount: 64u, Array.Empty<byte>(), CreateDeterministicBytes(128, 2))),
                ("fsb5_pcm16_stereo", BuildFsb5SingleSample(UnityAudioCodec.Pcm16, freqId: 9u, chBits: 1u, sampleCount: 64u, Array.Empty<byte>(), CreateDeterministicBytes(256, 3))),
                ("fsb5_pcm24", BuildFsb5SingleSample(UnityAudioCodec.Pcm24, freqId: 8u, chBits: 0u, sampleCount: 32u, Array.Empty<byte>(), CreateDeterministicBytes(96, 4))),
                ("fsb5_pcm32", BuildFsb5SingleSample(UnityAudioCodec.Pcm32, freqId: 8u, chBits: 0u, sampleCount: 32u, Array.Empty<byte>(), CreateDeterministicBytes(128, 5))),
                ("fsb5_pcmfloat", BuildFsb5SingleSample(UnityAudioCodec.PcmFloat, freqId: 8u, chBits: 0u, sampleCount: 32u, Array.Empty<byte>(), CreateDeterministicBytes(128, 6))),
                ("fsb5_ima_mono", BuildFsb5SingleSample(UnityAudioCodec.ImaAdpcm, freqId: 8u, chBits: 0u, sampleCount: 128u, Array.Empty<byte>(), CreateDeterministicBytes(72, 7))),
                ("fsb5_ima_stereo", BuildFsb5SingleSample(UnityAudioCodec.ImaAdpcm, freqId: 8u, chBits: 1u, sampleCount: 128u, Array.Empty<byte>(), CreateDeterministicBytes(144, 8))),
                ("fsb5_fadpcm", BuildFsb5SingleSample(UnityAudioCodec.Fadpcm, freqId: 8u, chBits: 0u, sampleCount: 256u, Array.Empty<byte>(), CreateDeterministicBytes(280, 9))),
                ("fsb5_gcadpcm", BuildFsb5SingleSample(UnityAudioCodec.Gcadpcm, freqId: 8u, chBits: 0u, sampleCount: 28u, BuildFsb5Chunk(7u, false, CreateDeterministicBytes(46, 10)), CreateDeterministicBytes(32, 11))),
                ("fsb5_vorbis", BuildFsb5VorbisSeed()),
                ("fsb5_multi_subsound", BuildFsb5MultiSubsoundSeed()),
            };

            var rng = new SeededRng(0xF5B5_40D1UL);
            int totalMutations = 0;

            foreach (var (label, seedBytes) in seeds)
            {
                // 1) Truncations across FSB5 header, sample headers, chunks, and data
                for (int t = 0; t < 10; t++)
                {
                    int cutLen = t < 5
                        ? Math.Min(seedBytes.Length - 1, 4 + t * 14)
                        : rng.NextInt(0, seedBytes.Length);
                    ExerciseFsb5Mutation(seedBytes.AsSpan(0, cutLen).ToArray(), $"{label}:trunc#{t}");
                    totalMutations++;
                }

                // 2) Targeted header field corruptions (bogus numSamples, huge sampleCount, OOB offsets, invalid codecs, bad chunks)
                foreach (var (caseName, mutated) in BuildTargetedFsb5Mutations(seedBytes))
                {
                    ExerciseFsb5Mutation(mutated, $"{label}:{caseName}");
                    totalMutations++;
                }

                // 3) Seeded random & structured byte mutations
                for (int m = 0; m < 28; m++)
                {
                    byte[] mutated = MutateBuffer(seedBytes, rng, bigEndianBias: false);
                    ExerciseFsb5Mutation(mutated, $"{label}:mut#{m}");
                    totalMutations++;
                }
            }

            // 4) AudioClipConverter with corrupted ResourceReader offset/size (negative & out-of-bounds) -> controlled exception or null, NEVER ArgumentOutOfRangeException
            using (var backingMs = new MemoryStream(CreateDeterministicBytes(128, 99)))
            using (var backingReader = new FileReader("corrupt_audio.resource", backingMs))
            {
                foreach (var (badOffset, badSize) in new (long, long)[] { (-64L, 32L), (0L, -16L), (long.MaxValue, 32L), (64L, 100_000_000L), (1024L, 16L) })
                {
                    var clip = (AudioClip)RuntimeHelpers.GetUninitializedObject(typeof(AudioClip));
                    clip.m_Name = "CorruptAudio";
                    clip.version = new[] { 2022, 3, 20, 1 };
                    clip.m_CompressionFormat = AudioCompressionFormat.PCM;
                    clip.m_SubsoundIndex = 0;
                    clip.m_AudioData = new ResourceReader(backingReader, badOffset, badSize);

                    var converter = new AudioClipConverter(clip);
                    long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                    Exception? wavEx = Record.Exception(() => converter.ConvertToWav());
                    if (wavEx != null) AssertControlledParserException(wavEx, $"AudioClipConverter.Wav({badOffset},{badSize})");

                    Exception? oggEx = Record.Exception(() => converter.ConvertToOgg());
                    if (oggEx != null) AssertControlledParserException(oggEx, $"AudioClipConverter.Ogg({badOffset},{badSize})");

                    long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                    Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"AudioClipConverter({badOffset},{badSize}) allocated {allocDelta:N0} bytes.");
                    totalMutations++;
                }
            }

            Assert.True(totalMutations >= 500, $"Expected >= 500 audio fuzz mutations, ran {totalMutations}.");
        }

        // =========================================================================
        // Mutation Execution & Assertion Helpers
        // =========================================================================

        private static void ExerciseBundleMutation(byte[] mutated, string label, SeededRng rng, bool isLargeRealLzma)
        {
            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            bool allowParallel = (rng.NextUInt32() & 1u) == 0u;
            bool lazyBlocks = !isLargeRealLzma && (rng.NextUInt32() & 3u) == 0u;

            try
            {
                using var ms = new MemoryStream(mutated, writable: false);
                using var reader = new FileReader(label + ".bundle", ms);
                using var bundle = new BundleFile(
                    reader,
                    decompressionCache: null,
                    allowParallelDecompression: allowParallel,
                    lowMemoryThresholdOverride: null,
                    serializedFilesOnly: false,
                    lazyBlockDecompression: lazyBlocks);

                // If the mutated bundle parsed structurally, read a prefix of each stream to exercise lazy/sliced streams too
                Span<byte> probe = stackalloc byte[64];
                foreach (var file in bundle.fileList)
                {
                    if (file?.stream != null && file.stream.CanRead)
                    {
                        file.stream.Position = 0;
                        _ = file.stream.Read(probe);
                    }
                }
            }
            catch (Exception ex)
            {
                AssertControlledParserException(ex, label);
            }

            long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
            Assert.True(
                allocDelta < MaxSingleIterationAllocationBytes,
                $"Bundle mutation '{label}' allocated {allocDelta:N0} bytes (budget {MaxSingleIterationAllocationBytes:N0}).");
        }

        private static void ExerciseSerializedFileMutation(byte[] mutated, string label)
        {
            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            try
            {
                using var ms = new MemoryStream(mutated, writable: false);
                using var reader = new FileReader(label + ".assets", ms);
                var sf = new SerializedFile(reader, new AssetsManager());

                int inspectCount = Math.Min(sf.m_Objects.Count, 4);
                for (int i = 0; i < inspectCount; i++)
                {
                    var objInfo = sf.m_Objects[i];
                    var objReader = new ObjectReader(sf.reader, sf, objInfo);
                    try
                    {
                        objReader.Reset();
                        if (objInfo.serializedType?.m_Type?.m_Nodes is { Count: > 1 } && objInfo.byteSize <= 65536)
                        {
                            _ = TypeTreeHelper.ReadType(objInfo.serializedType.m_Type, objReader);
                        }
                        else if (objInfo.byteSize > 0)
                        {
                            int probeLen = (int)Math.Min(objInfo.byteSize, 64u);
                            _ = objReader.ReadBytes(probeLen);
                        }
                    }
                    catch (Exception objEx)
                    {
                        AssertControlledParserException(objEx, $"{label}:obj[{i}]");
                    }
                }
            }
            catch (Exception ex)
            {
                AssertControlledParserException(ex, label);
            }

            long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
            Assert.True(
                allocDelta < MaxSingleIterationAllocationBytes,
                $"SerializedFile mutation '{label}' allocated {allocDelta:N0} bytes (budget {MaxSingleIterationAllocationBytes:N0}).");
        }

        private static void ExerciseAllTypeTreeOperations(TypeTree tree, ObjectReader reader, string label)
        {
            var readEx = Record.Exception(() => TypeTreeHelper.ReadType(tree, reader));
            if (readEx != null) AssertControlledParserException(readEx, label + ":ReadType");

            var dumpEx = Record.Exception(() => TypeTreeHelper.ReadTypeString(tree, reader));
            if (dumpEx != null) AssertControlledParserException(dumpEx, label + ":ReadTypeString");

            var nextSibling = TypeTreeHelper.GetNextSiblingTable(tree.m_Nodes);
            var skipEx = Record.Exception(() =>
            {
                reader.Reset();
                for (int i = 0; i < tree.m_Nodes.Count; i++)
                {
                    TypeTreeHelper.SkipNode(tree.m_Nodes, nextSibling, reader, ref i);
                }
            });
            if (skipEx != null) AssertControlledParserException(skipEx, label + ":SkipNode");
        }

        private static void ExerciseFsb5Mutation(byte[] mutated, string label)
        {
            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);

            try
            {
                _ = UnityAudioDecoder.DetectFsb5Codec(mutated);
                _ = UnityAudioDecoder.ConvertToWav(mutated, 0);
                _ = UnityAudioDecoder.ConvertToOgg(mutated, 0);
                _ = UnityAudioDecoder.TryDecode(mutated, 0, out _, out _);
                _ = UnityAudioDecoder.ConvertToWav(mutated, 1);
                _ = UnityAudioDecoder.ConvertToOgg(mutated, -1);
            }
            catch (Exception ex)
            {
                AssertControlledParserException(ex, label);
            }

            long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
            Assert.True(
                allocDelta < MaxSingleIterationAllocationBytes,
                $"Audio FSB5 mutation '{label}' allocated {allocDelta:N0} bytes (budget {MaxSingleIterationAllocationBytes:N0}).");
        }

        private static void AssertControlledParserException(Exception ex, string context)
        {
            Assert.True(
                ex is InvalidDataException or EndOfStreamException or IOException or NotSupportedException,
                $"Uncontrolled exception in '{context}': {ex.GetType().FullName}: {ex.Message}\n{ex.StackTrace}");
        }

        // =========================================================================
        // Deterministic Seeded PRNG & Mutator
        // =========================================================================

        private sealed class SeededRng
        {
            private ulong _state;

            public SeededRng(ulong seed) => _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;

            public ulong NextUInt64()
            {
                ulong x = _state;
                x ^= x << 13;
                x ^= x >> 7;
                x ^= x << 17;
                _state = x;
                return x;
            }

            public uint NextUInt32() => (uint)(NextUInt64() >> 32);

            public int NextInt(int minInclusive, int maxExclusive)
            {
                if (maxExclusive <= minInclusive) return minInclusive;
                ulong range = (ulong)(maxExclusive - minInclusive);
                return minInclusive + (int)(NextUInt64() % range);
            }

            public void NextBytes(byte[] buffer)
            {
                for (int i = 0; i < buffer.Length; i++)
                {
                    buffer[i] = (byte)(NextUInt64() >> 56);
                }
            }
        }

        private static readonly int[] InterestingInt32s =
        {
            0, 1, -1, 2, -2, 16, 255, 65536,
            0x1000_0000, 0x7FFF_0000, int.MaxValue, int.MinValue,
            unchecked((int)0x8000_0000u), unchecked((int)0xFFFF_FFFFu)
        };

        private static byte[] MutateBuffer(byte[] seed, SeededRng rng, bool bigEndianBias, int maxOffsetExclusive = -1)
        {
            var copy = (byte[])seed.Clone();
            if (copy.Length == 0) return copy;

            int upper = maxOffsetExclusive > 0 ? Math.Min(maxOffsetExclusive, copy.Length) : copy.Length;
            int ops = 1 + rng.NextInt(0, 4);

            for (int op = 0; op < ops; op++)
            {
                int strategy = rng.NextInt(0, 6);
                switch (strategy)
                {
                    case 0: // Single bit flip
                        {
                            int pos = rng.NextInt(0, upper);
                            copy[pos] ^= (byte)(1 << rng.NextInt(0, 8));
                            break;
                        }
                    case 1: // Random byte overwrite
                        {
                            int pos = rng.NextInt(0, upper);
                            copy[pos] = (byte)rng.NextInt(0, 256);
                            break;
                        }
                    case 2: // Interesting int32 injection
                        {
                            if (upper >= 4)
                            {
                                int pos = rng.NextInt(0, upper - 3);
                                int val = InterestingInt32s[rng.NextInt(0, InterestingInt32s.Length)];
                                bool be = bigEndianBias ? (rng.NextInt(0, 4) != 0) : (rng.NextInt(0, 4) == 0);
                                if (be) BinaryPrimitives.WriteInt32BigEndian(copy.AsSpan(pos, 4), val);
                                else BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(pos, 4), val);
                            }
                            break;
                        }
                    case 3: // Interesting int64 injection
                        {
                            if (upper >= 8)
                            {
                                int pos = rng.NextInt(0, upper - 7);
                                long val = (rng.NextInt(0, 4)) switch
                                {
                                    0 => -1L,
                                    1 => long.MaxValue,
                                    2 => long.MinValue,
                                    _ => 0x7FFF_FFFF_0000_0000L
                                };
                                bool be = bigEndianBias ? (rng.NextInt(0, 4) != 0) : (rng.NextInt(0, 4) == 0);
                                if (be) BinaryPrimitives.WriteInt64BigEndian(copy.AsSpan(pos, 8), val);
                                else BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(pos, 8), val);
                            }
                            break;
                        }
                    case 4: // Zero or 0xFF burst
                        {
                            int pos = rng.NextInt(0, upper);
                            int len = Math.Min(upper - pos, 1 + rng.NextInt(0, 16));
                            byte fill = (rng.NextUInt32() & 1u) == 0u ? (byte)0x00 : (byte)0xFF;
                            copy.AsSpan(pos, len).Fill(fill);
                            break;
                        }
                    case 5: // Short truncation
                        {
                            if (copy.Length > 4)
                            {
                                int newLen = rng.NextInt(1, copy.Length);
                                copy = copy.AsSpan(0, newLen).ToArray();
                                upper = Math.Min(upper, copy.Length);
                            }
                            break;
                        }
                }
            }

            return copy;
        }

        // =========================================================================
        // Synthetic Builders (Bundles, SerializedFiles, TypeTrees, Textures, Audio)
        // =========================================================================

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
                if (rawBlocks.Length == 0) break;
            }
            var compressedBlocksData = compressedBlocksStream.ToArray();

            var uncompressedBlocksInfo = BuildBlocksInfoBytes(blockInfos, dirEntries);
            var compressedBlocksInfo = CompressLz4OrRaw(uncompressedBlocksInfo, blocksInfoCompression);

            var flags = (ArchiveFlags)blocksInfoCompression | ArchiveFlags.BlocksAndDirectoryInfoCombined;
            if (blocksInfoAtEnd) flags |= ArchiveFlags.BlocksInfoAtTheEnd;

            byte[] body = blocksInfoAtEnd
                ? Concat(compressedBlocksData, compressedBlocksInfo)
                : Concat(compressedBlocksInfo, compressedBlocksData);

            var probe = BuildUnityFsV6RawHeader(0, (uint)compressedBlocksInfo.Length, (uint)uncompressedBlocksInfo.Length, flags, body);
            return BuildUnityFsV6RawHeader(probe.Length, (uint)compressedBlocksInfo.Length, (uint)uncompressedBlocksInfo.Length, flags, body);
        }

        private static byte[] BuildUnityFsV6ZstdBundle(string nodePath, byte[] payload, bool blocksInfoAtEnd)
        {
            const uint zstdCustomId = 5u;
            var compressedBlock = CompressZstd(payload);
            var blocksInfo = BuildBlocksInfoBytes(
                new[] { ((uint)payload.Length, (uint)compressedBlock.Length, (StorageBlockFlags)zstdCustomId) },
                new[] { (0L, (long)payload.Length, 4u, nodePath) });
            var compressedBlocksInfo = CompressZstd(blocksInfo);

            var flags = (ArchiveFlags)zstdCustomId | ArchiveFlags.BlocksAndDirectoryInfoCombined;
            if (blocksInfoAtEnd) flags |= ArchiveFlags.BlocksInfoAtTheEnd;

            byte[] body = blocksInfoAtEnd
                ? Concat(compressedBlock, compressedBlocksInfo)
                : Concat(compressedBlocksInfo, compressedBlock);

            var probe = BuildUnityFsV6RawHeader(0, (uint)compressedBlocksInfo.Length, (uint)blocksInfo.Length, flags, body);
            return BuildUnityFsV6RawHeader(probe.Length, (uint)compressedBlocksInfo.Length, (uint)blocksInfo.Length, flags, body);
        }

        private static byte[] BuildUnityFsV7PaddedBundle(string nodePath, byte[] payload)
        {
            var compressedBlock = CompressLz4OrRaw(payload, CompressionType.Lz4);
            var blocksInfo = BuildBlocksInfoBytes(
                new[] { ((uint)payload.Length, (uint)compressedBlock.Length, (StorageBlockFlags)CompressionType.Lz4) },
                new[] { (0L, (long)payload.Length, 4u, nodePath) });
            var compressedBlocksInfo = CompressLz4OrRaw(blocksInfo, CompressionType.Lz4);

            using var ms = new MemoryStream();
            WriteNullTerminatedUtf8(ms, "UnityFS");
            WriteUInt32BE(ms, 7u);
            WriteNullTerminatedUtf8(ms, "5.x.x");
            WriteNullTerminatedUtf8(ms, "2022.3.20f1");
            long sizePos = ms.Position;
            WriteInt64BE(ms, 0);
            WriteUInt32BE(ms, (uint)compressedBlocksInfo.Length);
            WriteUInt32BE(ms, (uint)blocksInfo.Length);
            WriteUInt32BE(ms, (uint)(ArchiveFlags.BlocksAndDirectoryInfoCombined | ArchiveFlags.BlockInfoNeedPaddingAtStart | (ArchiveFlags)CompressionType.Lz4));
            while (ms.Position % 16 != 0) ms.WriteByte(0);
            ms.Write(compressedBlocksInfo);
            while (ms.Position % 16 != 0) ms.WriteByte(0);
            ms.Write(compressedBlock);

            var result = ms.ToArray();
            BinaryPrimitives.WriteInt64BigEndian(result.AsSpan((int)sizePos, 8), result.Length);
            return result;
        }

        private static byte[] BuildUnityFsV9Bundle(string nodePath, byte[] payload)
        {
            var compressedBlock = CompressLz4OrRaw(payload, CompressionType.Lz4);
            using var biMs = new MemoryStream();
            biMs.Write(new byte[16]);
            WriteInt32BE(biMs, 1);
            WriteUInt32BE(biMs, (uint)payload.Length);
            WriteUInt32BE(biMs, (uint)compressedBlock.Length);
            WriteUInt16BE(biMs, (ushort)CompressionType.Lz4);
            WriteInt64BE(biMs, 0L); // v9 compressedOffset
            WriteInt32BE(biMs, 1);
            WriteInt64BE(biMs, 0L);
            WriteInt64BE(biMs, payload.Length);
            WriteUInt32BE(biMs, 4u);
            WriteNullTerminatedUtf8(biMs, nodePath);
            var blocksInfo = biMs.ToArray();

            using var ms = new MemoryStream();
            WriteNullTerminatedUtf8(ms, "UnityFS");
            WriteUInt32BE(ms, 9u);
            WriteNullTerminatedUtf8(ms, "5.x.x");
            WriteNullTerminatedUtf8(ms, "7000.0.0a22");
            long sizePos = ms.Position;
            WriteInt64BE(ms, 0);
            WriteUInt32BE(ms, (uint)blocksInfo.Length);
            WriteUInt32BE(ms, (uint)blocksInfo.Length);
            WriteUInt32BE(ms, (uint)(ArchiveFlags.BlocksAndDirectoryInfoCombined | ArchiveFlags.BlockInfoNeedPaddingAtStart));
            while (ms.Position % 16 != 0) ms.WriteByte(0);
            ms.Write(blocksInfo);
            while (ms.Position % 16 != 0) ms.WriteByte(0);
            ms.Write(compressedBlock);

            var result = ms.ToArray();
            BinaryPrimitives.WriteInt64BigEndian(result.AsSpan((int)sizePos, 8), result.Length);
            return result;
        }

        private static byte[] BuildLegacyRawBundle(string nodePath, byte[] payload)
        {
            using var blockMs = new MemoryStream();
            WriteInt32BE(blockMs, 1);
            WriteNullTerminatedUtf8(blockMs, nodePath);
            uint dataOffset = (uint)(blockMs.Position + 8);
            WriteUInt32BE(blockMs, dataOffset);
            WriteUInt32BE(blockMs, (uint)payload.Length);
            blockMs.Write(payload);
            var blockBytes = blockMs.ToArray();

            using var ms = new MemoryStream();
            WriteNullTerminatedUtf8(ms, "UnityRaw");
            WriteUInt32BE(ms, 3u);
            WriteNullTerminatedUtf8(ms, "5.x.x");
            WriteNullTerminatedUtf8(ms, "5.6.0f1");
            WriteUInt32BE(ms, (uint)blockBytes.Length); // minimumStreamedBytes
            long headerSizePos = ms.Position;
            WriteUInt32BE(ms, 0u); // headerSize
            WriteUInt32BE(ms, 1u); // numberOfLevelsToDownloadBeforeStreaming
            WriteInt32BE(ms, 1);   // levelCount
            WriteUInt32BE(ms, (uint)blockBytes.Length);
            WriteUInt32BE(ms, (uint)blockBytes.Length);
            WriteUInt32BE(ms, 0u); // completeFileSize
            WriteUInt32BE(ms, (uint)blockBytes.Length); // fileInfoHeaderSize
            uint headerEnd = (uint)ms.Position;
            ms.Write(blockBytes);

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan((int)headerSizePos, 4), headerEnd);
            return bytes;
        }

        private static byte[] BuildSingleBlockBundle(uint uncompressedSize, uint compressedSize, StorageBlockFlags blockFlags, byte[] blockPayload)
        {
            var blocksInfo = BuildBlocksInfoBytes(
                new[] { (uncompressedSize, compressedSize, blockFlags) },
                new[] { (0L, 16L, 4u, "CAB-bomb/data") });
            return BuildUnityFsV6RawHeader(
                0, (uint)blocksInfo.Length, (uint)blocksInfo.Length,
                ArchiveFlags.BlocksAndDirectoryInfoCombined,
                Concat(blocksInfo, blockPayload));
        }

        private static byte[] BuildLzmaHeaderWithDict(uint dictSize, int totalLength)
        {
            var buf = new byte[Math.Max(10, totalLength)];
            buf[0] = 0x5D; // lc=3, lp=0, pb=2
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(1, 4), dictSize);
            return buf;
        }

        private static byte[] BuildBlocksInfoBytes(
            IReadOnlyList<(uint uncompressedSize, uint compressedSize, StorageBlockFlags flags)> blocks,
            IReadOnlyList<(long offset, long size, uint flags, string path)> nodes)
        {
            using var ms = new MemoryStream();
            ms.Write(new byte[16]);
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

        private static byte[] CompressLz4OrRaw(byte[] input, CompressionType compressionType)
        {
            if (compressionType == CompressionType.None || input.Length == 0) return input;
            var level = compressionType == CompressionType.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
            var dst = new byte[LZ4Codec.MaximumOutputSize(input.Length)];
            int encoded = LZ4Codec.Encode(input, 0, input.Length, dst, 0, dst.Length, level);
            Assert.True(encoded > 0);
            return dst.AsSpan(0, encoded).ToArray();
        }

        private static byte[] CompressZstd(byte[] input)
        {
            var output = new byte[checked((int)ZstandardEncoder.GetMaxCompressedLength(input.Length))];
            Assert.True(ZstandardEncoder.TryCompress(input, output, out int written, quality: 1, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2));
            return output.AsSpan(0, written).ToArray();
        }

        private static byte[] ExtractFirstSerializedFileFromBundle(string fixtureRelPath)
        {
            var bundlePath = UnityFixtureCorpus.File(fixtureRelPath);
            using var fr = new FileReader(bundlePath);
            using var bundle = new BundleFile(fr);
            foreach (var f in bundle.fileList)
            {
                f.stream.Position = 0;
                using var ms = new MemoryStream();
                f.stream.CopyTo(ms);
                var data = ms.ToArray();
                using var checkMs = new MemoryStream(data, writable: false);
                using var checkReader = new FileReader(f.fileName ?? "entry.assets", checkMs);
                if (checkReader.FileType == FileType.AssetsFile)
                {
                    return data;
                }
            }
            throw new InvalidDataException($"No SerializedFile found inside fixture {fixtureRelPath}.");
        }

        private static byte[] BuildSyntheticSerializedFile(uint version, string unityVersion)
        {
            bool largeFiles = version >= 22;
            bool hasRefTypeHash = version >= 19;
            bool hasRefTypes = version >= 20;
            bool storesDeps = version >= 21;
            int headerSize = largeFiles ? 48 : 20;
            var objBlob = EncodeTextAssetBlob("SyntheticAsset", "hello fuzzing");

            var (nodeBytes, stringBuf, nodeCount) = BuildInlineTextAssetTypeTreeBlob(hasRefTypeHash);

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(true); // m_EnableTypeTree
            bw.Write(1);    // typeCount
            bw.Write((int)ClassIDType.TextAsset);
            bw.Write(false);       // m_IsStrippedType
            bw.Write((short)-1);   // m_ScriptTypeIndex
            bw.Write(new byte[16]); // m_OldTypeHash
            bw.Write(nodeCount);
            bw.Write(stringBuf.Length);
            bw.Write(nodeBytes);
            bw.Write(stringBuf);
            if (storesDeps) bw.Write(0); // m_TypeDependencies count

            bw.Write(1); // objectCount
            AlignStream(bw, ms, 4);
            bw.Write(10L); // PathID
            if (largeFiles) bw.Write(0L); else bw.Write(0u);
            bw.Write((uint)objBlob.Length);
            bw.Write(0); // type index

            bw.Write(0); // scriptTypes
            bw.Write(1); // externalsCount
            bw.Write((byte)0); // tempEmpty
            bw.Write(Guid.Empty.ToByteArray());
            bw.Write(0); // type
            bw.Write(Encoding.ASCII.GetBytes("external.assets\0"));

            if (hasRefTypes) bw.Write(0); // refTypesCount
            bw.Write((byte)0); // userInformation

            uint metadataSize = (uint)(ms.Position - headerSize);
            AlignStream(bw, ms, 16);
            long dataOffset = ms.Position;
            bw.Write(objBlob);
            bw.Flush();

            var bytes = ms.ToArray();
            if (largeFiles)
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), version);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
                BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
                BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), metadataSize);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4, 4), (uint)bytes.Length);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), version);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(12, 4), (uint)dataOffset);
            }
            return bytes;
        }

        private static byte[] BuildSyntheticFormat23SerializedFile()
        {
            var (nodeBytes, stringBuf, nodeCount) = BuildInlineTextAssetTypeTreeBlob(hasRefTypeHash: true);
            byte[] tthmBlock;
            using (var tMs = new MemoryStream())
            using (var tbw = new BinaryWriter(tMs, Encoding.UTF8, leaveOpen: true))
            {
                tbw.Write(TthmMagic);
                tbw.Write(23u);
                tbw.Write(nodeCount);
                tbw.Write(stringBuf.Length);
                tbw.Write(nodeBytes);
                tbw.Write(stringBuf);
                tbw.Flush();
                tthmBlock = tMs.ToArray();
            }

            var objBlob = EncodeTextAssetBlob("Format23Asset", "tthm payload");
            const int headerSize = 48;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes("6000.5.10f1\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(true);
            bw.Write(1);
            bw.Write((int)ClassIDType.TextAsset);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(new byte[16]);
            bw.Write(Enumerable.Range(0x10, 16).Select(i => (byte)i).ToArray()); // typeTreeHash
            bw.Write((uint)tthmBlock.Length);
            bw.Write(tthmBlock);
            bw.Write(0); // deps

            bw.Write(1);
            AlignStream(bw, ms, 4);
            bw.Write(23L);
            bw.Write(0L);
            bw.Write((uint)objBlob.Length);
            bw.Write(0);
            bw.Write(0); // scriptTypes
            bw.Write(0); // externals
            bw.Write(0); // refTypes
            bw.Write((byte)0);

            uint metadataSize = (uint)(ms.Position - headerSize);
            AlignStream(bw, ms, 16);
            long dataOffset = ms.Position;
            bw.Write(objBlob);
            bw.Flush();

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 23u);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static byte[] BuildSyntheticFormat28SharedTypeTreesFile()
        {
            var sharedHash = new Guid("11223344-5566-7788-99aa-bbccddeeff00");

            // Shared definition: string subtree (level 0: string, level 1: Array, level 2: int size, level 2: char data)
            byte[] sharedDefBlock = BuildFormat28TthmBlock(
                new (int Level, byte Flags, string Type, string Name, int ByteSize, int Meta, ulong RefHash)[]
                {
                    (0, 0, "string", "Base", -1, 0x8000, 0UL),
                    (1, 1, "Array", "Array", -1, 0x4000, 0UL),
                    (2, 0, "int", "size", 4, 0, 0UL),
                    (2, 0, "char", "data", 1, 0, 0UL),
                },
                Array.Empty<Guid>());

            // Root TextAsset tree referencing shared string subtree twice via SharedSubtreeFlag (0x20)
            byte[] rootBlock = BuildFormat28TthmBlock(
                new (int Level, byte Flags, string Type, string Name, int ByteSize, int Meta, ulong RefHash)[]
                {
                    (0, 0, "TextAsset", "Base", -1, 0x8000, 0UL),
                    (1, 0x20, "string", "m_Name", -1, 0x8000, 0UL),
                    (1, 0x20, "string", "m_Script", -1, 0x8000, 0UL),
                },
                new[] { sharedHash });

            var objBlob = EncodeTextAssetBlob("Format28Asset", "shared tree");
            const int headerSize = 48;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes("7000.0.0a22\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(true);
            bw.Write(1); // typeCount
            bw.Write((int)ClassIDType.TextAsset);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(new byte[16]);
            bw.Write(Enumerable.Range(0x20, 16).Select(i => (byte)i).ToArray()); // typeTreeHash
            bw.Write((uint)rootBlock.Length);
            bw.Write(rootBlock);
            bw.Write(0); // deps

            bw.Write(1); // objectCount
            AlignStream(bw, ms, 4);
            bw.Write(28L);
            bw.Write(0L);
            bw.Write((uint)objBlob.Length);
            bw.Write(0);
            bw.Write(0); // scriptTypes
            bw.Write(0); // externals
            bw.Write(0); // refTypes

            // SharedTypeTrees section (format 28)
            bw.Write(1); // 1 shared definition
            bw.Write(sharedHash.ToByteArray());
            bw.Write((uint)sharedDefBlock.Length);
            bw.Write(sharedDefBlock);

            bw.Write((byte)0); // userInformation
            uint metadataSize = (uint)(ms.Position - headerSize);
            AlignStream(bw, ms, 16);
            long dataOffset = ms.Position;
            bw.Write(objBlob);
            bw.Flush();

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 28u);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static byte[] BuildFormat28TthmBlock(
            (int Level, byte Flags, string Type, string Name, int ByteSize, int Meta, ulong RefHash)[] nodes,
            Guid[] sharedHashes)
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
                    bw.Write(n.ByteSize);
                    bw.Write(i);
                    bw.Write(n.Meta);
                    bw.Write(n.RefHash);
                }
            }
            var stringBuf = Encoding.ASCII.GetBytes(string.Concat(strings.Select(s => s + "\0")));

            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(TthmMagic);
                bw.Write(35u); // shared TypeTree data version
                bw.Write(nodes.Length);
                bw.Write(stringBuf.Length);
                bw.Write(nodeMs.ToArray());
                bw.Write(stringBuf);
                bw.Write(sharedHashes.Length);
                foreach (var g in sharedHashes) bw.Write(g.ToByteArray());
            }
            return ms.ToArray();
        }

        private static (byte[] NodeBytes, byte[] StringBuffer, int NodeCount) BuildInlineTextAssetTypeTreeBlob(bool hasRefTypeHash)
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
                    if (hasRefTypeHash) bw.Write(0UL);
                }
            }
            var stringBuffer = Encoding.ASCII.GetBytes(string.Concat(strings.Select(s => s + "\0")));
            return (nodeMs.ToArray(), stringBuffer, nodes.Length);
        }

        private static List<(string Name, byte[] Bytes)> BuildTargetedSerializedFileMutations(byte[] seed, string label)
        {
            var list = new List<(string, byte[])>();
            if (seed.Length < 48) return list;

            // 1) Flip endianness byte (offset 16)
            var flipEndian = (byte[])seed.Clone();
            flipEndian[16] = (byte)(flipEndian[16] == 0 ? 1 : 0);
            list.Add(("flip_endian", flipEndian));

            // 2) Legacy version < 9 with metadataSize > fileSize (would seek to negative Position!)
            var legacyNegSeek = (byte[])seed.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(legacyNegSeek.AsSpan(0, 4), 0x0001_0000u); // metadataSize
            BinaryPrimitives.WriteUInt32BigEndian(legacyNegSeek.AsSpan(4, 4), 64u);          // fileSize < metadataSize
            BinaryPrimitives.WriteUInt32BigEndian(legacyNegSeek.AsSpan(8, 4), 8u);           // version 8 (< 9)
            BinaryPrimitives.WriteUInt32BigEndian(legacyNegSeek.AsSpan(12, 4), 32u);         // dataOffset
            list.Add(("legacy_v8_neg_seek", legacyNegSeek));

            // 3) Legacy version 8 with fileSize - metadataSize > int.MaxValue
            var legacyHugeSeek = (byte[])seed.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(legacyHugeSeek.AsSpan(0, 4), 16u);
            BinaryPrimitives.WriteUInt32BigEndian(legacyHugeSeek.AsSpan(4, 4), 0xFFFF_FFFFu);
            BinaryPrimitives.WriteUInt32BigEndian(legacyHugeSeek.AsSpan(8, 4), 8u);
            BinaryPrimitives.WriteUInt32BigEndian(legacyHugeSeek.AsSpan(12, 4), 32u);
            list.Add(("legacy_v8_huge_seek", legacyHugeSeek));

            // 4) Unsupported future format version (e.g. 27, 99)
            var badVer = (byte[])seed.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(badVer.AsSpan(8, 4), 99u);
            list.Add(("unsupported_ver_99", badVer));

            // 5) Negative & past-EOF dataOffset (format 22+)
            if (BinaryPrimitives.ReadUInt32BigEndian(seed.AsSpan(8, 4)) >= 22)
            {
                var negData = (byte[])seed.Clone();
                BinaryPrimitives.WriteInt64BigEndian(negData.AsSpan(32, 8), -128L);
                list.Add(("neg_dataOffset", negData));

                var hugeData = (byte[])seed.Clone();
                BinaryPrimitives.WriteInt64BigEndian(hugeData.AsSpan(32, 8), long.MaxValue);
                list.Add(("huge_dataOffset", hugeData));
            }

            // 6) Truncated inside externals GUID (synthetic v17/21/22 have 1 external)
            int extMarker = seed.AsSpan().IndexOf("external.assets"u8);
            if (extMarker > 12)
            {
                list.Add(("trunc_external_guid", seed.AsSpan(0, extMarker - 10).ToArray()));
            }

            // 7) Format 28 shared subtree node index int.MaxValue overflow test
            if (label == "sf_v28_shared")
            {
                int firstTthm = seed.AsSpan().IndexOf(new byte[] { 0x6D, 0x68, 0x74, 0x74 });
                if (firstTthm > 0 && firstTthm + 16 + 32 <= seed.Length)
                {
                    var overflowIdx = (byte[])seed.Clone();
                    // Node 0's m_Index is at offset 16 + 16 = 32 within tthm block
                    BinaryPrimitives.WriteInt32LittleEndian(overflowIdx.AsSpan(firstTthm + 16 + 16, 4), int.MaxValue);
                    list.Add(("v28_node_index_overflow", overflowIdx));
                }
            }

            return list;
        }

        private static byte[] BuildFormat22MultiObjectIsolationFile(byte[] healthyA, byte[] corruptShort, byte[] healthyB)
        {
            const int headerSize = 48;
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

            long healthyAStart = 0;
            long healthyBStart = (healthyA.Length + 7) & ~7;
            long corruptTailStart = healthyBStart + ((healthyB.Length + 7) & ~7);

            bw.Write(5); // 5 objects
            // 101: healthyA
            AlignStream(bw, ms, 4);
            bw.Write(101L); bw.Write(healthyAStart); bw.Write((uint)healthyA.Length); bw.Write(0);
            // 102: negative byteStart (results in byteStart < 0 after adding dataOffset)
            AlignStream(bw, ms, 4);
            bw.Write(102L); bw.Write(-10_000L); bw.Write(32u); bw.Write(0);
            // 103: huge byteStart (near long.MaxValue)
            AlignStream(bw, ms, 4);
            bw.Write(103L); bw.Write(long.MaxValue - 1024L); bw.Write(32u); bw.Write(0);
            // 104: truncated byteSize past EOF
            AlignStream(bw, ms, 4);
            bw.Write(104L); bw.Write(corruptTailStart); bw.Write(4096u); bw.Write(0);
            // 105: healthyB
            AlignStream(bw, ms, 4);
            bw.Write(105L); bw.Write(healthyBStart); bw.Write((uint)healthyB.Length); bw.Write(0);

            bw.Write(0); // scriptTypes
            bw.Write(0); // externals
            bw.Write(0); // refTypes
            bw.Write((byte)0);

            uint metadataSize = (uint)(ms.Position - headerSize);
            AlignStream(bw, ms, 16);
            long dataOffset = ms.Position;
            bw.Write(healthyA);
            while ((ms.Position - dataOffset) % 8 != 0) bw.Write((byte)0);
            bw.Write(healthyB);
            while ((ms.Position - dataOffset) % 8 != 0) bw.Write((byte)0);
            bw.Write(corruptShort);
            bw.Flush();

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 22u);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static SerializedFile CreateSyntheticSerializedFileHolder(
            byte[] payload,
            EndianType endian,
            SerializedFileFormatVersion formatVersion,
            out ObjectInfo info,
            List<SerializedType>? refTypes = null)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.fileName = "synthetic_fuzz.assets";
            sf.fullName = "synthetic_fuzz.assets";
            sf.version = new[] { 2022, 3, 20, 1 };
            sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
            sf.header = new SerializedFileHeader { m_Version = formatVersion };
            sf.m_RefTypes = refTypes;
            sf.reader = FileReader.OpenPlain("synthetic_fuzz.assets", new MemoryStream(payload, writable: false));
            sf.reader.Endian = endian;

            info = new ObjectInfo
            {
                m_PathID = 1,
                byteStart = 0,
                byteSize = (uint)payload.Length,
                classID = (int)ClassIDType.MonoBehaviour
            };
            return sf;
        }

        private static TypeTree BuildIntArrayTypeTree() => new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new TypeTreeNode("Root", "Base", 0, false),
                new TypeTreeNode("vector", "m_Items", 1, false),
                new TypeTreeNode("Array", "Array", 2, false),
                new TypeTreeNode("int", "size", 3, false),
                new TypeTreeNode("int", "data", 3, false),
            }
        };

        private static TypeTree BuildIntStringMapTypeTree() => new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new TypeTreeNode("Root", "Base", 0, false),
                new TypeTreeNode("map", "m_Lookup", 1, false),
                new TypeTreeNode("Array", "Array", 2, false),
                new TypeTreeNode("int", "size", 3, false),
                new TypeTreeNode("pair", "data", 3, false),
                new TypeTreeNode("int", "first", 4, false),
                new TypeTreeNode("string", "second", 4, true),
                new TypeTreeNode("Array", "Array", 5, true),
                new TypeTreeNode("int", "size", 6, false),
                new TypeTreeNode("char", "data", 6, false) { m_ByteSize = 1 },
            }
        };

        private static TypeTree BuildTypelessDataTypeTree() => new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new TypeTreeNode("Root", "Base", 0, false),
                new TypeTreeNode("TypelessData", "m_Blob", 1, false),
                new TypeTreeNode("int", "size", 2, false),
                new TypeTreeNode("UInt8", "data", 2, false),
            }
        };

        private static TypeTree BuildSingleStringTypeTree() => new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new TypeTreeNode("Root", "Base", 0, false),
                new TypeTreeNode("string", "m_Text", 1, true),
                new TypeTreeNode("Array", "Array", 2, true),
                new TypeTreeNode("int", "size", 3, false),
                new TypeTreeNode("char", "data", 3, false) { m_ByteSize = 1 },
            }
        };

        private static TypeTree BuildEmptyStructArrayTypeTree() => new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new TypeTreeNode("Root", "Base", 0, false),
                new TypeTreeNode("vector", "m_EmptyItems", 1, false),
                new TypeTreeNode("Array", "Array", 2, false),
                new TypeTreeNode("int", "size", 3, false),
                new TypeTreeNode("EmptyStruct", "data", 3, false),
            }
        };

        private static List<SerializedType> BuildPayloadRecordRefTypes() => new List<SerializedType>
        {
            new SerializedType
            {
                m_KlassName = "PayloadRecord",
                m_NameSpace = "Synthetic.Test",
                m_AsmName = "SyntheticAsm",
                m_Type = new TypeTree
                {
                    m_Nodes = new List<TypeTreeNode>
                    {
                        new TypeTreeNode("PayloadRecord", "Base", 0, false),
                        new TypeTreeNode("int", "m_Value", 1, false),
                        new TypeTreeNode("string", "m_Tag", 1, true),
                        new TypeTreeNode("Array", "Array", 2, true),
                        new TypeTreeNode("int", "size", 3, false),
                        new TypeTreeNode("char", "data", 3, false) { m_ByteSize = 1 },
                    }
                }
            }
        };

        private static (TypeTree Tree, List<SerializedType> RefTypes, byte[] Payload) BuildManagedReferencesV1Seed()
        {
            var tree = new TypeTree
            {
                m_Nodes = new List<TypeTreeNode>
                {
                    new TypeTreeNode("MonoBehaviour", "Base", 0, false),
                    new TypeTreeNode("ManagedReferencesRegistry", "references", 1, false),
                    new TypeTreeNode("int", "version", 2, false),
                    new TypeTreeNode("ReferencedObject", "00000000", 2, false),
                    new TypeTreeNode("ReferencedManagedType", "type", 3, false),
                    new TypeTreeNode("string", "class", 4, true),
                    new TypeTreeNode("string", "ns", 4, true),
                    new TypeTreeNode("string", "asm", 4, true),
                    new TypeTreeNode("ReferencedObjectData", "data", 3, false),
                    new TypeTreeNode("int", "m_Trailing", 1, false),
                }
            };

            using var ms = new MemoryStream();
            WriteInt32LE(ms, 1); // version = 1
            WriteAlignedStringLE(ms, "PayloadRecord");
            WriteAlignedStringLE(ms, "Synthetic.Test");
            WriteAlignedStringLE(ms, "SyntheticAsm");
            WriteInt32LE(ms, 42);
            WriteAlignedStringLE(ms, "v1-item");
            // Terminus sentinel
            WriteAlignedStringLE(ms, "Terminus");
            WriteAlignedStringLE(ms, "UnityEngine.DMAT");
            WriteAlignedStringLE(ms, "FAKE_ASM");
            WriteInt32LE(ms, 999);
            return (tree, BuildPayloadRecordRefTypes(), ms.ToArray());
        }

        private static (TypeTree Tree, List<SerializedType> RefTypes, byte[] Payload) BuildManagedReferencesV2Seed()
        {
            var tree = new TypeTree
            {
                m_Nodes = new List<TypeTreeNode>
                {
                    new TypeTreeNode("MonoBehaviour", "Base", 0, false),
                    new TypeTreeNode("ManagedReferencesRegistry", "references", 1, false),
                    new TypeTreeNode("int", "version", 2, false),
                    new TypeTreeNode("vector", "RefIds", 2, false),
                    new TypeTreeNode("Array", "Array", 3, false),
                    new TypeTreeNode("int", "size", 4, false),
                    new TypeTreeNode("ReferencedObject", "data", 4, false),
                    new TypeTreeNode("SInt64", "rid", 5, false),
                    new TypeTreeNode("ReferencedManagedType", "type", 5, false),
                    new TypeTreeNode("string", "class", 6, true),
                    new TypeTreeNode("string", "ns", 6, true),
                    new TypeTreeNode("string", "asm", 6, true),
                    new TypeTreeNode("ReferencedObjectData", "data", 5, false),
                }
            };

            using var ms = new MemoryStream();
            WriteInt32LE(ms, 2); // version = 2
            WriteInt32LE(ms, 2); // 2 RefIds
            WriteInt64LE(ms, -2L);
            WriteAlignedStringLE(ms, "");
            WriteAlignedStringLE(ms, "");
            WriteAlignedStringLE(ms, "");
            WriteInt64LE(ms, 100L);
            WriteAlignedStringLE(ms, "PayloadRecord");
            WriteAlignedStringLE(ms, "Synthetic.Test");
            WriteAlignedStringLE(ms, "SyntheticAsm");
            WriteInt32LE(ms, 77);
            WriteAlignedStringLE(ms, "v2-item");
            return (tree, BuildPayloadRecordRefTypes(), ms.ToArray());
        }

        private static (TypeTree Tree, List<SerializedType> RefTypes, byte[] Payload) BuildManagedReferencesV3Seed()
        {
            var markerNode = new TypeTreeNode("int", "m_Sentinel", 1, false) { m_TypeFlags = 0x10 };
            var tree = new TypeTree
            {
                m_Nodes = new List<TypeTreeNode>
                {
                    new TypeTreeNode("MonoBehaviour", "Base", 0, false),
                    markerNode,
                }
            };

            byte[] entryPayload;
            using (var eMs = new MemoryStream())
            {
                WriteInt32LE(eMs, 123);
                WriteAlignedStringLE(eMs, "v3-item");
                entryPayload = eMs.ToArray();
            }

            byte[] frameBody;
            using (var fMs = new MemoryStream())
            {
                WriteInt32LE(fMs, 1); // typeCount = 1
                WriteAlignedStringLE(fMs, "PayloadRecord");
                WriteAlignedStringLE(fMs, "Synthetic.Test");
                WriteAlignedStringLE(fMs, "SyntheticAsm");
                WriteInt32LE(fMs, 2); // entryCount = 2
                WriteInt64LE(fMs, -2L); WriteInt32LE(fMs, -1); WriteUInt32LE(fMs, 0u);
                WriteInt64LE(fMs, 501L); WriteInt32LE(fMs, 0); WriteUInt32LE(fMs, (uint)entryPayload.Length);
                fMs.Write(entryPayload);
                frameBody = fMs.ToArray();
            }

            using var ms = new MemoryStream();
            WriteInt32LE(ms, 3); // registry version = 3
            WriteUInt32LE(ms, (uint)frameBody.Length);
            ms.Write(frameBody);
            WriteInt32LE(ms, 4242); // m_Sentinel
            return (tree, BuildPayloadRecordRefTypes(), ms.ToArray());
        }

        private static void VerifyValidRegistrySeed(TypeTree tree, List<SerializedType> refTypes, byte[] payload, SerializedFileFormatVersion fmt)
        {
            var sf = CreateSyntheticSerializedFileHolder(payload, EndianType.LittleEndian, fmt, out var info, refTypes);
            using var reader = new ObjectReader(sf.reader, sf, info);
            var dict = TypeTreeHelper.ReadType(tree, reader);
            Assert.Equal(payload.Length, reader.Position);
            Assert.NotEmpty(dict);
            var dump = TypeTreeHelper.ReadTypeString(tree, reader);
            Assert.Equal(payload.Length, reader.Position);
            Assert.False(string.IsNullOrWhiteSpace(dump));
            reader.Reset();
            int idx = 0;
            TypeTreeHelper.SkipNode(tree.m_Nodes, TypeTreeHelper.GetNextSiblingTable(tree.m_Nodes), reader, ref idx);
            Assert.Equal(payload.Length, reader.Position);
        }

        private static int ComputeTestTextureByteSize(TextureFormat format, int width, int height)
        {
            int pixels = width * height;
            int blocks = ((width + 3) / 4) * ((height + 3) / 4);
            return format switch
            {
                TextureFormat.RGBA32 => pixels * 4,
                TextureFormat.RGBAHalf => pixels * 8,
                TextureFormat.RGBAFloat => pixels * 16,
                TextureFormat.DXT1 or TextureFormat.ETC2_RGB or TextureFormat.PVRTC_RGBA4 => blocks * 8,
                TextureFormat.DXT5 or TextureFormat.BC7 or TextureFormat.ETC2_RGBA8 or TextureFormat.ASTC_RGBA_4x4 => blocks * 16,
                _ => 64
            };
        }

        private static Texture2D CreateSyntheticTexture2D(
            int width,
            int height,
            TextureFormat format,
            byte[] imageBytes,
            BuildTarget platform,
            int[] version,
            byte[]? platformBlob = null)
        {
            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.m_Name = "fuzz_tex";
            tex.m_Width = width;
            tex.m_Height = height;
            tex.m_TextureFormat = format;
            tex.m_MipCount = 1;
            tex.m_MipMap = false;
            tex.version = version;
            tex.platform = platform;
            tex.m_PlatformBlob = platformBlob;
            tex.image_data = new ResourceReader(imageBytes);
            return tex;
        }

        private static Texture2DArray CreateSyntheticTexture2DArray(
            int width,
            int height,
            int depth,
            int mipCount,
            TextureFormat format,
            uint dataSize,
            byte[] payload)
        {
            var arr = (Texture2DArray)RuntimeHelpers.GetUninitializedObject(typeof(Texture2DArray));
            arr.m_Name = "fuzz_tex_array";
            arr.m_Width = width;
            arr.m_Height = height;
            arr.m_Depth = depth;
            arr.m_MipCount = mipCount;
            arr.m_TextureFormat = format;
            arr.m_DataSize = dataSize;
            arr.version = new[] { 2022, 3, 20, 1 };
            arr.platform = BuildTarget.StandaloneWindows64;
            arr.image_data = new ResourceReader(payload);
            typeof(Texture2DArray).GetProperty(nameof(Texture2DArray.IsFormatSupported))!.SetValue(arr, true);
            typeof(Texture2DArray).GetProperty(nameof(Texture2DArray.IsTruncated))!.SetValue(arr, false);
            return arr;
        }

        private static byte[] BuildFsb5VorbisSeed()
        {
            using var pktMs = new MemoryStream();
            Span<byte> lenBuf = stackalloc byte[2];
            var packets = new[]
            {
                new byte[] { 0x00, 0x11, 0x22, 0x33 },
                new byte[] { 0x02, 0x44, 0x55, 0x66, 0x77 },
            };
            foreach (var p in packets)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(lenBuf, (ushort)p.Length);
                pktMs.Write(lenBuf);
                pktMs.Write(p);
            }
            pktMs.WriteByte(0);
            pktMs.WriteByte(0);
            while (pktMs.Length % 32 != 0) pktMs.WriteByte(0);

            var loopPayload = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(loopPayload.AsSpan(0, 4), 16u);
            BinaryPrimitives.WriteUInt32LittleEndian(loopPayload.AsSpan(4, 4), 256u);
            var vorbisPayload = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(vorbisPayload, KnownVorbisSetupCrc32);

            var chunks = Concat(
                BuildFsb5Chunk(Fsb5VorbisReconstructor.ChunkTypeLoop, moreChunks: true, loopPayload),
                BuildFsb5Chunk(Fsb5VorbisReconstructor.ChunkTypeVorbisData, moreChunks: false, vorbisPayload));
            return BuildFsb5SingleSample(UnityAudioCodec.Vorbis, freqId: 8u, chBits: 1u, sampleCount: 576u, chunks, pktMs.ToArray());
        }

        private static byte[] BuildFsb5MultiSubsoundSeed()
        {
            var freqChunk = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(freqChunk, 48000u);
            var chChunk = new byte[] { 2 };
            var chunks0 = Concat(BuildFsb5Chunk(1u, true, chChunk), BuildFsb5Chunk(2u, false, freqChunk));

            const uint headerSize = 60u;
            var s0Data = CreateDeterministicBytes(128, 12);
            var s1Data = CreateDeterministicBytes(128, 13);
            uint sampleHeadersSize = (uint)(8 + chunks0.Length + 8);
            uint totalAudioSize = 256u;

            var container = new byte[headerSize + sampleHeadersSize + totalAudioSize];
            Encoding.ASCII.GetBytes("FSB5").CopyTo(container, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(8, 4), 2u);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(12, 4), sampleHeadersSize);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(16, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(20, 4), totalAudioSize);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(24, 4), (uint)UnityAudioCodec.Pcm16);

            int pos = (int)headerSize;
            BinaryPrimitives.WriteUInt64LittleEndian(container.AsSpan(pos, 8), PackFsb5Meta(true, 8u, 1u, 0u, 32u));
            pos += 8;
            Buffer.BlockCopy(chunks0, 0, container, pos, chunks0.Length);
            pos += chunks0.Length;
            BinaryPrimitives.WriteUInt64LittleEndian(container.AsSpan(pos, 8), PackFsb5Meta(false, 8u, 0u, 4u, 64u));

            int audioBase = (int)(headerSize + sampleHeadersSize);
            Buffer.BlockCopy(s0Data, 0, container, audioBase, s0Data.Length);
            Buffer.BlockCopy(s1Data, 0, container, audioBase + 128, s1Data.Length);
            return container;
        }

        private static List<(string Name, byte[] Bytes)> BuildTargetedFsb5Mutations(byte[] seed)
        {
            var list = new List<(string, byte[])>();
            if (seed.Length < 68) return list;

            // Huge numSamples
            var hugeSamples = (byte[])seed.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(hugeSamples.AsSpan(8, 4), 0x7FFF_FFFFu);
            list.Add(("huge_numSamples", hugeSamples));

            // Huge SampleCount (all 30 bits set = 1,073,741,823 samples)
            var hugeSampleCount = (byte[])seed.Clone();
            ulong rawMeta = BinaryPrimitives.ReadUInt64LittleEndian(hugeSampleCount.AsSpan(60, 8));
            rawMeta |= 0x3FFFFFFFUL << 34;
            BinaryPrimitives.WriteUInt64LittleEndian(hugeSampleCount.AsSpan(60, 8), rawMeta);
            list.Add(("huge_sampleCount", hugeSampleCount));

            // Out-of-range DataOffset (all 27 bits set)
            var oobOffset = (byte[])seed.Clone();
            ulong rawOff = BinaryPrimitives.ReadUInt64LittleEndian(oobOffset.AsSpan(60, 8));
            rawOff |= 0x7FFFFFFUL << 7;
            BinaryPrimitives.WriteUInt64LittleEndian(oobOffset.AsSpan(60, 8), rawOff);
            list.Add(("oob_dataOffset", oobOffset));

            // Bogus codec id
            var badCodec = (byte[])seed.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badCodec.AsSpan(24, 4), 0xFFFFu);
            list.Add(("bogus_codec", badCodec));

            // FSB5 version 0 (64-byte header)
            var ver0 = (byte[])seed.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(ver0.AsSpan(4, 4), 0u);
            list.Add(("ver0_header64", ver0));

            // Huge sizeOfSampleHeaders / sizeOfNameTable / sizeOfData
            var hugeHeaders = (byte[])seed.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(hugeHeaders.AsSpan(12, 4), 0xFFFF_FFF0u);
            list.Add(("huge_sampleHeadersSize", hugeHeaders));

            return list;
        }

        private static byte[] BuildFsb5SingleSample(
            UnityAudioCodec codec, uint freqId, uint chBits, uint sampleCount, byte[] chunks, byte[] audioData)
        {
            const uint headerSize = 60u;
            uint sampleHeadersSize = (uint)(8 + chunks.Length);
            uint paddedAudio = (uint)((audioData.Length + 31) & ~31);
            var container = new byte[headerSize + sampleHeadersSize + paddedAudio];
            Encoding.ASCII.GetBytes("FSB5").CopyTo(container, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(8, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(12, 4), sampleHeadersSize);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(16, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(20, 4), paddedAudio);
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(24, 4), (uint)codec);

            ulong meta = PackFsb5Meta(chunks.Length > 0, freqId, chBits, 0u, sampleCount);
            BinaryPrimitives.WriteUInt64LittleEndian(container.AsSpan((int)headerSize, 8), meta);
            if (chunks.Length > 0) Buffer.BlockCopy(chunks, 0, container, (int)headerSize + 8, chunks.Length);
            Buffer.BlockCopy(audioData, 0, container, (int)(headerSize + sampleHeadersSize), audioData.Length);
            return container;
        }

        private static ulong PackFsb5Meta(bool hasChunks, uint freqId, uint chBits, uint dataOffsetBlocks32, uint sampleCount) =>
            (hasChunks ? 1UL : 0UL)
            | ((ulong)(freqId & 0xFu) << 1)
            | ((ulong)(chBits & 0x3u) << 5)
            | ((ulong)(dataOffsetBlocks32 & 0x7FFFFFFu) << 7)
            | ((ulong)(sampleCount & 0x3FFFFFFFu) << 34);

        private static byte[] BuildFsb5Chunk(uint chunkType, bool moreChunks, byte[] payload)
        {
            var chunk = new byte[4 + payload.Length];
            uint header = (moreChunks ? 1u : 0u) | (((uint)payload.Length & 0xFFFFFFu) << 1) | ((chunkType & 0x7Fu) << 25);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(0, 4), header);
            Buffer.BlockCopy(payload, 0, chunk, 4, payload.Length);
            return chunk;
        }

        private static byte[] EncodeTextAssetBlob(string name, string script)
        {
            using var ms = new MemoryStream();
            WriteAlignedStringLE(ms, name);
            WriteAlignedStringLE(ms, script);
            return ms.ToArray();
        }

        private static byte[] CreateDeterministicBytes(int length, int seed)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++) data[i] = (byte)((i * 31 + seed * 17 + 5) & 0xFF);
            return data;
        }

        private static byte[] CreateCompressibleBytes(int length, int seed)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++) data[i] = (byte)(((i / 16) * 23 + seed + (i & 3)) & 0xFF);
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

        private static void WriteUInt16BE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
        private static void WriteInt32BE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
        private static void WriteUInt32BE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
        private static void WriteInt64BE(Stream s, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); s.Write(b); }

        private static void WriteInt32LE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); s.Write(b); }
        private static void WriteUInt32LE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
        private static void WriteInt64LE(Stream s, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, v); s.Write(b); }

        private static void WriteAlignedStringLE(Stream s, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            WriteInt32LE(s, bytes.Length);
            s.Write(bytes, 0, bytes.Length);
            while (s.Position % 4 != 0) s.WriteByte(0);
        }

        private static void AlignStream(BinaryWriter bw, MemoryStream ms, int alignment)
        {
            while (ms.Position % alignment != 0) bw.Write((byte)0);
        }

        private static string CreateTempDir(string suffix)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"AssetStudio_Fuzz_{suffix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch
            {
            }
        }
    }
}
