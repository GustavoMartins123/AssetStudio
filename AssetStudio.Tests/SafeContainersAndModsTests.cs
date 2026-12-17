#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Editing;
using AssetStudio.UseCases;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SafeContainersAndModsTests
{
    private const string Fixture60003Entry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const long Fixture60003TextPathId = 2639920777864570373L;
    private const string Fixture60005Entry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const long Fixture60005TextPathId = 6536223139857824099L;

    private static string Fixture60003Bundle => UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture");
    private static string Fixture60005Bundle => UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
    private static string Fixture20223PlayerAssets => UnityFixtureCorpus.File("2022.3/player-mono/sharedassets0.assets");
    private static string Fixture20223PlayerResS => UnityFixtureCorpus.File("2022.3/player-mono/sharedassets0.assets.resS");
    private static string Fixture60005PlayerAssets => UnityFixtureCorpus.File("6000.5/player-mono/sharedassets0.assets");

    [Theory]
    [InlineData(UnityFsCompressionMode.None)]
    [InlineData(UnityFsCompressionMode.Lz4)]
    [InlineData(UnityFsCompressionMode.Lz4HC)]
    public void UnityFsBundleRepacker_StreamingRepack_PreservesUntouchedEntriesAndSupportsInPlaceOverwrite(UnityFsCompressionMode compression)
    {
        var temp = Directory.CreateTempSubdirectory("as-mod-ufs-stream-");
        try
        {
            string srcCopy = Path.Combine(temp.FullName, "fixture_src.bundle");
            File.Copy(Fixture60005Bundle, srcCopy);

            string stagedCabFile = Path.Combine(temp.FullName, "patched_cab.bin");
            string stagedResFile = Path.Combine(temp.FullName, "added_sidecar.resS");
            byte[] newTextPayload = Encoding.UTF8.GetBytes($"Streaming UnityFS repack payload ({compression}) " + new string('Z', 4096));

            // Patch CAB serialized entry from source bundle onto disk.
            using (var fs = File.OpenRead(srcCopy))
            using (var fr = FileReader.OpenPlain(srcCopy, fs))
            using (var bf = new BundleFile(fr))
            {
                var cabStreamFile = bf.fileList.Single(f => f.path == Fixture60005Entry);
                byte[] origCab = new byte[cabStreamFile.stream.Length];
                cabStreamFile.stream.Position = 0;
                cabStreamFile.stream.ReadExactly(origCab);
                byte[] patchedCab = TextAssetEditor.ReplacePayload(origCab, Fixture60005TextPathId, newTextPayload);
                File.WriteAllBytes(stagedCabFile, patchedCab);
            }

            byte[] addedResBytes = CreateDeterministicPayload(256 * 1024 + 13, seed: 41);
            File.WriteAllBytes(stagedResFile, addedResBytes);

            string outputPath = Path.Combine(temp.FullName, $"repacked_{compression}.bundle");
            var result = UnityFsBundleRepacker.RepackBundleStreaming(
                srcCopy,
                outputPath,
                new[]
                {
                    UnityFsStreamEntryMutation.FromFile(Fixture60005Entry, stagedCabFile),
                    UnityFsStreamEntryMutation.FromFile(Fixture60005Entry + ".extra.resS", stagedResFile, flagsIfAdded: 0u)
                },
                compression);

            Assert.True(result.UsedStreamingPipeline);
            Assert.Equal(compression, result.CompressionMode);
            Assert.NotNull(result.UncompressedPayloadMd5Hex);
            Assert.Equal(32, result.UncompressedPayloadMd5Hex!.Length);
            Assert.Equal(result.UncompressedPayloadCrc32, UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(outputPath));
            Assert.Equal(result.CompressedFileSize, new FileInfo(outputPath).Length);

            using (var am = new AssetsManager { AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false })
            {
                am.LoadFiles(outputPath);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal(43, sf.Objects.Count);
                var textAsset = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == Fixture60005TextPathId);
                Assert.Equal(newTextPayload, textAsset.m_Script);
            }

            // In-place atomic overwrite (sourcePath == outputPath, overwriteOutput: true)
            byte[] secondPayload = Encoding.UTF8.GetBytes($"In-place atomic repack ({compression}) " + new string('Q', 1024));
            using (var fs = File.OpenRead(outputPath))
            using (var fr = FileReader.OpenPlain(outputPath, fs))
            using (var bf = new BundleFile(fr))
            {
                var cabStreamFile = bf.fileList.Single(f => f.path == Fixture60005Entry);
                byte[] origCab = new byte[cabStreamFile.stream.Length];
                cabStreamFile.stream.Position = 0;
                cabStreamFile.stream.ReadExactly(origCab);
                File.WriteAllBytes(stagedCabFile, TextAssetEditor.ReplacePayload(origCab, Fixture60005TextPathId, secondPayload));
            }

            var inPlaceRes = UnityFsBundleRepacker.RepackBundleStreaming(
                outputPath,
                outputPath,
                new[] { UnityFsStreamEntryMutation.FromFile(Fixture60005Entry, stagedCabFile) },
                compression,
                overwriteOutput: true);

            Assert.True(inPlaceRes.UsedStreamingPipeline);
            Assert.Equal(inPlaceRes.UncompressedPayloadCrc32, UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(outputPath));

            using (var am2 = new AssetsManager { AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false })
            {
                am2.LoadFiles(outputPath);
                var sf = Assert.Single(am2.assetsFileList);
                Assert.Equal(secondPayload, sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == Fixture60005TextPathId).m_Script);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ExternalResourceStreamPatcher_SupportsAppendInPlaceShiftBatchAndUntouchedSha256Verification()
    {
        var temp = Directory.CreateTempSubdirectory("as-mod-ress-patcher-");
        try
        {
            // 1. Create a brand-new .resS from scratch (SourceResourcePath = null) for Texture2D
            string baseResS = Path.Combine(temp.FullName, "level0.assets.resS");
            byte[] texPayload = CreateDeterministicPayload(4096 + 7, seed: 11);
            var createResult = ExternalResourceStreamPatcher.PatchResource(
                ExternalResourceStreamPatcher.DefaultAlignment > 0
                    ? ExternalResourcePatchRequest.FromBytes(
                        sourceResourcePath: null,
                        outputResourcePath: baseResS,
                        payloadBytes: texPayload,
                        assetKind: ExternalResourceAssetKind.Texture2D,
                        alignment: 16,
                        bundleEntryName: "CAB-1234")
                    : throw new InvalidOperationException());

            Assert.Equal(0, createResult.SourceLength);
            Assert.Equal(texPayload.Length, createResult.OutputLength);
            Assert.Equal(0, createResult.Descriptor.Offset);
            Assert.Equal(texPayload.Length, createResult.Descriptor.Size);
            Assert.Equal("archive:/CAB-1234/level0.assets.resS", createResult.Descriptor.Path);
            Assert.NotNull(createResult.StreamingInfo);
            Assert.Equal(0L, createResult.StreamingInfo!.offset);
            Assert.Equal((uint)texPayload.Length, createResult.StreamingInfo.size);
            Assert.Equal("archive:/CAB-1234/level0.assets.resS", createResult.StreamingInfo.path);
            Assert.True(createResult.AllUntouchedRangesVerified);

            // 2. AppendAligned for Mesh (verifies 16-byte alignment padding + untouched prefix SHA-256)
            string appendedMeshResS = Path.Combine(temp.FullName, "level0_mesh.assets.resS");
            byte[] meshPayload = CreateDeterministicPayload(8192, seed: 22);
            var appendResult = ExternalResourceStreamPatcher.PatchResource(
                ExternalResourcePatchRequest.FromBytes(
                    sourceResourcePath: baseResS,
                    outputResourcePath: appendedMeshResS,
                    payloadBytes: meshPayload,
                    assetKind: ExternalResourceAssetKind.Mesh,
                    writeMode: ExternalResourceWriteMode.AppendAligned,
                    alignment: 16));

            long expectedMeshOffset = ExternalResourceStreamPatcher.AlignUp(texPayload.Length, 16);
            Assert.Equal(expectedMeshOffset, appendResult.Descriptor.Offset);
            Assert.Equal(0, appendResult.Descriptor.Offset % 16);
            Assert.Equal(meshPayload.Length, appendResult.Descriptor.Size);
            Assert.NotNull(appendResult.StreamingInfo);
            Assert.True(appendResult.AllUntouchedRangesVerified);
            Assert.Single(appendResult.UntouchedRangeVerifications);
            Assert.Equal(0, appendResult.UntouchedRangeVerifications[0].SourceOffset);
            Assert.Equal(texPayload.Length, appendResult.UntouchedRangeVerifications[0].Length);

            // 3. ReplaceInPlaceOrAppend: smaller AudioClip payload fits inside slot with zero-padded slack
            string inPlaceResS = Path.Combine(temp.FullName, "level0_inplace.assets.resS");
            byte[] smallerAudio = CreateDeterministicPayload(2048, seed: 33);
            var inPlaceResult = ExternalResourceStreamPatcher.PatchResource(
                ExternalResourcePatchRequest.FromBytes(
                    sourceResourcePath: appendedMeshResS,
                    outputResourcePath: inPlaceResS,
                    payloadBytes: smallerAudio,
                    assetKind: ExternalResourceAssetKind.AudioClip,
                    writeMode: ExternalResourceWriteMode.ReplaceInPlaceOrAppend,
                    alignment: 16,
                    existingOffset: expectedMeshOffset,
                    existingSize: meshPayload.Length));

            Assert.Equal(ExternalResourceWriteMode.ReplaceInPlaceOrAppend, inPlaceResult.EffectiveWriteMode);
            Assert.Equal(expectedMeshOffset, inPlaceResult.Descriptor.Offset);
            Assert.Equal(smallerAudio.Length, inPlaceResult.Descriptor.Size);
            Assert.Equal(0, inPlaceResult.ByteDelta);
            Assert.True(inPlaceResult.AllUntouchedRangesVerified);

            // 4. ReplaceInPlaceOrAppend: larger payload falls back cleanly to AppendAligned leaving all prior bytes identical
            string fallbackResS = Path.Combine(temp.FullName, "level0_fallback.assets.resS");
            byte[] largerPayload = CreateDeterministicPayload(16384, seed: 44);
            var fallbackResult = ExternalResourceStreamPatcher.PatchResource(
                ExternalResourcePatchRequest.FromBytes(
                    sourceResourcePath: appendedMeshResS,
                    outputResourcePath: fallbackResS,
                    payloadBytes: largerPayload,
                    assetKind: ExternalResourceAssetKind.Texture2D,
                    writeMode: ExternalResourceWriteMode.ReplaceInPlaceOrAppend,
                    alignment: 64,
                    existingOffset: expectedMeshOffset,
                    existingSize: meshPayload.Length));

            Assert.Equal(ExternalResourceWriteMode.AppendAligned, fallbackResult.EffectiveWriteMode);
            Assert.Equal(0, fallbackResult.Descriptor.Offset % 64);
            Assert.Equal(ExternalResourceStreamPatcher.AlignUp(appendResult.OutputLength, 64), fallbackResult.Descriptor.Offset);
            Assert.True(fallbackResult.AllUntouchedRangesVerified);

            // 5. ReplaceRangeAndShift verifies untouched prefix AND shifted suffix SHA-256
            string shiftedResS = Path.Combine(temp.FullName, "level0_shifted.assets.resS");
            byte[] replacementFirst = CreateDeterministicPayload(1024, seed: 55);
            var shiftedResult = ExternalResourceStreamPatcher.PatchResource(
                ExternalResourcePatchRequest.FromBytes(
                    sourceResourcePath: appendedMeshResS,
                    outputResourcePath: shiftedResS,
                    payloadBytes: replacementFirst,
                    assetKind: ExternalResourceAssetKind.Texture2D,
                    writeMode: ExternalResourceWriteMode.ReplaceRangeAndShift,
                    alignment: 16,
                    existingOffset: 0,
                    existingSize: expectedMeshOffset));

            Assert.Equal(0, shiftedResult.Descriptor.Offset);
            Assert.Equal(replacementFirst.Length, shiftedResult.Descriptor.Size);
            Assert.True(shiftedResult.ByteDelta < 0);
            Assert.True(shiftedResult.AllUntouchedRangesVerified);
            var suffixCheck = Assert.Single(shiftedResult.UntouchedRangeVerifications);
            Assert.Equal(expectedMeshOffset, suffixCheck.SourceOffset);
            Assert.Equal(meshPayload.Length, suffixCheck.Length);
            Assert.True(suffixCheck.Matches);

            // 6. Batch streaming patch combining in-place AudioClip + appended Texture2D + appended Mesh
            string batchOut = Path.Combine(temp.FullName, "level0_batch.assets.resS");
            string payloadFileA = Path.Combine(temp.FullName, "batch_a.bin");
            string payloadFileB = Path.Combine(temp.FullName, "batch_b.bin");
            byte[] batchTex = CreateDeterministicPayload(3000, seed: 61);
            byte[] batchMesh = CreateDeterministicPayload(5000, seed: 62);
            byte[] batchAudio = CreateDeterministicPayload(1024, seed: 63);
            File.WriteAllBytes(payloadFileA, batchTex);
            File.WriteAllBytes(payloadFileB, batchMesh);

            var batchRes = ExternalResourceStreamPatcher.PatchResourceBatch(
                appendedMeshResS,
                batchOut,
                new[]
                {
                    new ExternalResourceBatchOperation
                    {
                        Key = "audio-inplace",
                        PayloadStreamFactory = () => new MemoryStream(batchAudio, writable: false),
                        ExpectedPayloadLength = batchAudio.Length,
                        AssetKind = ExternalResourceAssetKind.AudioClip,
                        WriteMode = ExternalResourceWriteMode.ReplaceInPlaceOrAppend,
                        Alignment = 16,
                        ExistingOffset = expectedMeshOffset,
                        ExistingSize = meshPayload.Length
                    },
                    new ExternalResourceBatchOperation
                    {
                        Key = "tex-append",
                        PayloadFilePath = payloadFileA,
                        AssetKind = ExternalResourceAssetKind.Texture2D,
                        WriteMode = ExternalResourceWriteMode.AppendAligned,
                        Alignment = 32
                    },
                    new ExternalResourceBatchOperation
                    {
                        Key = "mesh-append",
                        PayloadFilePath = payloadFileB,
                        AssetKind = ExternalResourceAssetKind.Mesh,
                        WriteMode = ExternalResourceWriteMode.AppendAligned,
                        Alignment = 64
                    }
                });

            Assert.Equal(3, batchRes.Descriptors.Count);
            Assert.Equal(expectedMeshOffset, batchRes.Descriptors[0].Offset);
            Assert.Equal(0, batchRes.Descriptors[1].Offset % 32);
            Assert.Equal(0, batchRes.Descriptors[2].Offset % 64);
            Assert.All(batchRes.UntouchedRangeVerifications, v => Assert.True(v.Matches));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void SerializedFileObjectPatcher_FileBackedStreamingPatchAndUnaffectedVerification_WorksOnRealFormat22And23()
    {
        var temp = Directory.CreateTempSubdirectory("as-mod-sf-stream-");
        try
        {
            foreach (var (fixturePath, label) in new[]
            {
                (Fixture20223PlayerAssets, "fmt22"),
                (Fixture60005PlayerAssets, "fmt23")
            })
            {
                string srcAssets = Path.Combine(temp.FullName, $"{label}_src.assets");
                string outAssets = Path.Combine(temp.FullName, $"{label}_patched.assets");
                File.Copy(fixturePath, srcAssets);

                long targetPathId;
                ClassIDType targetClass;
                int expectedTotalObjects;
                using (var am = new AssetsManager { AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false })
                {
                    am.LoadFiles(srcAssets);
                    var sf = Assert.Single(am.assetsFileList);
                    expectedTotalObjects = sf.m_Objects.Count;
                    var textObj = sf.Objects.OfType<TextAsset>().FirstOrDefault();
                    if (textObj != null)
                    {
                        targetPathId = textObj.m_PathID;
                        targetClass = ClassIDType.TextAsset;
                    }
                    else
                    {
                        var first = sf.m_Objects.First();
                        targetPathId = first.m_PathID;
                        targetClass = (ClassIDType)first.classID;
                    }
                }

                // Perform file-backed streaming patch modifying the target object while verifying every unaffected object byte-identically.
                SerializedFilePatchResult patchResult = SerializedFileObjectPatcher.PatchSingleObjectFile(
                    srcAssets,
                    outAssets,
                    targetPathId,
                    targetClass,
                    ctx =>
                    {
                        byte[] origBytes = ctx.ReadTargetObjectBytes();
                        byte[] modified = (byte[])origBytes.Clone();
                        if (targetClass == ClassIDType.TextAsset)
                        {
                            // Keep valid TextAsset payload by flipping a character inside m_Script or padding cleanly.
                            modified[^1] ^= 0x01;
                        }
                        else
                        {
                            modified[^1] ^= 0x01;
                        }
                        return new MemoryStream(modified, writable: false);
                    });

                Assert.Equal(expectedTotalObjects, patchResult.VerifiedObjectCount);
                Assert.Equal(expectedTotalObjects - 1, patchResult.VerifiedUnaffectedObjectCount);
                Assert.Equal(ComputeSha256(outAssets), patchResult.OutputFileSha256);

                var verifyOk = SerializedFileObjectPatcher.VerifyUnaffectedObjectsIdentical(
                    srcAssets,
                    outAssets,
                    new HashSet<long> { targetPathId });
                Assert.True(verifyOk.Passed, verifyOk.FailureReason);
                Assert.Equal(expectedTotalObjects - 1, verifyOk.UnaffectedObjectCount);
                Assert.Equal(1, verifyOk.EditedObjectCount);

                // Corrupt 1 byte inside an unaffected object and verify VerifyUnaffectedObjectsIdentical rejects it.
                string tamperedAssets = Path.Combine(temp.FullName, $"{label}_tampered.assets");
                byte[] tamperedBytes = File.ReadAllBytes(outAssets);
                using (var am = new AssetsManager { AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false })
                {
                    am.LoadFiles(outAssets);
                    var sf = Assert.Single(am.assetsFileList);
                    var unaffected = sf.m_Objects.First(o => o.m_PathID != targetPathId);
                    tamperedBytes[unaffected.byteStart] ^= 0xFF;
                }
                File.WriteAllBytes(tamperedAssets, tamperedBytes);

                var verifyTampered = SerializedFileObjectPatcher.VerifyUnaffectedObjectsIdentical(
                    srcAssets,
                    tamperedAssets,
                    new HashSet<long> { targetPathId });
                Assert.False(verifyTampered.Passed);
                Assert.Contains("Unaffected object", verifyTampered.FailureReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void AddressablesCatalogUpdater_UpdatesV1JsonAndV2BinaryWithHashSidecarsAndFailsClosedOnMalformedLayouts()
    {
        var temp = Directory.CreateTempSubdirectory("as-mod-catalog-");
        try
        {
            string bundlePath = Path.Combine(temp.FullName, "fixture");
            BundleTextAssetEditor.WriteRepackedCopy(
                Fixture60003Bundle,
                Fixture60003Entry,
                Fixture60003TextPathId,
                "Addressables v1/v2 catalog hash test payload"u8.ToArray(),
                bundlePath,
                UnityFsCompressionMode.Lz4HC);

            uint expectedCrc = UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(bundlePath);
            long expectedSize = new FileInfo(bundlePath).Length;
            string expectedBundleMd5 = Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(bundlePath)));

            // 1. Addressables v1 catalog.json + sidecar catalog.hash (in-place atomic update)
            string jsonCatalog = Path.Combine(temp.FullName, "catalog.json");
            string jsonHash = Path.Combine(temp.FullName, "catalog.hash");
            string origJsonText = BuildCatalogJson(
                ("fixture", "cab_fixture", 101u, 500L),
                ("other.bundle", "cab_other", 202u, 900L));
            File.WriteAllText(jsonCatalog, origJsonText, new UTF8Encoding(false));
            string origJsonHash = AddressablesCatalogUpdater.ComputeCatalogHash(jsonCatalog);
            File.WriteAllText(jsonHash, origJsonHash, new UTF8Encoding(false));

            var jsonRes = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                jsonCatalog,
                bundlePath,
                jsonCatalog,
                new AddressablesCatalogUpdateOptions
                {
                    UpdateBundleHash = true,
                    UpdateSidecarHash = true,
                    OverwriteOutput = true,
                    CreateBackup = true
                });

            Assert.Equal("json", jsonRes.CatalogFormat);
            Assert.Equal(1, jsonRes.UpdatedEntryCount);
            Assert.Equal(expectedCrc, jsonRes.NewCrc32);
            Assert.Equal(expectedSize, jsonRes.NewBundleSize);
            Assert.Equal(expectedBundleMd5, jsonRes.UpdatedBundleHash);
            Assert.Equal(jsonHash, jsonRes.OutputHashPath);
            Assert.NotNull(jsonRes.BackupHashPath);
            Assert.Equal(origJsonHash, File.ReadAllText(jsonRes.BackupHashPath!).Trim());
            Assert.Equal(jsonRes.CatalogContentHash, File.ReadAllText(jsonHash).Trim());
            Assert.NotEqual(origJsonHash, jsonRes.CatalogContentHash);

            Assert.True(AddressablesCatalogUpdater.TryVerifyCatalogAndHash(
                jsonCatalog,
                out string? jsonVerifyErr,
                expectedBundleMatch: "fixture",
                expectedCrc32: expectedCrc,
                expectedBundleSize: expectedSize,
                expectedBundleHash: expectedBundleMd5), jsonVerifyErr);

            // Corrupt sidecar .hash and verify TryVerifyCatalogAndHash fails closed
            File.WriteAllText(jsonHash, new string('0', 32), new UTF8Encoding(false));
            Assert.False(AddressablesCatalogUpdater.TryVerifyCatalogAndHash(jsonCatalog, out string? badHashErr));
            Assert.Contains("hash mismatch", badHashErr ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // 2. Addressables v2 binary catalog.bin with SHARED hashId offset + sidecar catalog.hash
            string binCatalog = Path.Combine(temp.FullName, "catalog_v2.bin");
            string binHash = Path.Combine(temp.FullName, "catalog_v2.hash");
            byte[] origBin = BuildBinaryCatalogWithSharedHashSlot(
                sharedHashBytes: Enumerable.Repeat((byte)0x5A, 16).ToArray(),
                ("fixture", "cab_fixture", 303u, 1111u),
                ("untouched.bundle", "cab_untouched", 404u, 2222u));
            File.WriteAllBytes(binCatalog, origBin);
            string origBinHash = AddressablesCatalogUpdater.ComputeCatalogHash(binCatalog);
            File.WriteAllText(binHash, origBinHash, new UTF8Encoding(false));

            string outBinCatalog = Path.Combine(temp.FullName, "catalog_v2_out.bin");
            var binRes = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                binCatalog,
                bundlePath,
                outBinCatalog,
                new AddressablesCatalogUpdateOptions
                {
                    UpdateBundleHash = true,
                    UpdateSidecarHash = true,
                    OverwriteOutput = false,
                    CreateBackup = true
                });

            Assert.Equal("bin", binRes.CatalogFormat);
            Assert.Equal(1, binRes.UpdatedEntryCount);
            Assert.Equal(expectedBundleMd5, binRes.UpdatedBundleHash);
            Assert.NotNull(binRes.OutputHashPath);
            Assert.Equal(binRes.CatalogContentHash, File.ReadAllText(binRes.OutputHashPath!).Trim());
            Assert.True(AddressablesCatalogUpdater.TryVerifyCatalogAndHash(
                outBinCatalog,
                out string? binVerifyErr,
                expectedBundleMatch: "fixture",
                expectedCrc32: expectedCrc,
                expectedBundleSize: expectedSize,
                expectedBundleHash: expectedBundleMd5), binVerifyErr);

            // Confirm untouched sibling bundle kept its original hash (0x5A * 16) because shared hashId appended a new slot.
            Assert.True(AddressablesCatalogDependencyResolver.TryParseBinaryCatalog(outBinCatalog, out var parsedBin));
            var untouchedNode = parsedBin!.Bundles.Single(b => b.BundleFileName == "untouched.bundle");
            Assert.Equal("404", untouchedNode.Crc);
            Assert.Equal(Convert.ToHexStringLower(Enumerable.Repeat((byte)0x5A, 16).ToArray()), untouchedNode.Hash);

            // 3. Fail-closed checks on malformed/unsupported layouts without corrupting source files
            string malformedJson = Path.Combine(temp.FullName, "malformed.json");
            byte[] malformedJsonBytes = "{ \"m_EntryDataString\": \"NOT-VALID-BASE64!!!\", \"m_ExtraDataString\": \"\" }"u8.ToArray();
            File.WriteAllBytes(malformedJson, malformedJsonBytes);
            string malformedOut = Path.Combine(temp.FullName, "malformed_out.json");
            Assert.Throws<InvalidDataException>(() => AddressablesCatalogUpdater.UpdateCatalogForBundle(malformedJson, bundlePath, malformedOut));
            Assert.Equal(malformedJsonBytes, File.ReadAllBytes(malformedJson));
            Assert.False(File.Exists(malformedOut));

            string badVerBin = Path.Combine(temp.FullName, "unsupported_ver.bin");
            byte[] badVerBytes = (byte[])origBin.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(badVerBytes.AsSpan(4, 4), 99);
            File.WriteAllBytes(badVerBin, badVerBytes);
            string badVerOut = Path.Combine(temp.FullName, "unsupported_ver_out.bin");
            Assert.Throws<NotSupportedException>(() => AddressablesCatalogUpdater.UpdateCatalogForBundle(badVerBin, bundlePath, badVerOut));
            Assert.Equal(badVerBytes, File.ReadAllBytes(badVerBin));
            Assert.False(File.Exists(badVerOut));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TransactionalWriteJournal_EnforcesMandatoryReopenRollbackAndRecoversCrashesAtPreparingApplyingAndVerifying()
    {
        var temp = Directory.CreateTempSubdirectory("as-mod-wal-recovery-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "project");
            string journalDir = Path.Combine(temp.FullName, "journals");
            string backupDir = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(backupDir);

            // 1. Mandatory independent reopen validation failure during Verifying rolls back all touched files.
            string bundlePath = Path.Combine(rootDir, "fixture_6000_5.bundle");
            string catalogPath = Path.Combine(rootDir, "catalog.json");
            string catalogHashPath = Path.Combine(rootDir, "catalog.hash");
            File.Copy(Fixture60005Bundle, bundlePath);

            uint origCrc = UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(bundlePath);
            long origLen = new FileInfo(bundlePath).Length;
            File.WriteAllText(catalogPath, BuildCatalogJson(("fixture_6000_5.bundle", "cab_fx", origCrc, origLen)), new UTF8Encoding(false));
            File.WriteAllText(catalogHashPath, AddressablesCatalogUpdater.ComputeCatalogHash(catalogPath), new UTF8Encoding(false));

            string origBundleSha = ComputeSha256(bundlePath);
            string origCatalogSha = ComputeSha256(catalogPath);
            string origHashSha = ComputeSha256(catalogHashPath);

            string repackedValidBundle = Path.Combine(temp.FullName, "repacked_valid.bundle");
            BundleTextAssetEditor.WriteRepackedCopy(
                bundlePath,
                Fixture60005Entry,
                Fixture60005TextPathId,
                "Valid edited bundle payload paired with broken catalog hash"u8.ToArray(),
                repackedValidBundle,
                UnityFsCompressionMode.Lz4);

            // Stage valid bundle + valid catalog + intentionally mismatched .hash -> must fail in Verifying and roll back all 3 files.
            string stagedCatalog = Path.Combine(temp.FullName, "staged_catalog.json");
            AddressablesCatalogUpdater.UpdateCatalogForBundle(catalogPath, repackedValidBundle, stagedCatalog, bundleNameMatch: "fixture_6000_5.bundle");

            TransactionResult verifyFailRes = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromStagedFile(bundlePath, repackedValidBundle, expectedOriginalSha256: origBundleSha),
                    FileEditOperation.FromStagedFile(catalogPath, stagedCatalog, expectedOriginalSha256: origCatalogSha),
                    FileEditOperation.FromBytes(catalogHashPath, Encoding.UTF8.GetBytes(new string('f', 32)), expectedOriginalSha256: origHashSha)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    RequireIndependentReopenValidation = true
                });

            Assert.Equal(TransactionStatus.VerificationFailed, verifyFailRes.Status);
            Assert.NotEmpty(verifyFailRes.VerificationFailures);
            Assert.Equal(origBundleSha, ComputeSha256(bundlePath));
            Assert.Equal(origCatalogSha, ComputeSha256(catalogPath));
            Assert.Equal(origHashSha, ComputeSha256(catalogHashPath));

            var failedJournal = AssetEditTransaction.ReadJournal(verifyFailRes.JournalPath!);
            Assert.Equal(TransactionJournalState.RolledBack, failedJournal.State);
            Assert.Contains(TransactionJournalState.Preparing, failedJournal.StateHistory);
            Assert.Contains(TransactionJournalState.Staged, failedJournal.StateHistory);
            Assert.Contains(TransactionJournalState.Applying, failedJournal.StateHistory);
            Assert.Contains(TransactionJournalState.Verifying, failedJournal.StateHistory);

            // 2. Clean commit with matching .hash records full Preparing -> Staged -> BackupsCreated -> Applying -> Verifying -> Committed transitions
            string validHash = AddressablesCatalogUpdater.ComputeCatalogHash(stagedCatalog);
            TransactionResult commitRes = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromStagedFile(bundlePath, repackedValidBundle, expectedOriginalSha256: origBundleSha),
                    FileEditOperation.FromStagedFile(catalogPath, stagedCatalog, expectedOriginalSha256: origCatalogSha),
                    FileEditOperation.FromBytes(catalogHashPath, Encoding.UTF8.GetBytes(validHash), expectedOriginalSha256: origHashSha)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    RequireIndependentReopenValidation = true
                });

            Assert.Equal(TransactionStatus.Committed, commitRes.Status);
            var committedJournal = AssetEditTransaction.ReadJournal(commitRes.JournalPath!);
            Assert.Equal(
                new[]
                {
                    TransactionJournalState.Preparing,
                    TransactionJournalState.Staged,
                    TransactionJournalState.BackupsCreated,
                    TransactionJournalState.Applying,
                    TransactionJournalState.Verifying,
                    TransactionJournalState.Committed
                },
                committedJournal.StateHistory);

            // 3. Simulated crashes at Preparing, Applying, and Verifying stages in a dedicated WAL directory
            string crashJournalDir = Path.Combine(temp.FullName, "crash_journals");
            string crashBackupDir = Path.Combine(temp.FullName, "crash_backups");
            Directory.CreateDirectory(crashJournalDir);
            Directory.CreateDirectory(crashBackupDir);

            // Crash A: Preparing (leftover temp file only, target untouched)
            string targetPrep = Path.Combine(rootDir, "crash_prep.assets");
            File.Copy(Fixture20223PlayerAssets, targetPrep);
            string prepOrigSha = ComputeSha256(targetPrep);
            string prepTemp = targetPrep + ".staged.tmp";
            File.WriteAllBytes(prepTemp, "partial-staging-bytes"u8.ToArray());

            var walPrep = TransactionalWriteJournal.BeginPreparing(
                crashJournalDir,
                crashBackupDir,
                new[]
                {
                    new WriteJournalFileRecord
                    {
                        Index = 0,
                        TargetPath = targetPrep,
                        StagedTempPath = prepTemp,
                        BackupPath = null,
                        ExistedBefore = true,
                        SourcePreSha256 = prepOrigSha,
                        SourcePreLength = new FileInfo(targetPrep).Length
                    }
                },
                rootDirectory: rootDir,
                transactionId: "tx-crash-preparing");

            // Crash B: Applying (file 0 already overwritten, file 1 still staged)
            string targetApply0 = Path.Combine(rootDir, "crash_apply0.assets");
            string targetApply1 = Path.Combine(rootDir, "crash_apply1.bin");
            File.Copy(Fixture20223PlayerAssets, targetApply0);
            string apply0OrigSha = ComputeSha256(targetApply0);
            long apply0OrigLen = new FileInfo(targetApply0).Length;
            string apply0Bak = Path.Combine(crashBackupDir, "tx-crash-applying", "0000_crash_apply0.bak");
            Directory.CreateDirectory(Path.GetDirectoryName(apply0Bak)!);
            File.Copy(targetApply0, apply0Bak);
            File.WriteAllBytes(targetApply0, "half-applied-corrupted-state"u8.ToArray());
            string apply1Temp = targetApply1 + ".staged.tmp";
            File.WriteAllBytes(apply1Temp, "new-file-not-yet-moved"u8.ToArray());

            var walApply = TransactionalWriteJournal.BeginPreparing(
                crashJournalDir,
                crashBackupDir,
                new[]
                {
                    new WriteJournalFileRecord
                    {
                        Index = 0,
                        TargetPath = targetApply0,
                        StagedTempPath = targetApply0 + ".staged.tmp",
                        BackupPath = apply0Bak,
                        ExistedBefore = true,
                        SourcePreSha256 = apply0OrigSha,
                        SourcePreLength = apply0OrigLen,
                        ExpectedNewSha256 = ComputeSha256(targetApply0),
                        ExpectedNewLength = new FileInfo(targetApply0).Length,
                        Applied = true
                    },
                    new WriteJournalFileRecord
                    {
                        Index = 1,
                        TargetPath = targetApply1,
                        StagedTempPath = apply1Temp,
                        BackupPath = null,
                        ExistedBefore = false,
                        ExpectedNewSha256 = ComputeSha256(apply1Temp),
                        ExpectedNewLength = new FileInfo(apply1Temp).Length,
                        Applied = false
                    }
                },
                rootDirectory: rootDir,
                transactionId: "tx-crash-applying");
            walApply = TransactionalWriteJournal.Transition(walApply, WriteJournalState.Staged);
            walApply = TransactionalWriteJournal.Transition(walApply, WriteJournalState.Applying);

            // Crash C: Verifying (both existing target overwritten AND new file created before process died during Verifying)
            string targetVerExisting = Path.Combine(rootDir, "crash_verify_existing.bundle");
            string targetVerNew = Path.Combine(rootDir, "crash_verify_new.resS");
            File.Copy(Fixture60003Bundle, targetVerExisting);
            string verOrigSha = ComputeSha256(targetVerExisting);
            long verOrigLen = new FileInfo(targetVerExisting).Length;
            string verBak = Path.Combine(crashBackupDir, "tx-crash-verifying", "0000_ver.bak");
            Directory.CreateDirectory(Path.GetDirectoryName(verBak)!);
            File.Copy(targetVerExisting, verBak);
            File.WriteAllBytes(targetVerExisting, "written-before-verify-crash"u8.ToArray());
            byte[] verNewBytes = "newly-created-before-verify-crash"u8.ToArray();
            File.WriteAllBytes(targetVerNew, verNewBytes);

            var walVerify = TransactionalWriteJournal.BeginPreparing(
                crashJournalDir,
                crashBackupDir,
                new[]
                {
                    new WriteJournalFileRecord
                    {
                        Index = 0,
                        TargetPath = targetVerExisting,
                        StagedTempPath = targetVerExisting + ".staged.tmp",
                        BackupPath = verBak,
                        ExistedBefore = true,
                        SourcePreSha256 = verOrigSha,
                        SourcePreLength = verOrigLen,
                        ExpectedNewSha256 = ComputeSha256(targetVerExisting),
                        ExpectedNewLength = new FileInfo(targetVerExisting).Length,
                        Applied = true
                    },
                    new WriteJournalFileRecord
                    {
                        Index = 1,
                        TargetPath = targetVerNew,
                        StagedTempPath = targetVerNew + ".staged.tmp",
                        BackupPath = null,
                        ExistedBefore = false,
                        ExpectedNewSha256 = ComputeSha256(targetVerNew),
                        ExpectedNewLength = verNewBytes.Length,
                        Applied = true
                    }
                },
                rootDirectory: rootDir,
                transactionId: "tx-crash-verifying");
            walVerify = TransactionalWriteJournal.Transition(walVerify, WriteJournalState.Staged);
            walVerify = TransactionalWriteJournal.Transition(walVerify, WriteJournalState.Applying);
            walVerify = TransactionalWriteJournal.Transition(walVerify, WriteJournalState.Verifying);

            // Run deterministic crash recovery across all 3 stages
            WriteJournalRecoveryReport recovery = TransactionalWriteJournal.RecoverPendingTransactions(crashJournalDir);
            Assert.Equal(3, recovery.ScannedJournalCount);
            Assert.Equal(0, recovery.SkippedTerminalCount);
            Assert.Equal(3, recovery.RecoveredCount);
            Assert.Equal(0, recovery.RecoveryRequiredCount);
            Assert.False(recovery.HasManualRecoveryRequired);

            Assert.Equal(prepOrigSha, ComputeSha256(targetPrep));
            Assert.False(File.Exists(prepTemp));
            Assert.Equal(apply0OrigSha, ComputeSha256(targetApply0));
            Assert.False(File.Exists(apply1Temp));
            Assert.False(File.Exists(targetApply1));
            Assert.Equal(verOrigSha, ComputeSha256(targetVerExisting));
            Assert.False(File.Exists(targetVerNew));

            Assert.Equal(WriteJournalState.RolledBack, TransactionalWriteJournal.Read(walPrep.JournalFilePath).State);
            Assert.Equal(WriteJournalState.RolledBack, TransactionalWriteJournal.Read(walApply.JournalFilePath).State);
            Assert.Equal(WriteJournalState.RolledBack, TransactionalWriteJournal.Read(walVerify.JournalFilePath).State);

            // Second recovery pass is a no-op (all 3 terminal)
            WriteJournalRecoveryReport secondRecovery = ModPackageUseCases.RecoverPendingWriteTransactions(crashJournalDir);
            Assert.Equal(3, secondRecovery.SkippedTerminalCount);
            Assert.Equal(0, secondRecovery.RecoveredCount);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ModPatchManagerAndAssetEditTransaction_WalStagedTempPathMatchesLiveTemp_AndEarlyAbortRecordsTerminalStateHistory()
    {
        var temp = Directory.CreateTempSubdirectory("as-mod-wal-stage-");
        try
        {
            // 1. Verify ModPatchManager stages to the exact WAL StagedTempPath and crash recovery cleans it up.
            string gameRoot = Path.Combine(temp.FullName, "GameRoot");
            string backupsRoot = Path.Combine(temp.FullName, "Backups");
            string walDir = Path.Combine(temp.FullName, "Wal");
            Directory.CreateDirectory(gameRoot);
            Directory.CreateDirectory(backupsRoot);
            Directory.CreateDirectory(walDir);

            string targetBundle = Path.Combine(gameRoot, "fixture_6000_5.bundle");
            File.Copy(Fixture60005Bundle, targetBundle);
            string origSha = ComputeSha256(targetBundle);

            string patchedBundle = Path.Combine(temp.FullName, "patched.bundle");
            BundleTextAssetEditor.WriteRepackedCopy(
                targetBundle,
                Fixture60005Entry,
                Fixture60005TextPathId,
                "Wal staged temp path match payload"u8.ToArray(),
                patchedBundle,
                UnityFsCompressionMode.Lz4);

            string pkgPath = Path.Combine(temp.FullName, "wal_stage_mod.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[] { new ModPatchStagedFile("fixture_6000_5.bundle", patchedBundle) },
                new ModPatchMetadata("wal.stage.test", "Wal Stage Test", "1.0.0"),
                pkgPath);

            string? observedWalFile = null;
            string? observedStagedPath = null;
            string[]? observedTempMatches = null;
            byte[]? capturedWalBytes = null;
            byte[]? capturedStagedBytes = null;

            ModPatchManager.OnBeforeWriteTargetForTesting = _ =>
            {
                string[] walFiles = Directory.GetFiles(walDir, "*.wal.json");
                observedWalFile = Assert.Single(walFiles);
                var liveWal = TransactionalWriteJournal.Read(observedWalFile);
                Assert.Equal(WriteJournalState.Applying, liveWal.State);
                var fileRec = Assert.Single(liveWal.Files);
                observedStagedPath = fileRec.StagedTempPath;
                Assert.True(File.Exists(observedStagedPath));
                observedTempMatches = Directory.GetFiles(gameRoot, ".asmod-apply-*");
                capturedWalBytes = File.ReadAllBytes(observedWalFile);
                capturedStagedBytes = File.ReadAllBytes(observedStagedPath);
            };

            ModApplyResult applyRes;
            try
            {
                applyRes = ModPatchManager.Apply(
                    pkgPath,
                    gameRoot,
                    backupsRoot,
                    new ModPatchApplyOptions { JournalDirectory = walDir });
            }
            finally
            {
                ModPatchManager.OnBeforeWriteTargetForTesting = null;
            }

            Assert.NotNull(observedWalFile);
            Assert.NotNull(observedStagedPath);
            Assert.NotNull(observedTempMatches);
            Assert.Equal(new[] { observedStagedPath }, observedTempMatches);
            Assert.False(File.Exists(observedStagedPath!));
            Assert.Equal(WriteJournalState.Committed, TransactionalWriteJournal.Read(observedWalFile!).State);

            // Replay the captured mid-apply WAL and staged temp file to verify RecoverPendingTransactions removes the exact StagedTempPath.
            File.WriteAllBytes(observedWalFile!, capturedWalBytes!);
            File.WriteAllBytes(observedStagedPath!, capturedStagedBytes!);
            WriteJournalRecoveryReport crashRecovery = TransactionalWriteJournal.RecoverPendingTransactions(walDir);
            Assert.Equal(1, crashRecovery.RecoveredCount);
            Assert.Equal(0, crashRecovery.RecoveryRequiredCount);
            Assert.Equal(1, Assert.Single(crashRecovery.Entries).CleanedTempFileCount);
            Assert.False(File.Exists(observedStagedPath!));
            Assert.Equal(origSha, ComputeSha256(targetBundle));
            Assert.Equal(WriteJournalState.RolledBack, TransactionalWriteJournal.Read(observedWalFile!).State);

            // 2. Verify AssetEditTransaction early-abort paths record terminal RolledBack in StateHistory.
            string txRoot = Path.Combine(temp.FullName, "TxRoot");
            string txJournalDir = Path.Combine(temp.FullName, "TxJournals");
            string txBackupDir = Path.Combine(temp.FullName, "TxBackups");
            Directory.CreateDirectory(txRoot);
            Directory.CreateDirectory(txJournalDir);
            Directory.CreateDirectory(txBackupDir);

            string txTarget = Path.Combine(txRoot, "sample.bin");
            File.WriteAllBytes(txTarget, "original-bytes"u8.ToArray());
            string txOrigSha = ComputeSha256(txTarget);

            // 2a. Mid-transaction ConcurrentModificationBlocked early abort (AbortForConcurrencyBeforeReplace).
            TransactionResult conflictRes = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(txTarget, "updated-bytes"u8.ToArray(), expectedOriginalSha256: txOrigSha)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = txJournalDir,
                    BackupDirectory = txBackupDir,
                    RootDirectory = txRoot,
                    StagedFileVerifier = (_, _) =>
                    {
                        File.WriteAllBytes(txTarget, "concurrent-external-edit"u8.ToArray());
                        return Task.FromResult(StagedFileVerificationResult.Passed());
                    }
                });

            Assert.Equal(TransactionStatus.ConcurrentModificationBlocked, conflictRes.Status);
            Assert.NotNull(conflictRes.Journal);
            Assert.Equal(TransactionJournalState.RolledBack, conflictRes.Journal!.State);
            Assert.Equal(TransactionJournalState.RolledBack, conflictRes.Journal.StateHistory[^1]);
            Assert.Equal(TransactionJournalState.RolledBack, AssetEditTransaction.ReadJournal(conflictRes.JournalPath!).StateHistory[^1]);

            File.WriteAllBytes(txTarget, "original-bytes"u8.ToArray());

            // 2b. Pre-commit StagedFileVerifier failure early abort.
            TransactionResult preVerifyFailRes = await AssetEditTransaction.ExecuteAsync(
                new[]
                {
                    FileEditOperation.FromBytes(txTarget, "updated-bytes"u8.ToArray(), expectedOriginalSha256: txOrigSha)
                },
                new AssetEditTransactionOptions
                {
                    JournalDirectory = txJournalDir,
                    BackupDirectory = txBackupDir,
                    RootDirectory = txRoot,
                    StagedFileVerifier = (_, _) => Task.FromResult(new StagedFileVerificationResult(IsValid: false, FailureReason: "pre-commit reject"))
                });

            Assert.Equal(TransactionStatus.VerificationFailed, preVerifyFailRes.Status);
            Assert.NotNull(preVerifyFailRes.Journal);
            Assert.Equal(TransactionJournalState.RolledBack, preVerifyFailRes.Journal!.State);
            Assert.Equal(TransactionJournalState.RolledBack, preVerifyFailRes.Journal.StateHistory[^1]);
            Assert.Equal(TransactionJournalState.RolledBack, AssetEditTransaction.ReadJournal(preVerifyFailRes.JournalPath!).StateHistory[^1]);
            Assert.Equal(txOrigSha, ComputeSha256(txTarget));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ModDependencies_TopologicalResolutionCyclesFieldConflictsBatchApplyRollbackAndByteIdenticalUninstall()
    {
        var temp = Directory.CreateTempSubdirectory("as-mod-mods-multi-");
        try
        {
            // 1. Dependency resolution: DAG topological order + optional dependency ordering + version bounds + cycle & missing rejection
            string sha = new string('a', 64);
            string origSha = new string('0', 64);

            ModPatchManifest MakePkg(string id, string version, string relPath, ModPatchPackageDependency[]? deps = null,
                ModPatchOperationKind opKind = ModPatchOperationKind.BinaryFileReplacement, long? pathId = null, string? fieldPath = null) =>
                new(
                    SchemaVersion: ModPatchPackage.CurrentSchemaVersion,
                    Id: id,
                    Name: id,
                    Version: version,
                    Author: null,
                    Description: null,
                    CreatedUtc: DateTimeOffset.UtcNow,
                    TargetRootName: "Game",
                    Entries: new[]
                    {
                        new ModPatchFileEntry(
                            RelativePath: relPath,
                            Operation: ModPatchFileOperation.Override,
                            PatchedSha256: sha,
                            PatchedSize: 64,
                            OriginalSha256: origSha,
                            OriginalSize: 64,
                            OperationKind: opKind,
                            TargetSerializedFileName: opKind == ModPatchOperationKind.StructuredAssetEdit ? "CAB-01" : null,
                            TargetPathId: pathId,
                            FieldPath: fieldPath)
                    },
                    TargetCompatibility: deps != null ? new ModPatchTargetCompatibility(PackageDependencies: deps) : null);

            var pkgBase = MakePkg("mod.base", "1.5.0", "Data/base.bin");
            var pkgMid = MakePkg("mod.mid", "2.0.0", "Data/mid.bin", new[] { new ModPatchPackageDependency("mod.base", MinVersion: "1.2.0", MaxVersion: "1.9.0") });
            var pkgAddon = MakePkg("mod.addon", "1.0.0", "Data/addon.bin", new[] { new ModPatchPackageDependency("mod.mid", MinVersion: "2.0.0", Optional: true) });
            var pkgApp = MakePkg("mod.app", "3.0.0", "Data/app.bin", new[] { new ModPatchPackageDependency("mod.mid", MinVersion: "2.0.0") });

            // Supply in scrambled reverse order -> must resolve deterministically with dependencies strictly before dependents.
            var resolved = ModPatchConflictAnalyzer.ResolveInstallOrder(new[] { pkgApp, pkgAddon, pkgMid, pkgBase });
            Assert.True(resolved.IsResolved);
            Assert.Empty(resolved.Issues);
            Assert.Equal(new[] { "mod.base", "mod.mid", "mod.addon", "mod.app" }, resolved.OrderedPackageIds);

            // Missing required dependency rejection
            var missingRes = ModPatchConflictAnalyzer.ResolveInstallOrder(new[] { pkgApp, pkgMid });
            Assert.False(missingRes.IsResolved);
            Assert.Contains(missingRes.Issues, i => i.Kind == ModPatchConflictKind.MissingDependency && i.RelatedPackageId == "mod.base");

            // Version mismatch rejection
            var oldBase = MakePkg("mod.base", "1.0.0", "Data/base.bin");
            var versionRes = ModPatchConflictAnalyzer.ResolveInstallOrder(new[] { pkgMid, oldBase });
            Assert.False(versionRes.IsResolved);
            Assert.Contains(versionRes.Issues, i => i.Kind == ModPatchConflictKind.DependencyVersionMismatch && i.RelatedPackageId == "mod.base");

            // 3-node dependency cycle rejection (A -> B -> C -> A)
            var cycA = MakePkg("cyc.a", "1.0.0", "Data/a.bin", new[] { new ModPatchPackageDependency("cyc.b") });
            var cycB = MakePkg("cyc.b", "1.0.0", "Data/b.bin", new[] { new ModPatchPackageDependency("cyc.c") });
            var cycC = MakePkg("cyc.c", "1.0.0", "Data/c.bin", new[] { new ModPatchPackageDependency("cyc.a") });
            var cycRes = ModPatchConflictAnalyzer.ResolveInstallOrder(new[] { cycA, cycB, cycC });
            Assert.False(cycRes.IsResolved);
            Assert.Contains(cycRes.Issues, i => i.Kind == ModPatchConflictKind.CircularDependency);

            // 2. Fine-grained field-level conflict analysis: conflicting vs disjoint fields on SAME (file, pathId)
            var fieldX = MakePkg("fld.x", "1.0.0", "Data/shared.bundle", opKind: ModPatchOperationKind.StructuredAssetEdit, pathId: 500L, fieldPath: "m_LocalPosition.x");
            var fieldY = MakePkg("fld.y", "1.0.0", "Data/shared.bundle", opKind: ModPatchOperationKind.StructuredAssetEdit, pathId: 500L, fieldPath: "m_LocalPosition.y");
            var fieldArr0 = MakePkg("fld.arr0", "1.0.0", "Data/shared.bundle", opKind: ModPatchOperationKind.StructuredAssetEdit, pathId: 500L, fieldPath: "m_Items.Array.data[0].x");
            var fieldArr1 = MakePkg("fld.arr1", "1.0.0", "Data/shared.bundle", opKind: ModPatchOperationKind.StructuredAssetEdit, pathId: 500L, fieldPath: "m_Items[1].x");
            var fieldArr0Short = MakePkg("fld.arr0.short", "1.0.0", "Data/shared.bundle", opKind: ModPatchOperationKind.StructuredAssetEdit, pathId: 500L, fieldPath: "m_Items[0].x");

            var disjointAnalysis = ModPatchConflictAnalyzer.AnalyzeFieldLevelConflicts(new[] { fieldX, fieldY, fieldArr0, fieldArr1 });
            Assert.False(disjointAnalysis.HasFieldConflicts);
            Assert.Empty(disjointAnalysis.ConflictingFieldEdits);
            Assert.Equal(6, disjointAnalysis.DisjointFieldEditsOnSameObject.Count);

            var conflictAnalysis = ModPatchConflictAnalyzer.AnalyzeFieldLevelConflicts(new[] { fieldArr0, fieldArr0Short });
            Assert.True(conflictAnalysis.HasFieldConflicts);
            var fieldConflict = Assert.Single(conflictAnalysis.ConflictingFieldEdits);
            Assert.Equal(ModFieldOverlapClassification.ConflictingFieldOverlap, fieldConflict.Classification);
            Assert.Equal(500L, fieldConflict.LeftPathId);

            // 3. Real end-to-end multi-mod topological ApplyBatch -> verify -> UninstallBatch -> byte-identical restore
            string gameRoot = Path.Combine(temp.FullName, "GameRoot");
            string aaDir = Path.Combine(gameRoot, "Data", "aa");
            Directory.CreateDirectory(aaDir);

            string bundleA = Path.Combine(aaDir, "bundle_a.bundle");
            string bundleB = Path.Combine(aaDir, "bundle_b.bundle");
            string catalogPath = Path.Combine(aaDir, "catalog.json");
            string catalogHashPath = Path.Combine(aaDir, "catalog.hash");
            File.Copy(Fixture60003Bundle, bundleA);
            File.Copy(Fixture60005Bundle, bundleB);

            uint crcA = UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(bundleA);
            uint crcB = UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(bundleB);
            File.WriteAllText(catalogPath, BuildCatalogJson(
                ("bundle_a.bundle", "cab_a", crcA, new FileInfo(bundleA).Length),
                ("bundle_b.bundle", "cab_b", crcB, new FileInfo(bundleB).Length)), new UTF8Encoding(false));
            File.WriteAllText(catalogHashPath, AddressablesCatalogUpdater.ComputeCatalogHash(catalogPath), new UTF8Encoding(false));

            var preBatchSnapshot = SnapshotDirectorySha256(gameRoot);

            // Build Mod 1 (base) modifying bundle_a + Mod 2 (depends on base >= 1.0.0) modifying bundle_b + catalog.json + catalog.hash
            string staging = Path.Combine(temp.FullName, "staging");
            Directory.CreateDirectory(staging);
            string stagedBundleA = Path.Combine(staging, "bundle_a.bundle");
            string stagedBundleB = Path.Combine(staging, "bundle_b.bundle");
            string stagedCatalog = Path.Combine(staging, "catalog.json");
            string stagedCatalogHash = Path.Combine(staging, "catalog.hash");

            byte[] modAText = Encoding.UTF8.GetBytes("Multi-mod Base payload A " + new string('A', 256));
            byte[] modBText = Encoding.UTF8.GetBytes("Multi-mod Dependent payload B " + new string('B', 256));

            BundleTextAssetEditor.WriteRepackedCopy(bundleA, Fixture60003Entry, Fixture60003TextPathId, modAText, stagedBundleA, UnityFsCompressionMode.Lz4);
            BundleTextAssetEditor.WriteRepackedCopy(bundleB, Fixture60005Entry, Fixture60005TextPathId, modBText, stagedBundleB, UnityFsCompressionMode.Lz4HC);

            string intermediateCatalog = Path.Combine(staging, "catalog_step1.json");
            AddressablesCatalogUpdater.UpdateCatalogForBundle(catalogPath, stagedBundleA, intermediateCatalog);
            AddressablesCatalogUpdater.UpdateCatalogForBundle(intermediateCatalog, stagedBundleB, stagedCatalog, new AddressablesCatalogUpdateOptions
            {
                UpdateSidecarHash = true,
                CreateSidecarHashIfMissing = true,
                OutputHashPath = stagedCatalogHash
            });

            string pkgBasePath = Path.Combine(temp.FullName, "mod_base.asmod");
            string pkgDepPath = Path.Combine(temp.FullName, "mod_dependent.asmod");

            ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile(
                        "Data/aa/bundle_a.bundle",
                        stagedBundleA,
                        OperationKind: ModPatchOperationKind.StructuredAssetEdit,
                        TargetSerializedFileName: Fixture60003Entry,
                        TargetPathId: Fixture60003TextPathId,
                        TargetClassId: (int)ClassIDType.TextAsset,
                        FieldPath: "m_Script")
                },
                new ModPatchMetadata("pack.base", "Base Pack", "1.2.0"),
                pkgBasePath);

            ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile(
                        "Data/aa/bundle_b.bundle",
                        stagedBundleB,
                        OperationKind: ModPatchOperationKind.StructuredAssetEdit,
                        TargetSerializedFileName: Fixture60005Entry,
                        TargetPathId: Fixture60005TextPathId,
                        TargetClassId: (int)ClassIDType.TextAsset,
                        FieldPath: "m_Script"),
                    new ModPatchStagedFile("Data/aa/catalog.json", stagedCatalog, IsCatalogUpdate: true),
                    new ModPatchStagedFile("Data/aa/catalog.hash", stagedCatalogHash, IsCatalogUpdate: false)
                },
                new ModPatchMetadata(
                    "pack.dependent",
                    "Dependent Pack",
                    "2.0.0",
                    TargetCompatibility: new ModPatchTargetCompatibility(
                        PackageDependencies: new[] { new ModPatchPackageDependency("pack.base", MinVersion: "1.0.0", MaxVersion: "2.0.0") })),
                pkgDepPath);

            // 3a. Verify mid-batch reopen validation failure on pkg #2 automatically rolls back pkg #1 byte-for-byte.
            string corruptBundleB = Path.Combine(staging, "corrupt_bundle_b.bundle");
            File.WriteAllBytes(corruptBundleB, "CORRUPT_NOT_A_UNITYFS_BUNDLE"u8.ToArray());
            string pkgCorruptDepPath = Path.Combine(temp.FullName, "mod_corrupt_dep.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[] { new ModPatchStagedFile("Data/aa/bundle_b.bundle", corruptBundleB) },
                new ModPatchMetadata(
                    "pack.corrupt.dep",
                    "Corrupt Dependent Pack",
                    "1.0.0",
                    TargetCompatibility: new ModPatchTargetCompatibility(
                        PackageDependencies: new[] { new ModPatchPackageDependency("pack.base", MinVersion: "1.0.0") })),
                pkgCorruptDepPath);

            string backupRootRollback = Path.Combine(temp.FullName, "backups_rollback");
            Assert.Throws<InvalidDataException>(() => ModPatchManager.ApplyBatch(
                new[] { pkgCorruptDepPath, pkgBasePath },
                gameRoot,
                backupRootRollback));

            // Failure in pack.corrupt.dep during Verifying rolled back pack.base byte-identically.
            Assert.Equal(preBatchSnapshot, SnapshotDirectorySha256(gameRoot));
            Assert.Empty(ModPatchManager.ListInstalledRestoreManifests(backupRootRollback));

            // 3b. Valid batch apply via ModPackageUseCases (passed in reverse order -> installs [pack.base, pack.dependent])
            string backupRootOk = Path.Combine(temp.FullName, "backups_ok");
            var historyStore = new ModHistoryStore(Path.Combine(temp.FullName, "mod-history.json"));

            var batchPlan = ModPackageUseCases.PlanModBatchInstall(new[] { pkgDepPath, pkgBasePath }, gameRoot);
            Assert.True(batchPlan.CanApply);
            Assert.Equal(new[] { "pack.base", "pack.dependent" }, batchPlan.OrderedPackageIds);

            var batchApply = ModPackageUseCases.ApplyModPatchPackages(
                new[] { pkgDepPath, pkgBasePath },
                gameRoot,
                backupRootOk,
                historyStore: historyStore);

            Assert.Equal(2, batchApply.AppliedPackages.Count);
            Assert.Equal(new[] { "pack.base", "pack.dependent" }, batchApply.OrderedPackageIds);
            Assert.All(batchApply.AppliedPackages, p => Assert.True(p.IndependentReopenVerified));
            Assert.Equal(modAText, ReadTextAsset(bundleA, Fixture60003TextPathId));
            Assert.Equal(modBText, ReadTextAsset(bundleB, Fixture60005TextPathId));
            Assert.True(AddressablesCatalogUpdater.TryVerifyCatalogAndHash(catalogPath, out string? catErr), catErr);

            // 3c. Reverse-order uninstall via ModPackageUseCases restores gameRoot byte-identically.
            var restoreManifests = batchApply.AppliedPackages.Select(static p => p.RestoreManifestPath).ToArray();
            var batchUninstall = ModPackageUseCases.UninstallModPatchPackages(
                restoreManifests,
                gameRoot,
                new ModPatchRestoreOptions(DeleteBackupAfterRestore: true, AllowExternalModifications: false),
                historyStore: historyStore);

            Assert.Equal(4, batchUninstall.TotalRestoredFileCount);
            Assert.Equal(0, batchUninstall.TotalRemovedAddedFileCount);
            Assert.Equal(preBatchSnapshot, SnapshotDirectorySha256(gameRoot));
            Assert.Empty(ModPatchManager.ListInstalledRestoreManifests(backupRootOk));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void Benchmarks_StreamingVsBufferedUnityFsRepackAndResSPatch_RecordsComparisonMetrics()
    {
        var temp = Directory.CreateTempSubdirectory("as-mod-bench-");
        try
        {
            // Build a 32 MiB UnityFS bundle from a real Unity 6000.5 fixture CAB + a 32 MiB streamed .resS node.
            const int largePayloadSize = 32 * 1024 * 1024;
            string largeResFile = Path.Combine(temp.FullName, "large_32mb.resS");
            WriteDeterministicFile(largeResFile, largePayloadSize, seed: 7);

            string largeBundlePath = Path.Combine(temp.FullName, "large_32mb.bundle");
            UnityFsBundleRepacker.RepackBundleStreaming(
                Fixture60005Bundle,
                largeBundlePath,
                new[] { UnityFsStreamEntryMutation.FromFile(Fixture60005Entry + ".resS", largeResFile, flagsIfAdded: 0u) },
                UnityFsCompressionMode.Lz4);

            // Prepare a patched CAB file on disk so we mutate only the CAB while streaming the untouched 32 MiB .resS entry.
            string patchedCabPath = Path.Combine(temp.FullName, "patched_cab.bin");
            byte[] patchedCabBytes;
            using (var fs = File.OpenRead(largeBundlePath))
            using (var fr = FileReader.OpenPlain(largeBundlePath, fs))
            using (var bf = new BundleFile(fr))
            {
                var cabFile = bf.fileList.Single(f => f.path == Fixture60005Entry);
                byte[] origCab = new byte[cabFile.stream.Length];
                cabFile.stream.Position = 0;
                cabFile.stream.ReadExactly(origCab);
                patchedCabBytes = TextAssetEditor.ReplacePayload(origCab, Fixture60005TextPathId, "Benchmark streaming repack payload"u8.ToArray());
                File.WriteAllBytes(patchedCabPath, patchedCabBytes);
            }

            // Warm up JIT on small fixture before measuring.
            string warmupOut = Path.Combine(temp.FullName, "warmup.bundle");
            UnityFsBundleRepacker.RepackBundleStreaming(
                Fixture60005Bundle,
                warmupOut,
                new[] { UnityFsStreamEntryMutation.FromFile(Fixture60005Entry, patchedCabPath) },
                UnityFsCompressionMode.Lz4);

            // Buffered multi-copy MemoryStream/byte[] repack of the 32 MiB bundle
            string legacyOut = Path.Combine(temp.FullName, "legacy_repack_lz4.bundle");
            var legacyBundleMetrics = MeasureExecution(() =>
                LegacyBufferedUnityFsRepackForBenchmark(largeBundlePath, legacyOut, Fixture60005Entry, patchedCabBytes, UnityFsCompressionMode.Lz4));

            // Streaming 128 KiB chunked UnityFsBundleRepacker.RepackBundleStreaming on the exact same 32 MiB bundle
            string streamingOut = Path.Combine(temp.FullName, "streaming_repack_lz4.bundle");
            var streamingBundleMetrics = MeasureExecution(() =>
                UnityFsBundleRepacker.RepackBundleStreaming(
                    largeBundlePath,
                    streamingOut,
                    new[] { UnityFsStreamEntryMutation.FromFile(Fixture60005Entry, patchedCabPath) },
                    UnityFsCompressionMode.Lz4));

            Assert.Equal(
                UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(legacyOut),
                UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(streamingOut));

            // Streaming .resS append benchmark (32 MiB existing .resS + 1 MiB new texture payload)
            string newTexFile = Path.Combine(temp.FullName, "new_tex_1mb.bin");
            WriteDeterministicFile(newTexFile, 1024 * 1024, seed: 99);

            string legacyResOut = Path.Combine(temp.FullName, "legacy_ress.resS");
            var legacyResMetrics = MeasureExecution(() =>
            {
                byte[] existing = File.ReadAllBytes(largeResFile);
                byte[] added = File.ReadAllBytes(newTexFile);
                long offset = SerializedFileObjectPatcher.Align64(existing.LongLength, 16);
                byte[] combined = new byte[offset + added.Length];
                Buffer.BlockCopy(existing, 0, combined, 0, existing.Length);
                Buffer.BlockCopy(added, 0, combined, (int)offset, added.Length);
                File.WriteAllBytes(legacyResOut, combined);
            });

            string streamResOut = Path.Combine(temp.FullName, "stream_ress.resS");
            var streamingResMetrics = MeasureExecution(() =>
                ExternalResourceStreamPatcher.PatchResource(
                    ExternalResourcePatchRequest.FromFile(
                        largeResFile,
                        streamResOut,
                        newTexFile,
                        ExternalResourceAssetKind.Texture2D,
                        ExternalResourceWriteMode.AppendAligned,
                        alignment: 16)));

            Assert.Equal(ComputeSha256(legacyResOut), ComputeSha256(streamResOut));

            // Streaming allocations must stay well below legacy buffered allocations.
            Assert.True(
                streamingBundleMetrics.AllocatedBytes < legacyBundleMetrics.AllocatedBytes / 3,
                $"Expected streaming UnityFS repack allocations ({streamingBundleMetrics.AllocatedBytes:N0} B) < 1/3 of legacy buffered ({legacyBundleMetrics.AllocatedBytes:N0} B).");
            Assert.True(
                streamingResMetrics.AllocatedBytes < legacyResMetrics.AllocatedBytes / 10,
                $"Expected streaming .resS patch allocations ({streamingResMetrics.AllocatedBytes:N0} B) < 1/10 of legacy buffered ({legacyResMetrics.AllocatedBytes:N0} B).");

            // Write benchmark JSON to gitignored scratch directory.
            string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
            string benchDir = Path.Combine(repoRoot, "scratch", "benchmarks", "safe-containers");
            Directory.CreateDirectory(benchDir);
            string benchJsonPath = Path.Combine(benchDir, "benchmarks.json");

            var report = new
            {
                recordedUtc = DateTimeOffset.UtcNow,
                payloadSizeMiB = largePayloadSize / (1024 * 1024),
                unityFsRepackLz4 = new
                {
                    bufferedBaseline = legacyBundleMetrics,
                    streamingOptimized = streamingBundleMetrics,
                    allocatedReductionFactor = Math.Round((double)legacyBundleMetrics.AllocatedBytes / Math.Max(1, streamingBundleMetrics.AllocatedBytes), 2),
                    peakManagedReductionFactor = Math.Round((double)Math.Max(1, legacyBundleMetrics.PeakManagedDeltaBytes) / Math.Max(1, streamingBundleMetrics.PeakManagedDeltaBytes), 2)
                },
                externalResSPatch = new
                {
                    bufferedBaseline = legacyResMetrics,
                    streamingOptimized = streamingResMetrics,
                    allocatedReductionFactor = Math.Round((double)legacyResMetrics.AllocatedBytes / Math.Max(1, streamingResMetrics.AllocatedBytes), 2),
                    peakManagedReductionFactor = Math.Round((double)Math.Max(1, legacyResMetrics.PeakManagedDeltaBytes) / Math.Max(1, streamingResMetrics.PeakManagedDeltaBytes), 2)
                }
            };

            File.WriteAllText(
                benchJsonPath,
                JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private sealed record BenchmarkMeasurement(
        double ElapsedMs,
        long AllocatedBytes,
        long PeakManagedDeltaBytes,
        int Gen2Collections);

    private static BenchmarkMeasurement MeasureExecution(Action action)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long baseManaged = GC.GetTotalMemory(forceFullCollection: true);
        long peakManaged = baseManaged;
        using var cts = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                long current = GC.GetTotalMemory(forceFullCollection: false);
                if (current > peakManaged)
                {
                    peakManaged = current;
                }
                await Task.Delay(2);
            }
        });

        int gen2Before = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        action();
        sw.Stop();
        long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        int gen2After = GC.CollectionCount(2);
        long endManaged = GC.GetTotalMemory(forceFullCollection: false);
        if (endManaged > peakManaged) peakManaged = endManaged;

        cts.Cancel();
        try { sampler.Wait(); } catch { }

        return new BenchmarkMeasurement(
            ElapsedMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            AllocatedBytes: Math.Max(0, allocAfter - allocBefore),
            PeakManagedDeltaBytes: Math.Max(0, peakManaged - baseManaged),
            Gen2Collections: Math.Max(0, gen2After - gen2Before));
    }

    private static void LegacyBufferedUnityFsRepackForBenchmark(
        string sourcePath,
        string outputPath,
        string entryPath,
        byte[] replacementBytes,
        UnityFsCompressionMode compression)
    {
        // Reproduces the legacy buffered MemoryStream/byte[] repack pipeline for direct streaming comparison.
        using var srcFs = File.OpenRead(sourcePath);
        using var plainReader = FileReader.OpenPlain(sourcePath, srcFs);
        using var bundle = new BundleFile(plainReader, UnityFsBundleRepacker.SizeLimit);
        var originalPayload = UnityFsBundleRepacker.GetBundlePayload(bundle).ToArray();

        using var payloadMs = new MemoryStream();
        var updatedNodes = new List<(string Path, uint Flags, long Offset, long Size)>();
        long prevEnd = 0;
        foreach (var node in bundle.DirectoryNodes.OrderBy(static n => n.offset))
        {
            if (node.offset > prevEnd)
            {
                payloadMs.Write(originalPayload, (int)prevEnd, (int)(node.offset - prevEnd));
            }
            else if (payloadMs.Position % 16 != 0 && node.offset % 16 == 0)
            {
                while (payloadMs.Position % 16 != 0) payloadMs.WriteByte(0);
            }

            long newOff = payloadMs.Position;
            byte[] entryBytes = node.path == entryPath
                ? replacementBytes
                : originalPayload.AsSpan((int)node.offset, (int)node.size).ToArray();
            payloadMs.Write(entryBytes);
            updatedNodes.Add((node.path, node.flags, newOff, entryBytes.Length));
            prevEnd = node.offset + node.size;
        }

        byte[] uncompressedPayload = payloadMs.ToArray();
        var blocks = new List<(uint Uncomp, uint Comp, ushort Flags)>();
        using var compMs = new MemoryStream();
        byte[] scratch = new byte[LZ4Codec.MaximumOutputSize(UnityFsBundleRepacker.DefaultChunkSize)];
        var level = compression == UnityFsCompressionMode.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;

        int offset = 0;
        while (offset < uncompressedPayload.Length)
        {
            int count = Math.Min(UnityFsBundleRepacker.DefaultChunkSize, uncompressedPayload.Length - offset);
            int enc = LZ4Codec.Encode(uncompressedPayload.AsSpan(offset, count), scratch.AsSpan(), level);
            if (enc > 0 && enc < count)
            {
                blocks.Add(((uint)count, (uint)enc, (ushort)compression));
                compMs.Write(scratch, 0, enc);
            }
            else
            {
                blocks.Add(((uint)count, (uint)count, 0));
                compMs.Write(uncompressedPayload, offset, count);
            }
            offset += count;
        }

        using var tableMs = new MemoryStream();
        tableMs.Write(new byte[16]);
        WriteInt32BE(tableMs, blocks.Count);
        foreach (var blk in blocks)
        {
            WriteUInt32BE(tableMs, blk.Uncomp);
            WriteUInt32BE(tableMs, blk.Comp);
            WriteUInt16BE(tableMs, blk.Flags);
        }
        WriteInt32BE(tableMs, updatedNodes.Count);
        foreach (var n in updatedNodes)
        {
            WriteInt64BE(tableMs, n.Offset);
            WriteInt64BE(tableMs, n.Size);
            WriteUInt32BE(tableMs, n.Flags);
            tableMs.Write(Encoding.UTF8.GetBytes(n.Path));
            tableMs.WriteByte(0);
        }

        byte[] uncompTable = tableMs.ToArray();
        byte[] compTableBuf = new byte[LZ4Codec.MaximumOutputSize(uncompTable.Length)];
        int compTableLen = LZ4Codec.Encode(uncompTable, compTableBuf, level);
        byte[] finalTable = (compTableLen > 0 && compTableLen < uncompTable.Length)
            ? compTableBuf.AsSpan(0, compTableLen).ToArray()
            : uncompTable;
        ArchiveFlags flags = ArchiveFlags.BlocksAndDirectoryInfoCombined
            | (ReferenceEquals(finalTable, uncompTable) ? 0 : (ArchiveFlags)compression);

        using var resultMs = new MemoryStream();
        resultMs.Write("UnityFS\0"u8);
        WriteUInt32BE(resultMs, bundle.m_Header.version);
        resultMs.Write(Encoding.UTF8.GetBytes(bundle.m_Header.unityVersion));
        resultMs.WriteByte(0);
        resultMs.Write(Encoding.UTF8.GetBytes(bundle.m_Header.unityRevision));
        resultMs.WriteByte(0);
        long sizePos = resultMs.Position;
        WriteInt64BE(resultMs, 0);
        WriteUInt32BE(resultMs, (uint)finalTable.Length);
        WriteUInt32BE(resultMs, (uint)uncompTable.Length);
        WriteUInt32BE(resultMs, (uint)flags);
        if (bundle.m_Header.version >= 7)
        {
            while (resultMs.Position % 16 != 0) resultMs.WriteByte(0);
        }
        resultMs.Write(finalTable);
        compMs.WriteTo(resultMs);
        resultMs.Position = sizePos;
        WriteInt64BE(resultMs, resultMs.Length);
        byte[] repackedBytes = resultMs.ToArray();

        using (var checkReader = FileReader.OpenPlain("repacked.bundle", new MemoryStream(repackedBytes, writable: false)))
        using (var checkBundle = new BundleFile(checkReader, UnityFsBundleRepacker.SizeLimit))
        {
            var checkPayload = UnityFsBundleRepacker.GetBundlePayload(checkBundle);
            if (!checkPayload.SequenceEqual(uncompressedPayload))
            {
                throw new InvalidDataException("Legacy buffered read-back mismatch.");
            }
        }

        File.WriteAllBytes(outputPath, repackedBytes);
    }

    private static byte[] CreateDeterministicPayload(int length, int seed)
    {
        byte[] data = new byte[length];
        var rng = new Random(seed);
        for (int i = 0; i < data.Length; i += 64)
        {
            int block = Math.Min(64, data.Length - i);
            byte fill = (byte)rng.Next(0, 256);
            if ((i / 64) % 3 == 0)
            {
                Array.Fill(data, fill, i, block);
            }
            else
            {
                rng.NextBytes(data.AsSpan(i, block));
            }
        }
        return data;
    }

    private static void WriteDeterministicFile(string path, int totalBytes, int seed)
    {
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024);
        byte[] chunk = CreateDeterministicPayload(256 * 1024, seed);
        int remaining = totalBytes;
        int blockIdx = 0;
        while (remaining > 0)
        {
            int toWrite = Math.Min(chunk.Length, remaining);
            chunk[0] = (byte)(blockIdx & 0xFF);
            chunk[1] = (byte)((blockIdx >> 8) & 0xFF);
            fs.Write(chunk, 0, toWrite);
            remaining -= toWrite;
            blockIdx++;
        }
        fs.Flush(flushToDisk: true);
    }

    private static byte[] ReadTextAsset(string bundlePath, long pathId)
    {
        using var am = new AssetsManager { AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false };
        am.LoadFiles(bundlePath);
        return am.assetsFileList[0].Objects.OfType<TextAsset>().Single(t => t.m_PathID == pathId).m_Script;
    }

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static Dictionary<string, string> SnapshotDirectorySha256(string rootDir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            map[rel] = ComputeSha256(file);
        }
        return map;
    }

    private static string BuildCatalogJson(params (string fileName, string bundleName, uint crc, long size)[] bundles)
    {
        using var entryMs = new MemoryStream();
        using var extraMs = new MemoryStream();
        using (var ebw = new BinaryWriter(entryMs, Encoding.UTF8, leaveOpen: true))
        using (var xbw = new BinaryWriter(extraMs, Encoding.UTF8, leaveOpen: true))
        {
            ebw.Write(bundles.Length);
            for (int i = 0; i < bundles.Length; i++)
            {
                var b = bundles[i];
                int dataIdx = (int)extraMs.Position;
                string optionsJson = JsonSerializer.Serialize(new
                {
                    m_Hash = "0123456789abcdef0123456789abcdef",
                    m_Crc = b.crc,
                    m_Timeout = 0,
                    m_ChunkedTransfer = false,
                    m_RedirectLimit = -1,
                    m_RetryCount = 0,
                    m_BundleName = b.bundleName,
                    m_AssetLoadMode = 0,
                    m_BundleSize = b.size,
                    m_UseCrcForCachedBundles = true,
                    m_UseUWRForLocalBundles = false,
                    m_ClearOtherCachedVersionsWhenLoaded = false
                });
                xbw.Write((byte)7);
                byte[] asm = Encoding.ASCII.GetBytes("Unity.ResourceManager");
                xbw.Write((byte)asm.Length);
                xbw.Write(asm);
                byte[] cls = Encoding.ASCII.GetBytes("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions");
                xbw.Write((byte)cls.Length);
                xbw.Write(cls);
                byte[] jsonBytes = Encoding.Unicode.GetBytes(optionsJson);
                xbw.Write(jsonBytes.Length);
                xbw.Write(jsonBytes);
                xbw.Flush();

                ebw.Write(i);
                ebw.Write(0);
                ebw.Write(-1);
                ebw.Write(0);
                ebw.Write(dataIdx);
                ebw.Write(0);
                ebw.Write(0);
            }
        }

        var root = new
        {
            m_LocatorId = "AddressablesMainContentCatalog",
            m_ProviderIds = new[] { "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider" },
            m_InternalIdPrefixes = Array.Empty<string>(),
            m_InternalIds = bundles.Select(b => $"{{UnityEngine.AddressableAssets.Addressables.RuntimePath}}/StandaloneWindows64/{b.fileName}").ToArray(),
            m_KeyDataString = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }),
            m_BucketDataString = Convert.ToBase64String(new byte[] { 0, 0, 0, 0 }),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = Convert.ToBase64String(extraMs.ToArray())
        };
        return JsonSerializer.Serialize(root);
    }

    private static byte[] BuildBinaryCatalogWithSharedHashSlot(
        byte[] sharedHashBytes,
        params (string fileName, string bundleName, uint crc, uint size)[] bundles)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        const uint keysOffset = 36u;
        int keysByteSize = bundles.Length * 8;
        bw.Write(new byte[32]);
        bw.Write(keysByteSize);
        bw.Write(new byte[keysByteSize]);

        uint WriteAsciiString(string s)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(s);
            bw.Write(bytes.Length);
            uint offset = (uint)ms.Position;
            bw.Write(bytes);
            return offset;
        }

        uint WriteDynamicPathString(string path, char sep)
        {
            var segments = path.Split(new[] { sep }, StringSplitOptions.RemoveEmptyEntries);
            uint nextId = uint.MaxValue;
            for (int i = 0; i < segments.Length; i++)
            {
                uint partStrId = WriteAsciiString(segments[i]);
                uint nodeOffset = (uint)ms.Position;
                bw.Write(partStrId);
                bw.Write(nextId);
                nextId = nodeOffset | 0x40000000u;
            }
            return nextId;
        }

        uint WriteUInt32Array(uint[] values)
        {
            bw.Write(values.Length * 4);
            uint offset = (uint)ms.Position;
            foreach (var v in values) bw.Write(v);
            return offset;
        }

        uint idOffset = WriteAsciiString("AddressablesMainContentCatalog");
        uint providerOffset = WriteDynamicPathString("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider", '.');

        // Write ONE shared 16-byte hash slot referenced by ALL bundles to test safe non-clobbering hash update.
        uint sharedHashOff = (uint)ms.Position;
        bw.Write(sharedHashBytes, 0, 16);

        var locationOffsets = new uint[bundles.Length];
        for (int i = 0; i < bundles.Length; i++)
        {
            locationOffsets[i] = (uint)ms.Position;
            bw.Write(new byte[28]);
        }

        for (int i = 0; i < bundles.Length; i++)
        {
            var b = bundles[i];
            uint primaryKeyOff = WriteAsciiString(b.bundleName);
            uint internalIdOff = WriteDynamicPathString(
                $"{{UnityEngine.AddressableAssets.Addressables.RuntimePath}}/StandaloneWindows64/{b.fileName}", '/');

            uint bundleNameOff = WriteAsciiString(b.bundleName);
            uint serializedDataOff = (uint)ms.Position;

            bw.Write(sharedHashOff);
            bw.Write(bundleNameOff);
            bw.Write(b.crc);
            bw.Write(b.size);
            bw.Write(uint.MaxValue);

            uint extraDataOff = (uint)ms.Position;
            bw.Write(uint.MaxValue);
            bw.Write(serializedDataOff);

            long savedPos = ms.Position;
            ms.Position = locationOffsets[i];
            bw.Write(primaryKeyOff);
            bw.Write(internalIdOff);
            bw.Write(providerOffset);
            bw.Write(uint.MaxValue);
            bw.Write(0);
            bw.Write(extraDataOff);
            bw.Write(uint.MaxValue);
            ms.Position = savedPos;

            uint locSetOff = WriteUInt32Array(new[] { locationOffsets[i] });
            savedPos = ms.Position;
            ms.Position = keysOffset + i * 8;
            bw.Write(primaryKeyOff);
            bw.Write(locSetOff);
            ms.Position = savedPos;
        }

        ms.Position = 0;
        bw.Write(AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
        bw.Write(2);
        bw.Write(keysOffset);
        bw.Write(idOffset);
        bw.Write(uint.MaxValue);
        bw.Write(uint.MaxValue);
        bw.Write(uint.MaxValue);
        bw.Write(uint.MaxValue);

        bw.Flush();
        return ms.ToArray();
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
}
