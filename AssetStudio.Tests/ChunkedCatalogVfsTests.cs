#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AssetStudio.Containers;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class ChunkedCatalogVfsTests : IDisposable
{
    private readonly string _tempRoot;

    // Synthetic test keys (never real cryptographic secrets).
    private static readonly byte[] TestKeyA = Enumerable.Range(1, 32).Select(static i => (byte)i).ToArray();
    private static readonly byte[] TestKeyB = Enumerable.Range(101, 32).Select(static i => (byte)i).ToArray();

    public ChunkedCatalogVfsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"AssetStudio_ChunkedVfsTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        ChunkedCatalogVfsRegistry.ClearProfiles();
    }

    public void Dispose()
    {
        ChunkedCatalogVfsRegistry.ClearProfiles();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore transient AV/indexer cleanup locks on temp directories.
        }
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    public void PlaintextCatalog_Versions3To5_OpenKeylesslyAndStreamEntriesExact(int codeVersion, bool useLegacyHighRawVersion)
    {
        string root = CreateSubDir($"plain_v{codeVersion}_{useLegacyHighRawVersion}");
        string groupDir = Path.Combine(root, "VFS", "0A1B2C3D");
        Directory.CreateDirectory(groupDir);

        byte[] payloadA = Encoding.UTF8.GetBytes("UnityFS\0synthetic-bundle-payload-alpha-0123456789");
        byte[] payloadB = Enumerable.Range(0, 4096).Select(static i => (byte)((i * 37) & 0xFF)).ToArray();

        var chunkBytes = ConcatBytes(payloadA, payloadB);
        byte[] chunkMd5 = MD5.HashData(chunkBytes);
        string chunkMd5Hex = Convert.ToHexString(chunkMd5);
        string chunkPath = Path.Combine(groupDir, chunkMd5Hex + ".chk");
        File.WriteAllBytes(chunkPath, chunkBytes);

        var entries = new[]
        {
            new SyntheticEntry("Data/Bundles/alpha.ab", 0, payloadA.Length, UseEncrypt: false, IvSeed: 0),
            new SyntheticEntry("Data/Streaming/blob.bytes", payloadA.Length, payloadB.Length, UseEncrypt: false, IvSeed: 0)
        };

        byte[] catalogBytes = BuildCatalogBytes(
            codeVersion: codeVersion,
            catalogVersion: useLegacyHighRawVersion ? 4200 : 12345,
            useLegacyRawVersionShorthand: useLegacyHighRawVersion,
            groupName: "BundleGroup",
            dirHash: 0x0A1B2C3DL,
            blockType: 11,
            chunks: new[] { new SyntheticChunk(chunkMd5, chunkBytes.Length, 11, entries) },
            cipherKind: ChunkedVfsCipherKind.None,
            key32: null,
            verifyCrc32: true);

        File.WriteAllBytes(Path.Combine(groupDir, "0A1B2C3D.blc"), catalogBytes);

        // Keyless open via registry with ZERO user profiles registered.
        Assert.True(ChunkedCatalogVfsRegistry.TryOpenRoot(root, out var reader));
        Assert.NotNull(reader);

        using (reader!)
        {
            Assert.Equal(2, reader.EntryCount);
            Assert.Equal(1, reader.ChunkCount);
            Assert.Equal(0, reader.MissingChunkCount);
            var summary = Assert.Single(reader.Catalogs);
            Assert.Equal(codeVersion, summary.CodeVersion);
            Assert.Equal("BundleGroup", summary.GroupName);

            Assert.True(reader.TryFindEntry("Data/Bundles/alpha.ab", out int idxA));
            Assert.True(reader.TryFindEntry(reader.GetVirtualPath(idxA), out int idxAByVirtual));
            Assert.Equal(idxA, idxAByVirtual);

            using (var streamA = reader.OpenEntryStream(idxA))
            {
                Assert.Equal(payloadA, ReadAllBytes(streamA));
            }

            Assert.True(reader.TryFindEntry("Data/Streaming/blob.bytes", out int idxB));
            using (var streamB = reader.OpenEntryStream(idxB))
            {
                Assert.Equal(payloadB, ReadAllBytes(streamB));
            }
        }
    }

    [Fact]
    public void ChaCha20Catalog_V5_DecryptsCatalogAndMixedPlainAndEncryptedEntriesWithRandomAccessSeek()
    {
        string root = CreateSubDir("chacha20_v5");
        string groupDir = Path.Combine(root, "VFS", "775A31D1");
        Directory.CreateDirectory(groupDir);

        byte[] plainBundlePayload = Enumerable.Range(0, 1500).Select(static i => (byte)((i * 13 + 7) & 0xFF)).ToArray();
        byte[] encryptedJsonPlaintext = Encoding.UTF8.GetBytes(
            "{\"title\":\"synthetic-config\",\"items\":[" +
            string.Join(",", Enumerable.Range(0, 64).Select(static i => $"{{\"id\":{i},\"val\":\"entry_{i:D3}\"}}")) +
            "]}");
        long ivSeed = 0x1122334455667788L;
        byte[] encryptedJsonCiphertext = EncryptEntryChaCha20(encryptedJsonPlaintext, TestKeyA, entryNoncePrefix: 3, ivSeed: ivSeed, initialCounter: 1u);

        Assert.NotEqual(encryptedJsonPlaintext, encryptedJsonCiphertext);

        byte[] chunkBytes = ConcatBytes(plainBundlePayload, encryptedJsonCiphertext);
        byte[] chunkMd5 = MD5.HashData(chunkBytes);
        string chunkPath = Path.Combine(groupDir, Convert.ToHexString(chunkMd5) + ".chk");
        File.WriteAllBytes(chunkPath, chunkBytes);

        var entries = new[]
        {
            new SyntheticEntry("Data/Bundles/mesh01.ab", 0, plainBundlePayload.Length, UseEncrypt: false, IvSeed: 0),
            new SyntheticEntry("Data/Json/config.json", plainBundlePayload.Length, encryptedJsonCiphertext.Length, UseEncrypt: true, IvSeed: ivSeed)
        };

        byte[] catalogBytes = BuildCatalogBytes(
            codeVersion: 5,
            catalogVersion: 28793826,
            useLegacyRawVersionShorthand: false,
            groupName: "MixedGroup",
            dirHash: 0x775A31D1L,
            blockType: 19,
            chunks: new[] { new SyntheticChunk(chunkMd5, chunkBytes.Length, 19, entries) },
            cipherKind: ChunkedVfsCipherKind.ChaCha20,
            key32: TestKeyA,
            verifyCrc32: true);

        File.WriteAllBytes(Path.Combine(groupDir, "775A31D1.blc"), catalogBytes);

        var profile = new ChunkedCatalogVfsProfile
        {
            ProfileId = "test-chacha-v5",
            CipherKind = ChunkedVfsCipherKind.ChaCha20,
            KeyHex = Convert.ToHexString(TestKeyA),
            InitialCounter = 1u,
            CatalogNonceLength = 12,
            EntryNoncePrefix = 3,
            VerifyTrailingCrc32 = true
        };

        Assert.True(ChunkedCatalogVfsReader.TryOpen(root, profile, out var reader));
        Assert.NotNull(reader);

        using (reader!)
        {
            Assert.Equal(2, reader.EntryCount);

            // Unencrypted entry should stream directly as SubStream with zero cipher wrapper.
            Assert.True(reader.TryFindEntry("Data/Bundles/mesh01.ab", out int bundleIdx));
            Assert.False(reader.GetEntry(bundleIdx).IsEncrypted);
            using (var s = reader.OpenEntryStream(bundleIdx))
            {
                Assert.IsType<SubStream>(s);
                Assert.Equal(plainBundlePayload, ReadAllBytes(s));
            }

            // Encrypted entry should stream via seekable CipherTransformStream and match across random seeks.
            Assert.True(reader.TryFindEntry("Data/Json/config.json", out int jsonIdx));
            Assert.True(reader.GetEntry(jsonIdx).IsEncrypted);
            using (var s = reader.OpenEntryStream(jsonIdx))
            {
                Assert.IsType<CipherTransformStream>(s);
                Assert.Equal(encryptedJsonPlaintext.Length, s.Length);
                Assert.Equal(encryptedJsonPlaintext, ReadAllBytes(s));

                // Random-access seek across multiple 64-byte ChaCha20 block boundaries.
                int[] probeOffsets = { 0, 17, 63, 64, 65, 191, 500, encryptedJsonPlaintext.Length - 31 };
                byte[] probeBuf = new byte[31];
                foreach (int off in probeOffsets)
                {
                    s.Seek(off, SeekOrigin.Begin);
                    int n = s.Read(probeBuf, 0, probeBuf.Length);
                    Assert.Equal(probeBuf.Length, n);
                    Assert.Equal(encryptedJsonPlaintext.AsSpan(off, probeBuf.Length).ToArray(), probeBuf);
                }
            }
        }
    }

    [Fact]
    public void CorruptCrc32OrWrongKey_RejectedCleanlyWithoutUnhandledExceptions()
    {
        string root = CreateSubDir("corrupt_and_wrong_key");
        string groupDir = Path.Combine(root, "VFS", "12345678");
        Directory.CreateDirectory(groupDir);

        byte[] chunkBytes = Encoding.UTF8.GetBytes("chunk-data-payload");
        byte[] chunkMd5 = MD5.HashData(chunkBytes);
        File.WriteAllBytes(Path.Combine(groupDir, Convert.ToHexString(chunkMd5) + ".chk"), chunkBytes);

        byte[] validCatalog = BuildCatalogBytes(
            codeVersion: 5,
            catalogVersion: 500,
            useLegacyRawVersionShorthand: false,
            groupName: "SecureGroup",
            dirHash: 0x12345678L,
            blockType: 11,
            chunks: new[]
            {
                new SyntheticChunk(chunkMd5, chunkBytes.Length, 11, new[]
                {
                    new SyntheticEntry("Data/Bundles/secure.ab", 0, chunkBytes.Length, false, 0)
                })
            },
            cipherKind: ChunkedVfsCipherKind.ChaCha20,
            key32: TestKeyA,
            verifyCrc32: true);

        string blcPath = Path.Combine(groupDir, "12345678.blc");
        File.WriteAllBytes(blcPath, validCatalog);

        // Wrong key must return false cleanly without throwing.
        var wrongProfile = new ChunkedCatalogVfsProfile
        {
            ProfileId = "wrong-key",
            CipherKind = ChunkedVfsCipherKind.ChaCha20,
            KeyHex = Convert.ToHexString(TestKeyB),
            VerifyTrailingCrc32 = true
        };
        Assert.False(ChunkedCatalogVfsReader.TryParseCatalogFile(blcPath, wrongProfile, out _, out string? wrongKeyErr));
        Assert.False(string.IsNullOrEmpty(wrongKeyErr));
        Assert.False(ChunkedCatalogVfsReader.TryOpen(root, wrongProfile, out _));

        // Corrupt 1 bit inside ciphertext -> CRC32 mismatch even with correct key.
        byte[] corruptedCatalog = (byte[])validCatalog.Clone();
        corruptedCatalog[20] ^= 0x01;
        File.WriteAllBytes(blcPath, corruptedCatalog);

        var rightProfile = new ChunkedCatalogVfsProfile
        {
            ProfileId = "right-key",
            CipherKind = ChunkedVfsCipherKind.ChaCha20,
            KeyHex = Convert.ToHexString(TestKeyA),
            VerifyTrailingCrc32 = true
        };
        Assert.False(ChunkedCatalogVfsReader.TryParseCatalogFile(blcPath, rightProfile, out _, out string? crcErr));
        Assert.Contains("CRC32", crcErr, StringComparison.OrdinalIgnoreCase);
        Assert.False(ChunkedCatalogVfsReader.TryOpen(root, rightProfile, out _));
    }

    [Fact]
    public void MultiLayerOverlay_HigherVersionWins_UniqueGroupsMerge_AndCrossLayerChunkFallbackWorks()
    {
        string root = CreateSubDir("overlay_merge");
        string baseVfs = Path.Combine(root, "BaseLayer", "VFS");
        string patchVfs = Path.Combine(root, "PatchLayer", "VFS");

        // Group A (AAAAAAAA): Base has newer version (200) than Patch (150) -> Base MUST win.
        byte[] aBaseData = Encoding.UTF8.GetBytes("groupA-from-base-v200");
        byte[] aBaseMd5 = MD5.HashData(aBaseData);
        byte[] aPatchData = Encoding.UTF8.GetBytes("groupA-from-patch-v150-stale");
        byte[] aPatchMd5 = MD5.HashData(aPatchData);

        WriteGroup(baseVfs, "AAAAAAAA", "GroupA", codeVersion: 5, catalogVersion: 200,
            chunks: new[] { (aBaseMd5, aBaseData, new[] { new SyntheticEntry("Data/A/item.ab", 0, aBaseData.Length, false, 0) }) },
            writeChunks: true);
        WriteGroup(patchVfs, "AAAAAAAA", "GroupA", codeVersion: 5, catalogVersion: 150,
            chunks: new[] { (aPatchMd5, aPatchData, new[] { new SyntheticEntry("Data/A/item.ab", 0, aPatchData.Length, false, 0) }) },
            writeChunks: true);

        // Group B (BBBBBBBB): Patch has newer version (300) than Base (100).
        // Patch catalog references BOTH a shared chunk stored ONLY in BaseLayer AND a new chunk stored in PatchLayer!
        byte[] bBaseSharedData = Encoding.UTF8.GetBytes("groupB-shared-base-chunk-bytes");
        byte[] bBaseSharedMd5 = MD5.HashData(bBaseSharedData);
        byte[] bPatchNewData = Encoding.UTF8.GetBytes("groupB-new-patch-chunk-bytes");
        byte[] bPatchNewMd5 = MD5.HashData(bPatchNewData);

        WriteGroup(baseVfs, "BBBBBBBB", "GroupB", codeVersion: 5, catalogVersion: 100,
            chunks: new[] { (bBaseSharedMd5, bBaseSharedData, new[] { new SyntheticEntry("Data/B/old_only.ab", 0, bBaseSharedData.Length, false, 0) }) },
            writeChunks: true);

        // Write PatchLayer's BBBBBBBB.blc referencing bBaseSharedMd5 (NOT on disk in PatchLayer!) + bPatchNewMd5 (on disk in PatchLayer).
        string bPatchDir = Path.Combine(patchVfs, "BBBBBBBB");
        Directory.CreateDirectory(bPatchDir);
        File.WriteAllBytes(Path.Combine(bPatchDir, Convert.ToHexString(bPatchNewMd5) + ".chk"), bPatchNewData);
        byte[] bPatchBlc = BuildCatalogBytes(
            codeVersion: 5,
            catalogVersion: 300,
            useLegacyRawVersionShorthand: false,
            groupName: "GroupB",
            dirHash: 0x11223344L,
            blockType: 11,
            chunks: new[]
            {
                new SyntheticChunk(bBaseSharedMd5, bBaseSharedData.Length, 11, new[]
                {
                    new SyntheticEntry("Data/B/fallback_from_base.ab", 0, bBaseSharedData.Length, false, 0)
                }),
                new SyntheticChunk(bPatchNewMd5, bPatchNewData.Length, 11, new[]
                {
                    new SyntheticEntry("Data/B/new_in_patch.ab", 0, bPatchNewData.Length, false, 0)
                })
            },
            cipherKind: ChunkedVfsCipherKind.None,
            key32: null,
            verifyCrc32: true);
        File.WriteAllBytes(Path.Combine(bPatchDir, "BBBBBBBB.blc"), bPatchBlc);

        // Group C (CCCCCCCC): Exists ONLY in PatchLayer -> must merge in.
        byte[] cPatchData = Encoding.UTF8.GetBytes("groupC-unique-patch-pack");
        byte[] cPatchMd5 = MD5.HashData(cPatchData);
        WriteGroup(patchVfs, "CCCCCCCC", "GroupC", codeVersion: 5, catalogVersion: 250,
            chunks: new[] { (cPatchMd5, cPatchData, new[] { new SyntheticEntry("Data/C/extra.ab", 0, cPatchData.Length, false, 0) }) },
            writeChunks: true);

        Assert.True(ChunkedCatalogVfsRegistry.TryOpenRoot(root, out var reader));
        Assert.NotNull(reader);

        using (reader!)
        {
            Assert.Equal(3, reader.Catalogs.Count);
            Assert.Equal(0, reader.MissingChunkCount);
            Assert.Equal(4, reader.EntryCount);

            // Group A: Base v200 won over Patch v150.
            Assert.True(reader.TryFindEntry("Data/A/item.ab", out int idxA));
            using (var s = reader.OpenEntryStream(idxA))
            {
                Assert.Equal(aBaseData, ReadAllBytes(s));
            }

            // Group B: Patch v300 won; old_only.ab from v100 is gone; fallback_from_base.ab resolves chunk from BaseLayer!
            Assert.False(reader.TryFindEntry("Data/B/old_only.ab", out _));
            Assert.True(reader.TryFindEntry("Data/B/fallback_from_base.ab", out int idxBFallback));
            Assert.Contains("BaseLayer", reader.GetChunkPhysicalPath(idxBFallback), StringComparison.OrdinalIgnoreCase);
            using (var s = reader.OpenEntryStream(idxBFallback))
            {
                Assert.Equal(bBaseSharedData, ReadAllBytes(s));
            }

            Assert.True(reader.TryFindEntry("Data/B/new_in_patch.ab", out int idxBNew));
            Assert.Contains("PatchLayer", reader.GetChunkPhysicalPath(idxBNew), StringComparison.OrdinalIgnoreCase);
            using (var s = reader.OpenEntryStream(idxBNew))
            {
                Assert.Equal(bPatchNewData, ReadAllBytes(s));
            }

            // Group C: Unique group from PatchLayer merged cleanly.
            Assert.True(reader.TryFindEntry("Data/C/extra.ab", out int idxC));
            using (var s = reader.OpenEntryStream(idxC))
            {
                Assert.Equal(cPatchData, ReadAllBytes(s));
            }
        }
    }

    [Fact]
    public void PathTraversalAndUnsafePaths_RejectedDuringCatalogParse()
    {
        string root = CreateSubDir("path_traversal");
        string groupDir = Path.Combine(root, "VFS", "CAFEBABE");
        Directory.CreateDirectory(groupDir);

        byte[] chunkData = Encoding.UTF8.GetBytes("0123456789ABCDEF");
        byte[] chunkMd5 = MD5.HashData(chunkData);
        File.WriteAllBytes(Path.Combine(groupDir, Convert.ToHexString(chunkMd5) + ".chk"), chunkData);

        var entries = new[]
        {
            new SyntheticEntry("../escape.ab", 0, 4, false, 0),
            new SyntheticEntry("Data/../../evil.ab", 0, 4, false, 0),
            new SyntheticEntry("/rooted/path.ab", 0, 4, false, 0),
            new SyntheticEntry("C:\\drive\\file.ab", 0, 4, false, 0),
            new SyntheticEntry("Data/bad\0null.ab", 0, 4, false, 0),
            new SyntheticEntry("Data/CON.ab", 0, 4, false, 0),
            new SyntheticEntry("Data/Bundles/safe.ab", 4, 8, false, 0)
        };

        byte[] blc = BuildCatalogBytes(
            codeVersion: 5,
            catalogVersion: 1,
            useLegacyRawVersionShorthand: false,
            groupName: "SafetyTest",
            dirHash: 0xCAFEBABEL,
            blockType: 11,
            chunks: new[] { new SyntheticChunk(chunkMd5, chunkData.Length, 11, entries) },
            cipherKind: ChunkedVfsCipherKind.None,
            key32: null,
            verifyCrc32: true);
        File.WriteAllBytes(Path.Combine(groupDir, "CAFEBABE.blc"), blc);

        Assert.True(ChunkedCatalogVfsRegistry.TryOpenRoot(root, out var reader));
        Assert.NotNull(reader);

        using (reader!)
        {
            Assert.Equal(1, reader.EntryCount);
            Assert.Equal(6, reader.RejectedUnsafeEntries.Count);
            Assert.True(reader.TryFindEntry("Data/Bundles/safe.ab", out int safeIdx));
            using var s = reader.OpenEntryStream(safeIdx);
            Assert.Equal(Encoding.UTF8.GetBytes("456789AB"), ReadAllBytes(s));
        }
    }

    [Fact]
    public void SharedFileHandleSharing_100EntriesShareOneHandle_AndDisposeLeaksZeroHandles()
    {
        string root = CreateSubDir("shared_handles");
        string groupDir = Path.Combine(root, "VFS", "FEEDFACE");
        Directory.CreateDirectory(groupDir);

        const int entryCount = 100;
        const int entrySize = 64;
        byte[] chunkData = new byte[entryCount * entrySize];
        var entries = new SyntheticEntry[entryCount];
        for (int i = 0; i < entryCount; i++)
        {
            int off = i * entrySize;
            for (int j = 0; j < entrySize; j++)
            {
                chunkData[off + j] = (byte)((i + j * 3) & 0xFF);
            }
            entries[i] = new SyntheticEntry($"Data/Bundles/item_{i:D3}.ab", off, entrySize, false, 0);
        }

        byte[] chunkMd5 = MD5.HashData(chunkData);
        string chunkPath = Path.Combine(groupDir, Convert.ToHexString(chunkMd5) + ".chk");
        File.WriteAllBytes(chunkPath, chunkData);

        byte[] blc = BuildCatalogBytes(
            codeVersion: 5,
            catalogVersion: 10,
            useLegacyRawVersionShorthand: false,
            groupName: "HandleTest",
            dirHash: 0xFEEDFACEL,
            blockType: 11,
            chunks: new[] { new SyntheticChunk(chunkMd5, chunkData.Length, 11, entries) },
            cipherKind: ChunkedVfsCipherKind.None,
            key32: null,
            verifyCrc32: true);
        File.WriteAllBytes(Path.Combine(groupDir, "FEEDFACE.blc"), blc);

        SharedFileHandle? observedHandle = null;
        var openStreams = new SubStream[entryCount];

        Assert.True(ChunkedCatalogVfsRegistry.TryOpenRoot(root, out var reader));
        Assert.NotNull(reader);

        using (reader!)
        {
            Assert.Equal(0, reader.ActiveSharedHandleCount);

            for (int i = 0; i < entryCount; i++)
            {
                openStreams[i] = Assert.IsType<SubStream>(reader.OpenEntryStream(i));
            }

            Assert.Equal(1, reader.ActiveSharedHandleCount);
            observedHandle = openStreams[0].SharedHandle;
            Assert.NotNull(observedHandle);
            Assert.Equal(entryCount + 1, observedHandle!.ReferenceCount);

            for (int i = 1; i < entryCount; i++)
            {
                Assert.Same(observedHandle, openStreams[i].SharedHandle);
            }

            // Concurrent random-access reads across all 100 streams sharing the single handle.
            Parallel.For(0, entryCount, i =>
            {
                byte[] actual = ReadAllBytes(openStreams[i]);
                byte[] expected = chunkData.AsSpan(i * entrySize, entrySize).ToArray();
                Assert.Equal(expected, actual);
            });

            for (int i = 0; i < entryCount; i++)
            {
                openStreams[i].Dispose();
            }

            Assert.Equal(1, observedHandle.ReferenceCount);
        }

        // After reader dispose, refCount must reach 0 and OS handle must be closed so delete succeeds cleanly.
        Assert.True(observedHandle!.IsDisposed);
        Assert.Equal(0, observedHandle.ReferenceCount);
        File.Delete(chunkPath);
        Assert.False(File.Exists(chunkPath));
    }

    [Fact]
    public void Registry_TryOpenVirtualEntry_ResolvesAndStreamsOnDemand()
    {
        string root = CreateSubDir("registry_virtual_open");
        string groupDir = Path.Combine(root, "VFS", "55667788");
        Directory.CreateDirectory(groupDir);

        byte[] plain = Encoding.UTF8.GetBytes("virtual-entry-decrypted-content-payload-999");
        long ivSeed = 987654321L;
        byte[] cipher = EncryptEntryChaCha20(plain, TestKeyA, 3, ivSeed, 1u);
        byte[] chunkMd5 = MD5.HashData(cipher);
        string chunkPath = Path.Combine(groupDir, Convert.ToHexString(chunkMd5) + ".chk");
        File.WriteAllBytes(chunkPath, cipher);

        byte[] blc = BuildCatalogBytes(
            codeVersion: 5,
            catalogVersion: 77,
            useLegacyRawVersionShorthand: false,
            groupName: "VirtualOpen",
            dirHash: 0x55667788L,
            blockType: 19,
            chunks: new[]
            {
                new SyntheticChunk(chunkMd5, cipher.Length, 19, new[]
                {
                    new SyntheticEntry("Data/Config/table.bytes", 0, cipher.Length, UseEncrypt: true, IvSeed: ivSeed)
                })
            },
            cipherKind: ChunkedVfsCipherKind.ChaCha20,
            key32: TestKeyA,
            verifyCrc32: true);
        File.WriteAllBytes(Path.Combine(groupDir, "55667788.blc"), blc);

        ChunkedCatalogVfsRegistry.RegisterProfile(new ChunkedCatalogVfsProfile
        {
            ProfileId = "registry-open-test",
            CipherKind = ChunkedVfsCipherKind.ChaCha20,
            KeyHex = Convert.ToHexString(TestKeyA)
        });

        string virtualPath = ArchiveContainerReader.FormatVirtualPath(chunkPath, "Data/Config/table.bytes");

        // Cold open + warm cache open.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Assert.True(ChunkedCatalogVfsRegistry.TryOpenVirtualEntry(virtualPath, out var stream, out string? entryName));
            Assert.Equal("table.bytes", entryName);
            using (stream!)
            {
                Assert.Equal(plain, ReadAllBytes(stream));
            }
        }

        ChunkedCatalogVfsRegistry.ClearCachedReaders();
    }

    [Fact]
    public void ProjectScanner_WithConfiguredProfile_EmitsVirtualPathsWithoutReadingChunkPayloads()
    {
        string root = CreateSubDir("scanner_with_profile");
        string groupDir = Path.Combine(root, "StreamingAssets", "VFS", "7064D8E2");
        Directory.CreateDirectory(groupDir);

        byte[] chunkData = new byte[1024];
        RandomNumberGenerator.Fill(chunkData);
        byte[] chunkMd5 = MD5.HashData(chunkData);
        string chunkPath = Path.Combine(groupDir, Convert.ToHexString(chunkMd5) + ".chk");
        File.WriteAllBytes(chunkPath, chunkData);

        var entries = new[]
        {
            new SyntheticEntry("Data/Bundles/char_01.ab", 0, 512, false, 0),
            new SyntheticEntry("Data/Bundles/char_01.resS", 512, 256, false, 0),
            new SyntheticEntry("Data/Json/meta.json", 768, 256, true, 42L)
        };

        byte[] blc = BuildCatalogBytes(
            codeVersion: 5,
            catalogVersion: 9001,
            useLegacyRawVersionShorthand: false,
            groupName: "Bundles",
            dirHash: 0x7064D8E2L,
            blockType: 11,
            chunks: new[] { new SyntheticChunk(chunkMd5, chunkData.Length, 11, entries) },
            cipherKind: ChunkedVfsCipherKind.ChaCha20,
            key32: TestKeyA,
            verifyCrc32: true);
        File.WriteAllBytes(Path.Combine(groupDir, "7064D8E2.blc"), blc);

        // Also include a regular loose non-VFS file alongside the VFS tree.
        File.WriteAllText(Path.Combine(root, "readme.txt"), "hello");

        ChunkedCatalogVfsRegistry.RegisterProfile(new ChunkedCatalogVfsProfile
        {
            ProfileId = "scanner-chacha-profile",
            CipherKind = ChunkedVfsCipherKind.ChaCha20,
            KeyHex = Convert.ToHexString(TestKeyA)
        });

        ProjectScanResult scan;
        // Hold an exclusive lock on the .chk file while scanning to prove ProjectScanner NEVER opens/reads .chk payloads.
        using (var exclusiveLock = new FileStream(chunkPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            scan = ProjectScanner.ScanFolder(root);
        }

        Assert.Equal(0, scan.ErrorCount);
        Assert.Equal(0, scan.EncryptedFileCount);
        Assert.Equal(1, scan.UnityBundleCount);
        Assert.Equal(1, scan.ResourceFileCount);
        Assert.Equal(4, scan.TotalFiles); // 3 virtual entries + 1 loose readme.txt (raw .blc/.chk not double-counted)

        var virtualBundle = Assert.Single(scan.Files, f => f.Kind == ProjectFileKind.UnityBundle);
        Assert.Contains("!", virtualBundle.Path, StringComparison.Ordinal);
        Assert.EndsWith("!Data/Bundles/char_01.ab", virtualBundle.Path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(512, virtualBundle.Size);
        Assert.Equal("ChunkedCatalogVfs:scanner-chacha-profile", virtualBundle.AppliedDecryptionProvider);
        Assert.DoesNotContain(scan.Files, f => f.Path.EndsWith(".blc", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(scan.Files, f => f.Path.EndsWith(".chk", StringComparison.OrdinalIgnoreCase));
        Assert.False(string.IsNullOrEmpty(scan.DecryptionContextDigest));

        // Revalidation with unchanged files and same profile must report IsUnchanged == true.
        var revalSame = ProjectScanner.RevalidateFolder(root, scan);
        Assert.True(revalSame.IsUnchanged);
        Assert.False(revalSame.DecryptionContextChanged);

        // Changing/removing the VFS profile must invalidate DecryptionContextDigest.
        ChunkedCatalogVfsRegistry.ClearProfiles();
        var revalChanged = ProjectScanner.RevalidateFolder(root, scan);
        Assert.True(revalChanged.DecryptionContextChanged);
        Assert.False(revalChanged.IsUnchanged);
    }

    [Fact]
    public void ProjectScanner_WithoutProfile_EmitsGenericEncryptionBarrierForEncryptedVfs()
    {
        string root = CreateSubDir("scanner_missing_profile");
        string groupDir = Path.Combine(root, "StreamingAssets", "VFS", "0CE8FA57");
        Directory.CreateDirectory(groupDir);

        byte[] chunkData = new byte[512];
        RandomNumberGenerator.Fill(chunkData);
        byte[] chunkMd5 = MD5.HashData(chunkData);
        string chunkPath = Path.Combine(groupDir, Convert.ToHexString(chunkMd5) + ".chk");
        File.WriteAllBytes(chunkPath, chunkData);

        byte[] blc = BuildCatalogBytes(
            codeVersion: 5,
            catalogVersion: 100,
            useLegacyRawVersionShorthand: false,
            groupName: "InitBundle",
            dirHash: 0x0CE8FA57L,
            blockType: 2,
            chunks: new[]
            {
                new SyntheticChunk(chunkMd5, chunkData.Length, 2, new[]
                {
                    new SyntheticEntry("Data/Bundles/init.ab", 0, 256, false, 0)
                })
            },
            cipherKind: ChunkedVfsCipherKind.ChaCha20,
            key32: TestKeyA,
            verifyCrc32: true);
        File.WriteAllBytes(Path.Combine(groupDir, "0CE8FA57.blc"), blc);

        // No profile registered: encrypted .blc cannot be decrypted, and .chk payloads must not be opened.
        ProjectScanResult scan;
        using (new FileStream(chunkPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            scan = ProjectScanner.ScanFolder(root);
        }

        Assert.True(scan.HasEncryptedFiles);
        Assert.Equal(1, scan.EncryptedFileCount);
        Assert.True(scan.CoveragePercent < 100.0);
        var barrier = Assert.Single(scan.EncryptionBarriers);
        Assert.Equal(ChunkedCatalogVfsRegistry.MissingProfileBarrierProviderId, barrier.ProviderId);
        Assert.Contains("chunked catalog VFS", barrier.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(barrier.CandidateAlgorithms);
        Assert.Contains(barrier.CandidateAlgorithms!, c => c.CipherAlgorithm == StreamCipherAlgorithm.ChaCha20);
    }

    [Fact]
    public void EmptyCatalogGroup_V5_ParsesCleanlyWithZeroEntries()
    {
        string root = CreateSubDir("empty_group");
        string groupDir = Path.Combine(root, "VFS", "11A48078");
        Directory.CreateDirectory(groupDir);

        byte[] blc = BuildCatalogBytes(
            codeVersion: 5,
            catalogVersion: 28793826,
            useLegacyRawVersionShorthand: false,
            groupName: "EmptyPatchGroup",
            dirHash: 0x11A48078L,
            blockType: 23,
            chunks: Array.Empty<SyntheticChunk>(),
            cipherKind: ChunkedVfsCipherKind.None,
            key32: null,
            verifyCrc32: true);
        File.WriteAllBytes(Path.Combine(groupDir, "11A48078.blc"), blc);

        Assert.True(ChunkedCatalogVfsRegistry.TryOpenRoot(root, out var reader));
        Assert.NotNull(reader);

        using (reader!)
        {
            Assert.Equal(0, reader.EntryCount);
            Assert.Equal(0, reader.ChunkCount);
            var summary = Assert.Single(reader.Catalogs);
            Assert.Equal("EmptyPatchGroup", summary.GroupName);
            Assert.Equal(5, summary.CodeVersion);
        }
    }

    #region Synthetic Test Fixture Helpers

    private sealed record SyntheticEntry(string Path, long Offset, long Length, bool UseEncrypt, long IvSeed);
    private sealed record SyntheticChunk(byte[] ChunkMd5, long Length, byte BlockType, IReadOnlyList<SyntheticEntry> Entries);

    private string CreateSubDir(string name)
    {
        string dir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteGroup(
        string vfsRoot,
        string groupDirName,
        string groupName,
        int codeVersion,
        int catalogVersion,
        IReadOnlyList<(byte[] Md5, byte[] Data, SyntheticEntry[] Entries)> chunks,
        bool writeChunks)
    {
        string groupDir = Path.Combine(vfsRoot, groupDirName);
        Directory.CreateDirectory(groupDir);

        var synthChunks = new SyntheticChunk[chunks.Count];
        for (int i = 0; i < chunks.Count; i++)
        {
            if (writeChunks)
            {
                File.WriteAllBytes(Path.Combine(groupDir, Convert.ToHexString(chunks[i].Md5) + ".chk"), chunks[i].Data);
            }
            synthChunks[i] = new SyntheticChunk(chunks[i].Md5, chunks[i].Data.Length, 11, chunks[i].Entries);
        }

        byte[] blc = BuildCatalogBytes(
            codeVersion: codeVersion,
            catalogVersion: catalogVersion,
            useLegacyRawVersionShorthand: false,
            groupName: groupName,
            dirHash: 0x01020304L,
            blockType: 11,
            chunks: synthChunks,
            cipherKind: ChunkedVfsCipherKind.None,
            key32: null,
            verifyCrc32: true);

        File.WriteAllBytes(Path.Combine(groupDir, groupDirName + ".blc"), blc);
    }

    private static byte[] BuildCatalogBytes(
        int codeVersion,
        int catalogVersion,
        bool useLegacyRawVersionShorthand,
        string groupName,
        long dirHash,
        byte blockType,
        IReadOnlyList<SyntheticChunk> chunks,
        ChunkedVfsCipherKind cipherKind,
        byte[]? key32,
        bool verifyCrc32)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            if (useLegacyRawVersionShorthand)
            {
                bw.Write(catalogVersion); // >= 11 implies codeVersion == 3
            }
            else
            {
                bw.Write(codeVersion);
                bw.Write(catalogVersion);
            }

            byte[] nameBytes = Encoding.UTF8.GetBytes(groupName);
            bw.Write((ushort)nameBytes.Length);
            bw.Write(nameBytes);
            bw.Write(dirHash);

            int totalFiles = chunks.Sum(static c => c.Entries.Count);
            long totalLen = chunks.Sum(static c => c.Length);
            bw.Write(totalFiles);
            bw.Write(totalLen);
            bw.Write(blockType);
            bw.Write(chunks.Count);

            int tagSize = codeVersion <= 3 ? 0 : (codeVersion == 4 ? 4 : 8);
            for (int ci = 0; ci < chunks.Count; ci++)
            {
                var chunk = chunks[ci];
                bw.Write(chunk.ChunkMd5); // 16B chunkMd5
                bw.Write(chunk.ChunkMd5); // 16B contentMd5
                bw.Write(chunk.Length);
                bw.Write(chunk.BlockType);
                if (tagSize == 4) bw.Write(0x11223344u);
                else if (tagSize == 8) bw.Write(0x1122334455667788UL);

                bw.Write(chunk.Entries.Count);
                for (int fi = 0; fi < chunk.Entries.Count; fi++)
                {
                    var entry = chunk.Entries[fi];
                    byte[] pathBytes = Encoding.UTF8.GetBytes(entry.Path);
                    bw.Write((ushort)pathBytes.Length);
                    bw.Write(pathBytes);
                    bw.Write((long)(fi + 1)); // fnHash
                    bw.Write(chunk.ChunkMd5); // fileChunkMd5
                    bw.Write(new byte[16]); // fileDataMd5
                    bw.Write(entry.Offset);
                    bw.Write(entry.Length);
                    bw.Write(chunk.BlockType);
                    bw.Write((byte)(entry.UseEncrypt ? 1 : 0));
                    if (entry.UseEncrypt)
                    {
                        bw.Write(entry.IvSeed);
                    }
                    if (tagSize == 4) bw.Write(0xAABBCCDDu);
                    else if (tagSize == 8) bw.Write(0x1122334455667788UL);
                }
            }

            if (codeVersion >= 5)
            {
                // v5 10-byte footer (i64 timestamp + u16 reserved) before trailing CRC32.
                bw.Write(1700000000L);
                bw.Write((ushort)0);
            }
        }

        byte[] body = ms.ToArray();
        byte[] payloadWithOptionalCrc;
        if (verifyCrc32)
        {
            uint crc = ChunkedCatalogVfsReader.IeeeCrc32.Compute(body);
            payloadWithOptionalCrc = new byte[body.Length + 4];
            Buffer.BlockCopy(body, 0, payloadWithOptionalCrc, 0, body.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(payloadWithOptionalCrc.AsSpan(body.Length, 4), crc);
        }
        else
        {
            payloadWithOptionalCrc = body;
        }

        if (cipherKind == ChunkedVfsCipherKind.None)
        {
            return payloadWithOptionalCrc;
        }

        byte[] nonce = { 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90, 0xA0, 0xB0, 0xC0 };
        byte[] encrypted = TransformChaCha20(payloadWithOptionalCrc, key32!, nonce, initialCounter: 1u);
        byte[] result = new byte[nonce.Length + encrypted.Length];
        Buffer.BlockCopy(nonce, 0, result, 0, nonce.Length);
        Buffer.BlockCopy(encrypted, 0, result, nonce.Length, encrypted.Length);
        return result;
    }

    private static byte[] EncryptEntryChaCha20(byte[] data, byte[] key32, int entryNoncePrefix, long ivSeed, uint initialCounter)
    {
        byte[] nonce = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(nonce.AsSpan(0, 4), entryNoncePrefix);
        BinaryPrimitives.WriteInt64LittleEndian(nonce.AsSpan(4, 8), ivSeed);
        return TransformChaCha20(data, key32, nonce, initialCounter);
    }

    private static byte[] TransformChaCha20(byte[] input, byte[] key32, byte[] nonce12, uint initialCounter)
    {
        using var ms = new MemoryStream(input, writable: false);
        using var cipher = new CipherTransformStream(
            ms,
            StreamCipherAlgorithm.ChaCha20,
            key32,
            nonce12,
            headerSkipBytes: 0,
            rangeStart: 0,
            rangeLength: -1,
            pkcs7Padding: false,
            counterStart: initialCounter);
        return ReadAllBytes(cipher);
    }

    private static byte[] ConcatBytes(byte[] a, byte[] b)
    {
        byte[] res = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, res, 0, a.Length);
        Buffer.BlockCopy(b, 0, res, a.Length, b.Length);
        return res;
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    #endregion
}
