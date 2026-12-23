#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class OperationDiagnosticsAndLifecycleTests
    {
        // =========================================================================
        // 1. Structured Result, Diagnostic Contracts & Reader Limit Validation
        // =========================================================================

        [Fact]
        public void OperationContracts_AllStatusesDiagnosticsAndLimitValidation_BehaveDeterministically()
        {
            var infoDiag = new AssetDiagnostic(
                AssetDiagnosticCode.OperationCanceled,
                AssetOperationStage.Read,
                AssetDiagnosticSeverity.Info,
                "Canceled cleanly",
                FilePath: "sample.bundle",
                ObjectPathId: 42,
                AssetType: ClassIDType.TextAsset,
                EngineVersion: "6000.0.0f1",
                ByteOffset: 128);

            Assert.Equal("AS_OPERATION_CANCELED", infoDiag.Code);
            Assert.Equal(AssetOperationStage.Read, infoDiag.Stage);
            Assert.Equal(AssetDiagnosticSeverity.Info, infoDiag.Severity);
            Assert.Equal("sample.bundle", infoDiag.FilePath);
            Assert.Equal(42L, infoDiag.ObjectPathId);
            Assert.Equal(ClassIDType.TextAsset, infoDiag.AssetType);
            Assert.Equal("6000.0.0f1", infoDiag.EngineVersion);
            Assert.Equal(128L, infoDiag.ByteOffset);

            var warnDiag = new AssetDiagnostic(
                AssetDiagnosticCode.TypeTreeMissing,
                AssetOperationStage.Read,
                AssetDiagnosticSeverity.Warning,
                "Missing external TypeTree");
            var errDiag = new AssetDiagnostic(
                AssetDiagnosticCode.ReadTruncated,
                AssetOperationStage.Read,
                AssetDiagnosticSeverity.Error,
                "Truncated input",
                FilePath: "trunc.assets",
                ByteOffset: 64);

            var mutableList = new List<AssetDiagnostic> { warnDiag };
            var succeeded = AssetOperationResult<int>.Succeeded(3, mutableList);
            mutableList.Add(errDiag); // Mutating caller list must not affect frozen result diagnostics
            Assert.Equal(AssetOperationStatus.Succeeded, succeeded.Status);
            Assert.True(succeeded.IsSuccess);
            Assert.False(succeeded.HasErrors);
            Assert.True(succeeded.HasWarnings);
            Assert.Equal(3, succeeded.Value);
            Assert.Single(succeeded.Diagnostics);

            var partial = AssetOperationResult<int>.Partial(1, new[] { errDiag });
            Assert.Equal(AssetOperationStatus.Partial, partial.Status);
            Assert.True(partial.IsPartial);
            Assert.True(partial.HasErrors);
            Assert.Equal(1, partial.Value);

            var failed = AssetOperationResult<int>.Failed(errDiag);
            Assert.Equal(AssetOperationStatus.Failed, failed.Status);
            Assert.True(failed.IsFailed);
            Assert.True(failed.HasErrors);
            Assert.Equal(0, failed.Value);

            var canceled = AssetOperationResult<int>.Canceled("User canceled", AssetOperationStage.Export, "out.glb");
            Assert.Equal(AssetOperationStatus.Canceled, canceled.Status);
            Assert.True(canceled.IsCanceled);
            Assert.False(canceled.HasErrors);
            Assert.Single(canceled.Diagnostics);
            Assert.Equal(AssetDiagnosticCode.OperationCanceled, canceled.Diagnostics[0].Code);
            Assert.Equal(AssetOperationStage.Export, canceled.Diagnostics[0].Stage);
            Assert.Equal("out.glb", canceled.Diagnostics[0].FilePath);

            var unsupported = AssetOperationResult<int>.UnsupportedFormat(new AssetDiagnostic(
                AssetDiagnosticCode.FormatUnsupported,
                AssetOperationStage.Read,
                AssetDiagnosticSeverity.Error,
                "Unsupported container"));
            Assert.Equal(AssetOperationStatus.UnsupportedFormat, unsupported.Status);
            Assert.True(unsupported.IsUnsupportedFormat);
            Assert.True(unsupported.HasErrors);

            // Non-generic result factories cover all five statuses as well.
            Assert.True(AssetOperationResult.Succeeded().IsSuccess);
            Assert.True(AssetOperationResult.Partial().IsPartial);
            Assert.True(AssetOperationResult.Failed(errDiag).IsFailed);
            Assert.True(AssetOperationResult.Canceled("Stopped").IsCanceled);
            Assert.True(AssetOperationResult.UnsupportedFormat(new AssetDiagnostic(
                AssetDiagnosticCode.VersionIncompatible,
                AssetOperationStage.Read,
                AssetDiagnosticSeverity.Error,
                "Incompatible format version")).IsUnsupportedFormat);

            // Default AssetReaderLimits match documented safe defaults.
            var defaults = AssetReaderLimits.Default;
            Assert.Equal(long.MaxValue, defaults.MaxBlockDecompressedBytes);
            Assert.Equal(long.MaxValue, defaults.MaxBundleTotalDecompressedBytes);
            Assert.Equal(128, defaults.MaxTypeTreeDepth);
            Assert.Equal(16_000_000, defaults.MaxCollectionElements);
            Assert.Equal(1024, defaults.MaxEmptyStructElements);
            Assert.Equal(10_000_000, defaults.MaxObjectCount);
            Assert.Equal(4, defaults.MaxContainerNestingDepth);
            Assert.Equal(long.MaxValue, defaults.MaxNestedContainerExtractedBytes);

            var customized = defaults.With(maxBlockDecompressedBytes: 4096, maxContainerNestingDepth: 2);
            Assert.Equal(4096L, customized.MaxBlockDecompressedBytes);
            Assert.Equal(2, customized.MaxContainerNestingDepth);
            Assert.Equal(defaults.MaxTypeTreeDepth, customized.MaxTypeTreeDepth);

            // Validation rejects zero and negative limits.
            Assert.Throws<ArgumentOutOfRangeException>(() => new AssetReaderLimits { MaxBlockDecompressedBytes = 0 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new AssetReaderLimits { MaxBundleTotalDecompressedBytes = -1 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new AssetReaderLimits { MaxTypeTreeDepth = 0 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new AssetReaderLimits { MaxCollectionElements = -5 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new AssetReaderLimits { MaxEmptyStructElements = 0 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new AssetReaderLimits { MaxObjectCount = 0 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new AssetReaderLimits { MaxContainerNestingDepth = 0 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new AssetReaderLimits { MaxNestedContainerExtractedBytes = -10 });
        }

        [Fact]
        public void AssetsManager_LoadFilesWithResult_CoversAllOperationStatusesAndDiagnosticMetadata()
        {
            var tempDir = CreateTempDir("result_statuses");
            try
            {
                var validFixtureSrc = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
                var validPath = Path.Combine(tempDir, "valid_2022_3.bundle");
                File.Copy(validFixtureSrc, validPath);

                // Truncated bundle (cut mid-header)
                var validBytes = File.ReadAllBytes(validPath);
                var truncatedPath = Path.Combine(tempDir, "truncated.bundle");
                File.WriteAllBytes(truncatedPath, validBytes.AsSpan(0, 16).ToArray());

                // Unsupported UnityArchive container
                var unityArchivePath = Path.Combine(tempDir, "legacy_archive.bundle");
                File.WriteAllBytes(unityArchivePath, BuildUnityArchiveHeader("5.3.0f1"));

                // Unrecognized plain text file
                var plainTextPath = Path.Combine(tempDir, "not_unity.txt");
                File.WriteAllText(plainTextPath, "Plain text payload that is not a Unity asset.");

                // Format 22 SerializedFile with 1 healthy TextAsset + 1 corrupt out-of-bounds TextAsset
                var partialObjectsPath = Path.Combine(tempDir, "partial_objects.assets");
                File.WriteAllBytes(partialObjectsPath, BuildFormat22HealthyAndCorruptObjectFile(
                    healthyPathId: 501,
                    healthyName: "HealthyEntry",
                    healthyScript: "intact",
                    corruptPathId: 502));

                // 1) Succeeded on real committed fixture
                using (var am = new AssetsManager())
                {
                    var result = am.LoadFilesWithResult(new[] { validPath });
                    Assert.Equal(AssetOperationStatus.Succeeded, result.Status);
                    Assert.True(result.IsSuccess);
                    Assert.Equal(1, result.Value);
                    Assert.False(result.HasErrors);
                    Assert.Single(am.assetsFileList);
                }

                // 2) Partial when combining valid fixture + truncated bundle
                using (var am = new AssetsManager())
                {
                    var result = am.LoadFilesWithResult(new[] { validPath, truncatedPath });
                    Assert.Equal(AssetOperationStatus.Partial, result.Status);
                    Assert.True(result.IsPartial);
                    Assert.Equal(1, result.Value);
                    var diag = Assert.Single(result.Diagnostics, d => d.Severity == AssetDiagnosticSeverity.Error);
                    Assert.Equal(AssetDiagnosticCode.ReadTruncated, diag.Code);
                    Assert.Equal(AssetOperationStage.Read, diag.Stage);
                    Assert.Equal(Path.GetFullPath(truncatedPath), diag.FilePath, ignoreCase: true);
                    Assert.NotNull(diag.ByteOffset);
                    Assert.Contains(am.Diagnostics, d => d.Code == AssetDiagnosticCode.ReadTruncated);

                    am.ClearDiagnostics();
                    Assert.Empty(am.Diagnostics);
                }

                // 3) Partial with per-object decode diagnostic carrying PathId, AssetType, EngineVersion, and ByteOffset
                using (var am = new AssetsManager())
                {
                    var result = am.LoadFilesWithResult(new[] { partialObjectsPath });
                    Assert.Equal(AssetOperationStatus.Partial, result.Status);
                    Assert.Equal(1, result.Value);

                    var healthy = Assert.Single(am.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>());
                    Assert.Equal("HealthyEntry", healthy.m_Name);
                    Assert.Equal("intact", Encoding.UTF8.GetString(healthy.m_Script));

                    var objDiag = Assert.Single(result.Diagnostics, d => d.ObjectPathId == 502L);
                    Assert.Equal(AssetDiagnosticCode.ReadTruncated, objDiag.Code);
                    Assert.Equal(AssetOperationStage.Decoding, objDiag.Stage);
                    Assert.Equal(AssetDiagnosticSeverity.Error, objDiag.Severity);
                    Assert.Equal(ClassIDType.TextAsset, objDiag.AssetType);
                    Assert.Equal("2022.3.20f1", objDiag.EngineVersion);
                    Assert.Equal(Path.GetFullPath(partialObjectsPath), objDiag.FilePath, ignoreCase: true);
                    Assert.True(objDiag.ByteOffset > 0);
                }

                // 4) Failed on truncated bundle and on missing file
                using (var am = new AssetsManager())
                {
                    var truncResult = am.LoadFilesWithResult(new[] { truncatedPath });
                    Assert.Equal(AssetOperationStatus.Failed, truncResult.Status);
                    Assert.Equal(0, truncResult.Value);
                    var diag = Assert.Single(truncResult.Diagnostics, d => d.Severity == AssetDiagnosticSeverity.Error);
                    Assert.Equal(AssetDiagnosticCode.ReadTruncated, diag.Code);
                    Assert.Equal(Path.GetFullPath(truncatedPath), diag.FilePath, ignoreCase: true);
                }

                using (var am = new AssetsManager())
                {
                    var missingPath = Path.Combine(tempDir, "does_not_exist.bundle");
                    var missingResult = am.LoadFilesWithResult(new[] { missingPath });
                    Assert.Equal(AssetOperationStatus.Failed, missingResult.Status);
                    Assert.Equal(0, missingResult.Value);
                    var diag = Assert.Single(missingResult.Diagnostics, d => d.Severity == AssetDiagnosticSeverity.Error);
                    Assert.Equal(AssetDiagnosticCode.ReadFailed, diag.Code);
                    Assert.Equal(missingPath, diag.FilePath);
                }

                // 5) UnsupportedFormat on UnityArchive container and unrecognized plain file
                using (var am = new AssetsManager())
                {
                    var archiveResult = am.LoadFilesWithResult(new[] { unityArchivePath });
                    Assert.Equal(AssetOperationStatus.UnsupportedFormat, archiveResult.Status);
                    Assert.Equal(0, archiveResult.Value);
                    var diag = Assert.Single(archiveResult.Diagnostics, d => d.Severity == AssetDiagnosticSeverity.Error);
                    Assert.Equal(AssetDiagnosticCode.FormatUnsupported, diag.Code);
                    Assert.Equal(AssetOperationStage.Read, diag.Stage);
                    Assert.Equal(Path.GetFullPath(unityArchivePath), diag.FilePath, ignoreCase: true);
                }

                using (var am = new AssetsManager())
                {
                    var txtResult = am.LoadFilesWithResult(new[] { plainTextPath });
                    Assert.Equal(AssetOperationStatus.UnsupportedFormat, txtResult.Status);
                    Assert.Equal(0, txtResult.Value);
                    var diag = Assert.Single(txtResult.Diagnostics, d => d.Severity == AssetDiagnosticSeverity.Error);
                    Assert.Equal(AssetDiagnosticCode.FormatUnsupported, diag.Code);
                    Assert.Equal(0L, diag.ByteOffset);
                }

                // 6) Canceled on pre-canceled token
                using (var am = new AssetsManager())
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    var cancelResult = am.LoadFilesWithResult(new[] { validPath }, cts.Token);
                    Assert.Equal(AssetOperationStatus.Canceled, cancelResult.Status);
                    Assert.Equal(0, cancelResult.Value);
                    Assert.Empty(am.assetsFileList);
                    Assert.Contains(cancelResult.Diagnostics, d => d.Code == AssetDiagnosticCode.OperationCanceled);
                }
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        // =========================================================================
        // 2. Configurable AssetReaderLimits across BundleFile, TypeTreeHelper, AssetsManager
        // =========================================================================

        [Fact]
        public void ReaderLimits_BundleFile_EnforcesBlockAndTotalDecompressionCapsWhileDefaultPassesFixtures()
        {
            // Default limits pass real committed LZ4 & LZMA fixtures.
            foreach (var relPath in new[]
            {
                "2019.4/fixture/StandaloneWindows64/lz4/fixture",
                "2022.3/fixture/StandaloneWindows64/lz4/fixture",
                "6000.0/fixture/StandaloneWindows64/lz4/fixture",
                "6000.5/fixture/StandaloneWindows64/lzma/fixture",
            })
            {
                using var reader = new FileReader(UnityFixtureCorpus.File(relPath));
                using var bundle = new BundleFile(reader, AssetReaderLimits.Default);
                Assert.NotEmpty(bundle.fileList);
            }

            // Build a valid 4-block LZ4 UnityFS bundle (4 x 512 bytes = 2048 bytes uncompressed).
            var payload = CreateCompressibleBytes(2048, seed: 41);
            var bundleBytes = BuildUnityFsV6Bundle(
                new[] { ("CAB-limits/payload.bin", payload, 0u) },
                CompressionType.None,
                CompressionType.Lz4,
                splitBlockSize: 512);

            // Succeeds with generous custom limits.
            using (var ms = new MemoryStream(bundleBytes))
            using (var reader = new FileReader("limits_ok.bundle", ms))
            using (var bundle = new BundleFile(reader, new AssetReaderLimits
            {
                MaxBlockDecompressedBytes = 512,
                MaxBundleTotalDecompressedBytes = 2048
            }))
            {
                Assert.Single(bundle.fileList);
                Assert.Equal(2048, bundle.fileList[0].stream.Length);
            }

            // Restrictive per-block limit (256 < 512) rejects with InvalidDataException.
            using (var ms = new MemoryStream(bundleBytes))
            using (var reader = new FileReader("limits_block_fail.bundle", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new BundleFile(reader, new AssetReaderLimits
                {
                    MaxBlockDecompressedBytes = 256,
                    MaxBundleTotalDecompressedBytes = 8192
                }));
                Assert.Contains("exceeds configured limit", ex.Message, StringComparison.OrdinalIgnoreCase);
            }

            // Restrictive total bundle limit (1536 < 2048) rejects even when each block (512) fits MaxBlockDecompressedBytes (1024).
            using (var ms = new MemoryStream(bundleBytes))
            using (var reader = new FileReader("limits_total_fail.bundle", ms))
            {
                var ex = Assert.Throws<InvalidDataException>(() => new BundleFile(reader, new AssetReaderLimits
                {
                    MaxBlockDecompressedBytes = 1024,
                    MaxBundleTotalDecompressedBytes = 1536
                }));
                Assert.Contains("total uncompressed size", ex.Message, StringComparison.OrdinalIgnoreCase);
            }

            // AssetsManager.ReaderLimits propagates to BundleFile and emits AS_DECOMPRESS_LIMIT_EXCEEDED.
            var tempDir = CreateTempDir("bundle_limits_am");
            try
            {
                var bundlePath = Path.Combine(tempDir, "valid_4block.bundle");
                File.WriteAllBytes(bundlePath, bundleBytes);

                using var am = new AssetsManager
                {
                    ReaderLimits = new AssetReaderLimits
                    {
                        MaxBlockDecompressedBytes = 1024,
                        MaxBundleTotalDecompressedBytes = 1536
                    }
                };
                var result = am.LoadFilesWithResult(new[] { bundlePath });
                Assert.Equal(AssetOperationStatus.Failed, result.Status);
                var diag = Assert.Single(result.Diagnostics, d => d.Severity == AssetDiagnosticSeverity.Error);
                Assert.Equal(AssetDiagnosticCode.DecompressLimitExceeded, diag.Code);
                Assert.Equal(AssetOperationStage.Decompression, diag.Stage);
                Assert.Equal(Path.GetFullPath(bundlePath), diag.FilePath, ignoreCase: true);
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ReaderLimits_TypeTreeHelper_EnforcesDepthCollectionAndEmptyStructLimits()
        {
            // 1) Configurable MaxTypeTreeDepth on nested class TypeTree (depth 6).
            var depth6Tree = BuildNestedClassTypeTree(nestingLevels: 6);
            var intPayload = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(intPayload, 12345);
            {
                var sf = CreateSyntheticSerializedFileHolder(intPayload, out var info);
                using var reader = new ObjectReader(sf.reader, sf, info);

                var strictDepth = new AssetReaderLimits { MaxTypeTreeDepth = 3 };
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadType(depth6Tree, reader, strictDepth));
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadTypeString(depth6Tree, reader, strictDepth));
                Assert.False(TypeTreeHelper.TryReadType(depth6Tree, reader, strictDepth, out var parsed, out var err));
                Assert.Null(parsed);
                Assert.NotNull(err);

                var siblings = TypeTreeHelper.GetNextSiblingTable(depth6Tree.m_Nodes);
                reader.Reset();
                int idx = 0;
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.SkipNode(depth6Tree.m_Nodes, siblings, reader, ref idx, strictDepth));

                // Same tree succeeds with sufficient MaxTypeTreeDepth.
                var generousDepth = new AssetReaderLimits { MaxTypeTreeDepth = 16 };
                var dict = TypeTreeHelper.ReadType(depth6Tree, reader, generousDepth);
                Assert.NotNull(dict);
                var dump = TypeTreeHelper.ReadTypeString(depth6Tree, reader, generousDepth);
                Assert.Contains("12345", dump, StringComparison.Ordinal);

                reader.Reset();
                idx = 0;
                TypeTreeHelper.SkipNode(depth6Tree.m_Nodes, siblings, reader, ref idx, generousDepth);
                Assert.Equal(4L, reader.Position - reader.byteStart);
            }

            // Explicit AssetReaderLimits.Default (MaxTypeTreeDepth = 128) allows depth 80 and rejects depth 135.
            {
                var depth80Tree = BuildNestedClassTypeTree(nestingLevels: 80);
                var sf80 = CreateSyntheticSerializedFileHolder(intPayload, out var info80);
                using var reader80 = new ObjectReader(sf80.reader, sf80, info80);
                Assert.NotNull(TypeTreeHelper.ReadType(depth80Tree, reader80, AssetReaderLimits.Default));

                var depth135Tree = BuildNestedClassTypeTree(nestingLevels: 135);
                var sf135 = CreateSyntheticSerializedFileHolder(intPayload, out var info135);
                using var reader135 = new ObjectReader(sf135.reader, sf135, info135);
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadType(depth135Tree, reader135, AssetReaderLimits.Default));
            }

            // 2) Configurable MaxCollectionElements on an 8-element int[] array.
            var arrayTree = BuildIntArrayTypeTree();
            var arrayPayload = new byte[4 + 8 * 4];
            BinaryPrimitives.WriteInt32LittleEndian(arrayPayload.AsSpan(0, 4), 8);
            for (int i = 0; i < 8; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(arrayPayload.AsSpan(4 + i * 4, 4), i + 10);
            }
            {
                var sf = CreateSyntheticSerializedFileHolder(arrayPayload, out var info);
                using var reader = new ObjectReader(sf.reader, sf, info);

                var strictCol = new AssetReaderLimits { MaxCollectionElements = 4 };
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadType(arrayTree, reader, strictCol));
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadTypeString(arrayTree, reader, strictCol));
                var siblings = TypeTreeHelper.GetNextSiblingTable(arrayTree.m_Nodes);
                reader.Reset();
                int idx = 0;
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.SkipNode(arrayTree.m_Nodes, siblings, reader, ref idx, strictCol));

                var allowed = TypeTreeHelper.ReadType(arrayTree, reader, AssetReaderLimits.Default);
                var list = Assert.IsType<List<object>>(allowed["m_Items"]);
                Assert.Equal(8, list.Count);
            }

            // 3) Configurable MaxEmptyStructElements on a 6-element empty-struct array.
            var emptyStructTree = BuildEmptyStructArrayTypeTree();
            var emptyStructPayload = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(emptyStructPayload, 6);
            {
                var sf = CreateSyntheticSerializedFileHolder(emptyStructPayload, out var info);
                using var reader = new ObjectReader(sf.reader, sf, info);

                var strictEmpty = new AssetReaderLimits { MaxEmptyStructElements = 3 };
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadType(emptyStructTree, reader, strictEmpty));
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadTypeString(emptyStructTree, reader, strictEmpty));
                var siblings = TypeTreeHelper.GetNextSiblingTable(emptyStructTree.m_Nodes);
                reader.Reset();
                int idx = 0;
                Assert.Throws<InvalidDataException>(() => TypeTreeHelper.SkipNode(emptyStructTree.m_Nodes, siblings, reader, ref idx, strictEmpty));

                var allowed = TypeTreeHelper.ReadType(emptyStructTree, reader, AssetReaderLimits.Default);
                var list = Assert.IsType<List<object>>(allowed["m_Empty"]);
                Assert.Equal(6, list.Count);
            }
        }

        [Fact]
        public void TypeTreeLargePackedFieldsRespectObjectBoundsAndExplicitLimits()
        {
            const int count = 4097 * 4097;
            var payload = new byte[4 + count * sizeof(short)];
            BinaryPrimitives.WriteInt32LittleEndian(payload, count);
            BinaryPrimitives.WriteInt16LittleEndian(payload.AsSpan(payload.Length - 2), -419);
            var file = CreateSyntheticSerializedFileHolder(payload, out var info);
            using var reader = new ObjectReader(file.reader, file, info);
            var tree = BuildIntArrayTypeTree();
            tree.m_Nodes[^1].m_Type = "SInt16";

            var heights = Assert.IsType<short[]>(TypeTreeHelper.ReadType(tree, reader)["m_Items"]);
            Assert.Equal(count, heights.Length);
            Assert.Equal(-419, heights[^1]);
            Assert.Equal(payload.Length, reader.Position - reader.byteStart);
            int index = 0;
            reader.Reset();
            TypeTreeHelper.SkipNode(tree.m_Nodes, TypeTreeHelper.GetNextSiblingTable(tree.m_Nodes), reader, ref index,
                AssetReaderLimits.Default.With(maxObjectCount: 3));
            Assert.Equal(payload.Length, reader.Position - reader.byteStart);

            var explicitCount = new AssetReaderLimits(maxCollectionElements: AssetReaderLimits.DefaultMaxCollectionElements);
            Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadType(tree, reader, explicitCount));
            var blob = new TypeTree { m_Nodes = new() { new("Root", "Base", 0, false), new("TypelessData", "blob", 1, false) } };
            BinaryPrimitives.WriteInt32LittleEndian(payload, payload.Length - 4);
            var blobFile = CreateSyntheticSerializedFileHolder(payload, out var blobInfo);
            using var blobReader = new ObjectReader(blobFile.reader, blobFile, blobInfo);
            var bytes = Assert.IsType<byte[]>(TypeTreeHelper.ReadType(blob, blobReader)["blob"]);
            Assert.True(payload.AsSpan(4).SequenceEqual(bytes));
            Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadType(blob, blobReader, explicitCount));
            blobInfo.byteSize--;
            using var shorter = new ObjectReader(blobFile.reader, blobFile, blobInfo);
            Assert.Throws<EndOfStreamException>(() => TypeTreeHelper.ReadType(blob, shorter));
        }

        [Fact]
        public void ReaderLimits_AssetsManager_EnforcesMaxObjectCount()
        {
            var tempDir = CreateTempDir("max_object_count");
            try
            {
                var assetsPath = Path.Combine(tempDir, "three_objects.assets");
                var bytes = SyntheticSerializedFile.BuildTextAssets(
                    new[]
                    {
                        (1L, "DocA", "alpha"),
                        (2L, "DocB", "beta"),
                        (3L, "DocC", "gamma"),
                    },
                    out _);
                File.WriteAllBytes(assetsPath, bytes);

                using (var strict = new AssetsManager { ReaderLimits = new AssetReaderLimits { MaxObjectCount = 2 } })
                {
                    using var direct = new FileReader(assetsPath);
                    Assert.Throws<InvalidDataException>(() => new SerializedFile(direct, strict));
                    var result = strict.LoadFilesWithResult(new[] { assetsPath });
                    Assert.Equal(AssetOperationStatus.Failed, result.Status);
                    Assert.Empty(strict.assetsFileList);
                    Assert.Contains(result.Diagnostics, d => d.Code == AssetDiagnosticCode.LimitExceeded);
                }

                using (var strictThrow = new AssetsManager { ReportInputFailures = true, ReaderLimits = new AssetReaderLimits { MaxObjectCount = 2 } })
                {
                    Assert.Throws<InvalidDataException>(() => strictThrow.LoadFiles(assetsPath));
                }

                using (var allowed = new AssetsManager { ReaderLimits = new AssetReaderLimits { MaxObjectCount = 3 } })
                {
                    var result = allowed.LoadFilesWithResult(new[] { assetsPath });
                    Assert.Equal(AssetOperationStatus.Succeeded, result.Status);
                    Assert.Equal(3, allowed.assetsFileList.Sum(f => f.Objects.Count));
                }
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        // =========================================================================
        // 3. Nested Container Safety (Nesting Depth & Cumulative Extracted Volume)
        // =========================================================================

        [Fact]
        public void NestedContainers_ZipInsideZipExceedingDepthLimit_RejectsControlledWithExactDiagnostic()
        {
            var tempDir = CreateTempDir("nested_zip_depth");
            try
            {
                var innerAssets = SyntheticSerializedFile.BuildTextAssets(
                    new[] { (10L, "NestedDoc", "nested-content") },
                    out _);

                // Depth 1: outer.zip -> leaf.assets (must succeed even when MaxContainerNestingDepth = 1)
                var depth1ZipPath = Path.Combine(tempDir, "depth1.zip");
                File.WriteAllBytes(depth1ZipPath, BuildNestedZipBytes(depth: 1, "leaf.assets", innerAssets));

                using (var am = new AssetsManager { ReaderLimits = new AssetReaderLimits { MaxContainerNestingDepth = 1 } })
                {
                    var okResult = am.LoadFilesWithResult(new[] { depth1ZipPath });
                    Assert.Equal(AssetOperationStatus.Succeeded, okResult.Status);
                    var doc = Assert.Single(am.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>());
                    Assert.Equal("NestedDoc", doc.m_Name);
                }

                // Depth 2 (ZIP-in-ZIP) with MaxContainerNestingDepth = 1 -> rejected with AS_NESTING_DEPTH_EXCEEDED
                var depth2ZipPath = Path.Combine(tempDir, "depth2.zip");
                File.WriteAllBytes(depth2ZipPath, BuildNestedZipBytes(depth: 2, "leaf.assets", innerAssets));

                using (var am = new AssetsManager { ReaderLimits = new AssetReaderLimits { MaxContainerNestingDepth = 1 } })
                {
                    var result = am.LoadFilesWithResult(new[] { depth2ZipPath });
                    Assert.Equal(AssetOperationStatus.Failed, result.Status);
                    Assert.Empty(am.assetsFileList);
                    var diag = Assert.Single(result.Diagnostics, d => d.Code == AssetDiagnosticCode.NestingDepthExceeded);
                    Assert.Equal(AssetOperationStage.Read, diag.Stage);
                    Assert.Equal(AssetDiagnosticSeverity.Error, diag.Severity);
                }

                // Same depth-2 ZIP with ReportInputFailures = true throws InvalidDataException cleanly.
                using (var am = new AssetsManager
                {
                    ReportInputFailures = true,
                    ReaderLimits = new AssetReaderLimits { MaxContainerNestingDepth = 1 }
                })
                {
                    Assert.Throws<InvalidDataException>(() => am.LoadFiles(depth2ZipPath));
                    Assert.Contains(am.Diagnostics, d => d.Code == AssetDiagnosticCode.NestingDepthExceeded);
                }

                // Depth 4 succeeds under default limit (4), while depth 6 rejects under default limit (4).
                var depth4ZipPath = Path.Combine(tempDir, "depth4.zip");
                File.WriteAllBytes(depth4ZipPath, BuildNestedZipBytes(depth: 4, "leaf4.assets", innerAssets));

                using (var am = new AssetsManager())
                {
                    var result = am.LoadFilesWithResult(new[] { depth4ZipPath });
                    Assert.Equal(AssetOperationStatus.Succeeded, result.Status);
                    Assert.Single(am.assetsFileList);
                }

                var depth6ZipPath = Path.Combine(tempDir, "depth6.zip");
                File.WriteAllBytes(depth6ZipPath, BuildNestedZipBytes(depth: 6, "leaf6.assets", innerAssets));

                using (var am = new AssetsManager())
                {
                    var result = am.LoadFilesWithResult(new[] { depth6ZipPath });
                    Assert.Equal(AssetOperationStatus.Failed, result.Status);
                    Assert.Empty(am.assetsFileList);
                    Assert.Contains(result.Diagnostics, d => d.Code == AssetDiagnosticCode.NestingDepthExceeded);
                }

                // Sibling valid .assets in outer ZIP survives alongside a depth-exceeding nested ZIP -> Partial.
                var mixedZipPath = Path.Combine(tempDir, "mixed_sibling.zip");
                var innerZip = BuildNestedZipBytes(depth: 1, "too_deep.assets", innerAssets);
                File.WriteAllBytes(mixedZipPath, BuildZipWithEntries(
                    ("healthy.assets", innerAssets, CompressionLevel.Optimal),
                    ("nested.zip", innerZip, CompressionLevel.Optimal)));

                using (var am = new AssetsManager { ReaderLimits = new AssetReaderLimits { MaxContainerNestingDepth = 1 } })
                {
                    var result = am.LoadFilesWithResult(new[] { mixedZipPath });
                    Assert.Equal(AssetOperationStatus.Partial, result.Status);
                    Assert.Equal(1, result.Value);
                    Assert.Single(am.assetsFileList);
                    Assert.Contains(result.Diagnostics, d => d.Code == AssetDiagnosticCode.NestingDepthExceeded);
                }
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void NestedContainers_ZipAndBundleVolumeBombs_RejectBeforeOomWithExactDiagnostic()
        {
            var tempDir = CreateTempDir("nested_volume_cap");
            try
            {
                // 1) Deflate zip-in-zip bomb: 2 MiB of zeros compresses to ~2 KiB inside nested ZIP.
                var highlyCompressiblePayload = new byte[2 * 1024 * 1024];
                var innerBombZip = BuildZipWithEntries(("zeros.bin", highlyCompressiblePayload, CompressionLevel.SmallestSize));
                var outerBombZip = BuildZipWithEntries(("inner_bomb.zip", innerBombZip, CompressionLevel.SmallestSize));
                var bombZipPath = Path.Combine(tempDir, "zip_volume_bomb.zip");
                File.WriteAllBytes(bombZipPath, outerBombZip);
                Assert.True(outerBombZip.Length < 16 * 1024, $"Expected compact bomb zip, got {outerBombZip.Length} bytes.");

                long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                using (var am = new AssetsManager
                {
                    ReaderLimits = new AssetReaderLimits
                    {
                        MaxContainerNestingDepth = 4,
                        MaxNestedContainerExtractedBytes = 64 * 1024
                    }
                })
                {
                    var result = am.LoadFilesWithResult(new[] { bombZipPath });
                    Assert.Equal(AssetOperationStatus.Failed, result.Status);
                    Assert.Empty(am.assetsFileList);
                    var diag = Assert.Single(result.Diagnostics, d => d.Code == AssetDiagnosticCode.NestedVolumeExceeded);
                    Assert.Equal(AssetOperationStage.Decompression, diag.Stage);
                }
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(allocDelta < 4L * 1024 * 1024, $"Zip volume bomb allocated {allocDelta:N0} bytes.");

                // 2) Nested compressed UnityFS bundle inside ZIP whose decompressed blocks exceed MaxNestedContainerExtractedBytes.
                var bundlePayload = new byte[512 * 1024]; // Highly compressible LZ4 bundle payload
                var nestedBundleBytes = BuildUnityFsV6Bundle(
                    new[] { ("CAB-nested-bomb/big.bin", bundlePayload, 0u) },
                    CompressionType.Lz4,
                    CompressionType.Lz4,
                    splitBlockSize: 64 * 1024);
                var zipWithBundlePath = Path.Combine(tempDir, "zip_with_large_bundle.zip");
                File.WriteAllBytes(zipWithBundlePath, BuildZipWithEntries(("nested.bundle", nestedBundleBytes, CompressionLevel.SmallestSize)));

                allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                using (var am = new AssetsManager
                {
                    ReaderLimits = new AssetReaderLimits
                    {
                        MaxContainerNestingDepth = 4,
                        MaxNestedContainerExtractedBytes = 32 * 1024
                    }
                })
                {
                    var result = am.LoadFilesWithResult(new[] { zipWithBundlePath });
                    Assert.Equal(AssetOperationStatus.Failed, result.Status);
                    Assert.Empty(am.assetsFileList);
                    Assert.Contains(result.Diagnostics, d => d.Code == AssetDiagnosticCode.NestedVolumeExceeded);
                }
                allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(allocDelta < 4L * 1024 * 1024, $"Nested bundle volume bomb allocated {allocDelta:N0} bytes.");

                // 3) Nested bundle inside bundle (depth 2) rejected when MaxContainerNestingDepth = 1.
                var innerAssets = SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "Deep", "ok") }, out _);
                var innerBundle = BuildUnityFsV6Bundle(
                    new[] { ("CAB-inner/inner.assets", innerAssets, 4u) },
                    CompressionType.None,
                    CompressionType.None,
                    splitBlockSize: 64 * 1024);
                var outerBundle = BuildUnityFsV6Bundle(
                    new[] { ("CAB-outer/inner.bundle", innerBundle, 0u) },
                    CompressionType.None,
                    CompressionType.None,
                    splitBlockSize: 64 * 1024);
                var bundleInBundlePath = Path.Combine(tempDir, "bundle_in_bundle.bundle");
                File.WriteAllBytes(bundleInBundlePath, outerBundle);

                using (var am = new AssetsManager
                {
                    ReportInputFailures = true,
                    ReaderLimits = new AssetReaderLimits { MaxContainerNestingDepth = 1 }
                })
                {
                    Assert.Throws<InvalidDataException>(() => am.LoadFiles(bundleInBundlePath));
                    Assert.Contains(am.Diagnostics, d => d.Code == AssetDiagnosticCode.NestingDepthExceeded);
                }
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        // =========================================================================
        // 4. Lifecycle Stress (25-Cycle Open/Close/Switch), Cancellation & Generation Guard
        // =========================================================================

        [Fact]
        public void Lifecycle_25CycleRapidOpenCloseAndProjectSwitch_ReleasesHandlesImmediatelyWithZeroLeakage()
        {
            var fixtureSources = new (string Label, string RelativePath, string ExpectedMajorPrefix, bool IsDirectory)[]
            {
                ("2019.4-bundle", "2019.4/fixture/StandaloneWindows64/lz4/fixture", "2019.4.", false),
                ("2022.3-bundle", "2022.3/fixture/StandaloneWindows64/lz4/fixture", "2022.3.", false),
                ("6000.0-bundle", "6000.0/fixture/StandaloneWindows64/lz4/fixture", "6000.0.", false),
                ("6000.5-bundle", "6000.5/fixture/StandaloneWindows64/lz4/fixture", "6000.5.", false),
                ("2022.3-player", "2022.3/player-mono", "2022.3.", true),
            };

            // Warm up runtime caches before measuring baseline managed memory.
            var warmupDir = CreateTempDir("lifecycle_warmup");
            try
            {
                var warmCopy = Path.Combine(warmupDir, "warm.bundle");
                File.Copy(UnityFixtureCorpus.File(fixtureSources[0].RelativePath), warmCopy);
                using (var warm = new AssetsManager())
                {
                    Assert.Equal(AssetOperationStatus.Succeeded, warm.LoadFilesWithResult(new[] { warmCopy }).Status);
                }
                Directory.Delete(warmupDir, recursive: true);
            }
            catch
            {
                TryDeleteDirectory(warmupDir);
                throw;
            }

            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            long baselineMemoryBytes = GC.GetTotalMemory(forceFullCollection: true);

            // Reuse one AssetsManager across half the cycles (Clear/switch) and fresh disposed managers on alternating cycles.
            using var reusableManager = new AssetsManager();
            var previousCyclePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int cycle = 0; cycle < 25; cycle++)
            {
                var spec = fixtureSources[cycle % fixtureSources.Length];
                var cycleDir = CreateTempDir($"cycle_{cycle:D2}_{spec.Label}");
                bool useReusable = (cycle & 1) == 0;
                AssetsManager? transientManager = null;

                try
                {
                    var manager = useReusable ? reusableManager : (transientManager = new AssetsManager());
                    AssetOperationResult<int> result;

                    if (spec.IsDirectory)
                    {
                        var srcDir = Path.Combine(UnityFixtureCorpus.Root, spec.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                        foreach (var srcFile in Directory.GetFiles(srcDir))
                        {
                            File.Copy(srcFile, Path.Combine(cycleDir, Path.GetFileName(srcFile)));
                        }
                        result = manager.LoadFolderWithResult(cycleDir);
                    }
                    else
                    {
                        var destFile = Path.Combine(cycleDir, $"fixture_cycle_{cycle:D2}.bundle");
                        File.Copy(UnityFixtureCorpus.File(spec.RelativePath), destFile);
                        result = manager.LoadFilesWithResult(new[] { destFile });
                    }

                    Assert.Equal(AssetOperationStatus.Succeeded, result.Status);
                    Assert.True(result.Value >= 1);
                    Assert.NotEmpty(manager.assetsFileList);

                    // Verify expected Unity generation loaded and ZERO assets leaked from any prior cycle!
                    foreach (var sf in manager.assetsFileList)
                    {
                        Assert.StartsWith(spec.ExpectedMajorPrefix, sf.unityVersion, StringComparison.Ordinal);
                        var origin = sf.originalPath ?? sf.fullName;
                        Assert.StartsWith(cycleDir, Path.GetFullPath(origin), StringComparison.OrdinalIgnoreCase);
                        Assert.DoesNotContain(origin, previousCyclePaths);
                    }

                    // Exercise real object/resource reads (including Texture2D streaming .resS reads when present).
                    var allObjects = manager.assetsFileList.SelectMany(f => f.Objects).ToList();
                    Assert.NotEmpty(allObjects);
                    foreach (var tex in allObjects.OfType<Texture2D>().Take(2))
                    {
                        _ = tex.image_data.GetData();
                    }

                    previousCyclePaths.Add(cycleDir);

                    if (useReusable)
                    {
                        manager.Clear();
                        Assert.Empty(manager.assetsFileList);
                        Assert.Empty(manager.Diagnostics);
                    }
                    else
                    {
                        transientManager!.Dispose();
                        transientManager = null;
                    }

                    // Immediately delete temp directory WITHOUT GC or retry: proves zero leaked Windows file handles!
                    Directory.Delete(cycleDir, recursive: true);
                    Assert.False(Directory.Exists(cycleDir));
                }
                finally
                {
                    transientManager?.Dispose();
                    if (Directory.Exists(cycleDir))
                    {
                        TryDeleteDirectory(cycleDir);
                    }
                }
            }

            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            long finalMemoryBytes = GC.GetTotalMemory(forceFullCollection: true);
            long memoryGrowthBytes = finalMemoryBytes - baselineMemoryBytes;

            Assert.True(
                memoryGrowthBytes < 64L * 1024 * 1024,
                $"25-cycle open/close stress grew managed heap by {memoryGrowthBytes / (1024.0 * 1024.0):F2} MiB (baseline {baselineMemoryBytes / (1024.0 * 1024.0):F2} MiB -> final {finalMemoryBytes / (1024.0 * 1024.0):F2} MiB).");
        }

        [Fact]
        public async Task Cancellation_PreCanceledAndMidOperation_RollsBackStateAndReleasesHandlesCleanly()
        {
            var tempDir = CreateTempDir("cancellation_lifecycle");
            try
            {
                var fixtureSrc = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
                var singleBundlePath = Path.Combine(tempDir, "single.bundle");
                File.Copy(fixtureSrc, singleBundlePath);

                // 1) Pre-canceled LoadFilesWithResult, LoadFolderWithResult, LoadFiles(ct), and LoadFolder(ct).
                using (var preCanceledCts = new CancellationTokenSource())
                {
                    preCanceledCts.Cancel();

                    using var am = new AssetsManager();
                    var filesResult = am.LoadFilesWithResult(new[] { singleBundlePath }, preCanceledCts.Token);
                    Assert.Equal(AssetOperationStatus.Canceled, filesResult.Status);
                    Assert.Empty(am.assetsFileList);
                    Assert.Contains(filesResult.Diagnostics, d => d.Code == AssetDiagnosticCode.OperationCanceled);

                    var folderResult = am.LoadFolderWithResult(tempDir, preCanceledCts.Token);
                    Assert.Equal(AssetOperationStatus.Canceled, folderResult.Status);
                    Assert.Empty(am.assetsFileList);
                    Assert.Contains(folderResult.Diagnostics, d => d.Code == AssetDiagnosticCode.OperationCanceled);

                    Assert.Throws<OperationCanceledException>(() => am.LoadFiles(new[] { singleBundlePath }, preCanceledCts.Token));
                    Assert.Throws<OperationCanceledException>(() => am.LoadFolder(tempDir, preCanceledCts.Token));
                    Assert.Empty(am.assetsFileList);
                }

                // 2) Deterministic mid-operation cancellation during LoadFilesWithResultAsync via external cascade hook.
                var chainDir = Path.Combine(tempDir, "cancel_chain");
                Directory.CreateDirectory(chainDir);
                var part0 = Path.Combine(chainDir, "part0.assets");
                var part1 = Path.Combine(chainDir, "part1.assets");
                var part2 = Path.Combine(chainDir, "part2.assets");
                File.WriteAllBytes(part0, BuildSerializedFileWithExternals("2022.3.40f1", "part1.assets"));
                File.WriteAllBytes(part1, BuildSerializedFileWithExternals("2022.3.40f1", "part2.assets"));
                File.WriteAllBytes(part2, BuildSerializedFileWithExternals("2022.3.40f1"));

                using (var midCts = new CancellationTokenSource())
                using (var am = new AssetsManager
                {
                    AutoLoadExternalDependencies = true,
                    ExternalCascadePromptThreshold = 1,
                    ConfirmExternalCascadeCallback = (_, _) =>
                    {
                        // Fires after part0 and part1 are already opened in the active context!
                        midCts.Cancel();
                        return true;
                    }
                })
                {
                    var midResult = await am.LoadFilesWithResultAsync(new[] { part0 }, midCts.Token);
                    Assert.Equal(AssetOperationStatus.Canceled, midResult.Status);
                    Assert.Equal(0, midResult.Value);
                    Assert.Contains(midResult.Diagnostics, d => d.Code == AssetDiagnosticCode.OperationCanceled);
                    // Clean rollback: partial files opened before cancellation must be closed & removed.
                    Assert.Empty(am.assetsFileList);
                }
                Directory.Delete(chainDir, recursive: true);
                Assert.False(Directory.Exists(chainDir));

                // 3) Mid-operation cancellation during LoadFolderWithResultAsync over multiple LZMA bundles.
                var lzmaFolder = Path.Combine(tempDir, "lzma_folder");
                Directory.CreateDirectory(lzmaFolder);
                var lzmaSrc = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lzma/fixture");
                for (int i = 0; i < 24; i++)
                {
                    File.Copy(lzmaSrc, Path.Combine(lzmaFolder, $"bundle_{i:D2}.bundle"));
                }

                using (var folderCts = new CancellationTokenSource())
                using (var am = new AssetsManager())
                {
                    var loadTask = am.LoadFolderWithResultAsync(lzmaFolder, folderCts.Token);
                    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                    while (!loadTask.IsCompleted && DateTime.UtcNow < deadline)
                    {
                        int count;
                        lock (am.loadLock)
                        {
                            count = am.assetsFileList.Count;
                        }
                        if (count > 0)
                        {
                            folderCts.Cancel();
                            break;
                        }
                        await Task.Delay(1);
                    }
                    if (!folderCts.IsCancellationRequested)
                    {
                        folderCts.Cancel();
                    }

                    var folderResult = await loadTask.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(AssetOperationStatus.Canceled, folderResult.Status);
                    Assert.Equal(0, folderResult.Value);
                    Assert.Empty(am.assetsFileList);
                    Assert.Contains(folderResult.Diagnostics, d => d.Code == AssetDiagnosticCode.OperationCanceled);
                }

                // Immediately delete folder without waiting for GC: verifies zero leaked handles from mid-flight cancel.
                Directory.Delete(lzmaFolder, recursive: true);
                Assert.False(Directory.Exists(lzmaFolder));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public async Task Concurrency_StaleOperationSupersededByProjectSwitch_CannotOverwriteActiveSession()
        {
            var tempDir = CreateTempDir("stale_generation_guard");
            try
            {
                var projectADir = Path.Combine(tempDir, "project_a");
                var projectBDir = Path.Combine(tempDir, "project_b");
                Directory.CreateDirectory(projectADir);
                Directory.CreateDirectory(projectBDir);

                var aPart0 = Path.Combine(projectADir, "a_part0.assets");
                var aPart1 = Path.Combine(projectADir, "a_part1.assets");
                var aPart2 = Path.Combine(projectADir, "a_part2.assets");
                File.WriteAllBytes(aPart0, BuildSerializedFileWithExternals("2019.4.40f1", "a_part1.assets"));
                File.WriteAllBytes(aPart1, BuildSerializedFileWithExternals("2019.4.40f1", "a_part2.assets"));
                File.WriteAllBytes(aPart2, BuildSerializedFileWithExternals("2019.4.40f1"));

                var bBundlePath = Path.Combine(projectBDir, "project_b_6000.bundle");
                File.Copy(UnityFixtureCorpus.File("6000.0/fixture/StandaloneWindows64/lz4/fixture"), bBundlePath);

                // 1) Direct AssetsManager generation guard: slow Project A load paused mid-flight,
                //    superseded by Clear() + Project B load; resuming Project A must cancel and never contaminate Project B.
                var projectAPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseProjectA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                using (var am = new AssetsManager
                {
                    AutoLoadExternalDependencies = true,
                    ExternalCascadePromptThreshold = 1,
                    ConfirmExternalCascadeCallback = (_, _) =>
                    {
                        projectAPaused.TrySetResult(true);
                        releaseProjectA.Task.GetAwaiter().GetResult();
                        return true;
                    }
                })
                {
                    long genBeforeA = am.SessionGeneration;
                    var staleLoadTask = am.LoadFilesWithResultAsync(new[] { aPart0 });
                    await projectAPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

                    // Project switch: Clear() advances SessionGeneration and opens Project B.
                    am.Clear();
                    Assert.True(am.SessionGeneration > genBeforeA);

                    var activeBResult = await am.LoadFilesWithResultAsync(new[] { bBundlePath });
                    Assert.Equal(AssetOperationStatus.Succeeded, activeBResult.Status);
                    Assert.Equal(1, activeBResult.Value);

                    // Now release the slower/stale Project A worker so it runs to completion.
                    releaseProjectA.TrySetResult(true);
                    var staleAResult = await staleLoadTask.WaitAsync(TimeSpan.FromSeconds(5));

                    Assert.Equal(AssetOperationStatus.Canceled, staleAResult.Status);
                    Assert.Equal(0, staleAResult.Value);
                    Assert.Contains(staleAResult.Diagnostics, d => d.Code == AssetDiagnosticCode.OperationCanceled);

                    // Active session must contain ONLY Project B (6000.0), with zero contamination from Project A!
                    var activeFile = Assert.Single(am.assetsFileList);
                    Assert.StartsWith("6000.0.", activeFile.unityVersion, StringComparison.Ordinal);
                    Assert.Equal(Path.GetFullPath(bBundlePath), Path.GetFullPath(activeFile.originalPath ?? activeFile.fullName), ignoreCase: true);

                    // Project A handles were released cleanly, so projectADir can be deleted immediately while Project B remains active!
                    Directory.Delete(projectADir, recursive: true);
                    Assert.False(Directory.Exists(projectADir));
                    Assert.NotEmpty(activeFile.Objects);
                }

                // 2) ProjectSessionCoordinatorService wrapping real AssetsManager loads across rapid project switch.
                var coordADir = Path.Combine(tempDir, "coord_a");
                Directory.CreateDirectory(coordADir);
                var coordABundle = Path.Combine(coordADir, "coord_a.bundle");
                File.Copy(UnityFixtureCorpus.File("2019.4/fixture/StandaloneWindows64/lz4/fixture"), coordABundle);

                using (var coordinator = new ProjectSessionCoordinatorService())
                {
                    var slowEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    AssetsManager? slowManager = null;
                    AssetsManager? activeManager = null;

                    var slowTask = coordinator.RunSessionLoadAsync(
                        "project-a-2019",
                        async activation =>
                        {
                            slowManager = activation.Resources.Track(new AssetsManager());
                            slowEntered.TrySetResult(true);
                            await Task.Delay(TimeSpan.FromSeconds(10), activation.CancellationToken).ConfigureAwait(false);
                            var res = await slowManager.LoadFilesWithResultAsync(new[] { coordABundle }, activation.CancellationToken).ConfigureAwait(false);
                            return res.Value;
                        });

                    await slowEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                    var fastOutcome = await coordinator.RunSessionLoadAsync(
                        "project-b-6000",
                        async activation =>
                        {
                            activeManager = activation.Resources.Track(new AssetsManager());
                            var res = await activeManager.LoadFilesWithResultAsync(new[] { bBundlePath }, activation.CancellationToken).ConfigureAwait(false);
                            Assert.Equal(AssetOperationStatus.Succeeded, res.Status);
                            return res.Value;
                        });

                    var slowOutcome = await slowTask.WaitAsync(TimeSpan.FromSeconds(5));

                    Assert.Equal(ExportOutcomeStatus.Cancelled, slowOutcome.Status);
                    Assert.Equal(ExportOutcomeStatus.Completed, fastOutcome.Status);
                    Assert.Equal("project-b-6000", coordinator.ActiveProjectKey);
                    Assert.NotNull(slowManager);
                    Assert.Empty(slowManager!.assetsFileList);
                    Assert.NotNull(activeManager);
                    var activeSf = Assert.Single(activeManager!.assetsFileList);
                    Assert.StartsWith("6000.0.", activeSf.unityVersion, StringComparison.Ordinal);
                }

                // Coordinator disposal releases activeManager so projectBDir deletes immediately.
                Directory.Delete(projectBDir, recursive: true);
                Directory.Delete(coordADir, recursive: true);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // =========================================================================
        // Synthetic Fixture & Container Helpers
        // =========================================================================

        private static byte[] BuildNestedZipBytes(int depth, string leafName, byte[] leafPayload)
        {
            byte[] current = leafPayload;
            string currentName = leafName;
            for (int level = depth; level >= 1; level--)
            {
                current = BuildZipWithEntries((currentName, current, CompressionLevel.Optimal));
                currentName = $"level_{level}.zip";
            }
            return current;
        }

        private static byte[] BuildZipWithEntries(params (string Name, byte[] Payload, CompressionLevel Level)[] entries)
        {
            using var ms = new MemoryStream();
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (name, payload, level) in entries)
                {
                    var entry = archive.CreateEntry(name, level);
                    using var es = entry.Open();
                    es.Write(payload, 0, payload.Length);
                }
            }
            return ms.ToArray();
        }

        private static byte[] BuildUnityArchiveHeader(string unityRevision)
        {
            using var ms = new MemoryStream();
            WriteNullTerminatedAscii(ms, "UnityArchive");
            WriteUInt32BE(ms, 99u);
            WriteNullTerminatedAscii(ms, "5.x.x");
            WriteNullTerminatedAscii(ms, unityRevision);
            ms.Write(new byte[32]);
            return ms.ToArray();
        }

        private static byte[] CreateCompressibleBytes(int length, int seed)
        {
            var data = new byte[length];
            var pattern = new byte[32];
            for (int i = 0; i < pattern.Length; i++)
            {
                pattern[i] = (byte)((seed * 31 + i * 17) & 0xFF);
            }
            for (int i = 0; i < length; i++)
            {
                data[i] = pattern[i % pattern.Length];
            }
            return data;
        }

        private static byte[] BuildUnityFsV6Bundle(
            (string Path, byte[] Payload, uint Flags)[] nodes,
            CompressionType headerCompression,
            CompressionType blockCompression,
            int splitBlockSize)
        {
            using var rawStream = new MemoryStream();
            var dirNodes = new (long Offset, long Size, uint Flags, string Path)[nodes.Length];
            for (int i = 0; i < nodes.Length; i++)
            {
                long offset = rawStream.Position;
                rawStream.Write(nodes[i].Payload);
                dirNodes[i] = (offset, nodes[i].Payload.Length, nodes[i].Flags, nodes[i].Path);
            }

            var rawBytes = rawStream.ToArray();
            var blocks = new List<(uint UncompressedSize, uint CompressedSize, StorageBlockFlags Flags)>();
            using var compressedBlocksStream = new MemoryStream();

            int cursor = 0;
            while (cursor < rawBytes.Length)
            {
                int chunkLen = Math.Min(splitBlockSize, rawBytes.Length - cursor);
                if (blockCompression == CompressionType.None)
                {
                    compressedBlocksStream.Write(rawBytes, cursor, chunkLen);
                    blocks.Add(((uint)chunkLen, (uint)chunkLen, (StorageBlockFlags)CompressionType.None));
                }
                else
                {
                    var maxOut = LZ4Codec.MaximumOutputSize(chunkLen);
                    var compBuf = new byte[maxOut];
                    var level = blockCompression == CompressionType.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
                    int compLen = LZ4Codec.Encode(rawBytes, cursor, chunkLen, compBuf, 0, maxOut, level);
                    compressedBlocksStream.Write(compBuf, 0, compLen);
                    blocks.Add(((uint)chunkLen, (uint)compLen, (StorageBlockFlags)blockCompression));
                }
                cursor += chunkLen;
            }

            byte[] uncompressedBlocksInfo;
            using (var biMs = new MemoryStream())
            {
                biMs.Write(new byte[16]); // hash
                WriteInt32BE(biMs, blocks.Count);
                foreach (var b in blocks)
                {
                    WriteUInt32BE(biMs, b.UncompressedSize);
                    WriteUInt32BE(biMs, b.CompressedSize);
                    WriteUInt16BE(biMs, (ushort)b.Flags);
                }
                WriteInt32BE(biMs, dirNodes.Length);
                foreach (var n in dirNodes)
                {
                    WriteInt64BE(biMs, n.Offset);
                    WriteInt64BE(biMs, n.Size);
                    WriteUInt32BE(biMs, n.Flags);
                    WriteNullTerminatedUtf8(biMs, n.Path);
                }
                uncompressedBlocksInfo = biMs.ToArray();
            }

            byte[] blocksInfoPayload;
            if (headerCompression == CompressionType.None)
            {
                blocksInfoPayload = uncompressedBlocksInfo;
            }
            else
            {
                var maxOut = LZ4Codec.MaximumOutputSize(uncompressedBlocksInfo.Length);
                var compBuf = new byte[maxOut];
                int compLen = LZ4Codec.Encode(uncompressedBlocksInfo, 0, uncompressedBlocksInfo.Length, compBuf, 0, maxOut, LZ4Level.L00_FAST);
                blocksInfoPayload = compBuf.AsSpan(0, compLen).ToArray();
            }

            using var outMs = new MemoryStream();
            WriteNullTerminatedAscii(outMs, "UnityFS");
            WriteUInt32BE(outMs, 6u);
            WriteNullTerminatedAscii(outMs, "5.x.x");
            WriteNullTerminatedAscii(outMs, "2022.3.20f1");
            long sizePos = outMs.Position;
            WriteInt64BE(outMs, 0L);
            WriteUInt32BE(outMs, (uint)blocksInfoPayload.Length);
            WriteUInt32BE(outMs, (uint)uncompressedBlocksInfo.Length);
            WriteUInt32BE(outMs, (uint)(ArchiveFlags.BlocksAndDirectoryInfoCombined | (ArchiveFlags)headerCompression));
            outMs.Write(blocksInfoPayload);
            outMs.Write(compressedBlocksStream.ToArray());

            var finalBytes = outMs.ToArray();
            BinaryPrimitives.WriteInt64BigEndian(finalBytes.AsSpan((int)sizePos, 8), finalBytes.Length);
            return finalBytes;
        }

        private static byte[] BuildFormat22HealthyAndCorruptObjectFile(
            long healthyPathId,
            string healthyName,
            string healthyScript,
            long corruptPathId)
        {
            byte[] healthyBlob;
            using (var blobMs = new MemoryStream())
            {
                WriteAlignedStringLE(blobMs, healthyName);
                WriteAlignedStringLE(blobMs, healthyScript);
                healthyBlob = blobMs.ToArray();
            }

            byte[] metadata;
            using (var meta = new MemoryStream())
            using (var bw = new BinaryWriter(meta, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(Encoding.UTF8.GetBytes("2022.3.20f1"));
                bw.Write((byte)0);
                bw.Write((int)BuildTarget.StandaloneWindows64);
                bw.Write(false); // m_EnableTypeTree
                bw.Write(1);     // typeCount
                bw.Write((int)ClassIDType.TextAsset);
                bw.Write(false); // m_IsStrippedType
                bw.Write((short)-1); // m_ScriptTypeIndex
                bw.Write(new byte[16]); // m_OldTypeHash

                bw.Write(2); // objectCount
                Align4(meta);

                // Object 0: healthy
                bw.Write(healthyPathId);
                bw.Write(0L);
                bw.Write((uint)healthyBlob.Length);
                bw.Write(0);

                // Object 1: out-of-bounds byteSize past EOF
                bw.Write(corruptPathId);
                bw.Write((long)healthyBlob.Length);
                bw.Write(4096u);
                bw.Write(0);

                bw.Write(0); // scriptCount
                bw.Write(0); // externalsCount
                bw.Write(0); // refTypesCount
                bw.Write((byte)0); // userInformation
                bw.Flush();
                metadata = meta.ToArray();
            }

            const int headerSize = 48;
            long dataOffset = (headerSize + metadata.Length + 15) & ~15L;
            long totalSize = dataOffset + healthyBlob.Length;
            var full = new byte[totalSize];
            BinaryPrimitives.WriteUInt32BigEndian(full.AsSpan(8, 4), (uint)SerializedFileFormatVersion.LargeFilesSupport);
            BinaryPrimitives.WriteUInt32BigEndian(full.AsSpan(20, 4), (uint)metadata.Length);
            BinaryPrimitives.WriteInt64BigEndian(full.AsSpan(24, 8), totalSize);
            BinaryPrimitives.WriteInt64BigEndian(full.AsSpan(32, 8), dataOffset);
            full[16] = 0; // little endian
            Buffer.BlockCopy(metadata, 0, full, headerSize, metadata.Length);
            Buffer.BlockCopy(healthyBlob, 0, full, (int)dataOffset, healthyBlob.Length);
            return full;
        }

        private static byte[] BuildSerializedFileWithExternals(string unityVersion, params string[] externalFileNames)
        {
            byte[] metadata;
            using (var metaMs = new MemoryStream())
            using (var metaBw = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
            {
                metaBw.Write(Encoding.UTF8.GetBytes(unityVersion));
                metaBw.Write((byte)0);
                metaBw.Write((int)BuildTarget.StandaloneWindows64);
                metaBw.Write(false);
                metaBw.Write(0);
                metaBw.Write(0);
                metaBw.Write(0);
                metaBw.Write(externalFileNames.Length);
                foreach (var ext in externalFileNames)
                {
                    metaBw.Write((byte)0);
                    metaBw.Write(new byte[16]);
                    metaBw.Write(0);
                    metaBw.Write(Encoding.UTF8.GetBytes(ext));
                    metaBw.Write((byte)0);
                }
                metaBw.Write((byte)0);
                metaBw.Flush();
                metadata = metaMs.ToArray();
            }

            const int headerSize = 20;
            uint totalSize = (uint)(headerSize + metadata.Length);
            var fullBytes = new byte[totalSize];
            BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(0, 4), (uint)metadata.Length);
            BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(4, 4), totalSize);
            BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(8, 4), (uint)SerializedFileFormatVersion.RefactorTypeData);
            BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(12, 4), totalSize);
            fullBytes[16] = 0;
            Buffer.BlockCopy(metadata, 0, fullBytes, headerSize, metadata.Length);
            return fullBytes;
        }

        private static SerializedFile CreateSyntheticSerializedFileHolder(byte[] payload, out ObjectInfo objectInfo)
        {
            byte[] metadata;
            using (var meta = new MemoryStream())
            using (var bw = new BinaryWriter(meta, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(Encoding.UTF8.GetBytes("2022.3.20f1"));
                bw.Write((byte)0);
                bw.Write((int)BuildTarget.StandaloneWindows64);
                bw.Write(false);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write((byte)0);
                bw.Flush();
                metadata = meta.ToArray();
            }

            const int headerSize = 48;
            long dataOffset = (headerSize + metadata.Length + 15) & ~15L;
            long totalSize = dataOffset + payload.Length;
            var full = new byte[totalSize];
            BinaryPrimitives.WriteUInt32BigEndian(full.AsSpan(8, 4), (uint)SerializedFileFormatVersion.LargeFilesSupport);
            BinaryPrimitives.WriteUInt32BigEndian(full.AsSpan(20, 4), (uint)metadata.Length);
            BinaryPrimitives.WriteInt64BigEndian(full.AsSpan(24, 8), totalSize);
            BinaryPrimitives.WriteInt64BigEndian(full.AsSpan(32, 8), dataOffset);
            full[16] = 0;
            Buffer.BlockCopy(metadata, 0, full, headerSize, metadata.Length);
            Buffer.BlockCopy(payload, 0, full, (int)dataOffset, payload.Length);

            var ms = new MemoryStream(full, writable: false);
            var fr = new FileReader("synthetic_tt.assets", ms);
            var sf = new SerializedFile(fr, new AssetsManager());
            objectInfo = new ObjectInfo
            {
                m_PathID = 1,
                byteStart = dataOffset,
                byteSize = (uint)payload.Length,
                classID = (int)ClassIDType.MonoBehaviour
            };
            return sf;
        }

        private static TypeTree BuildNestedClassTypeTree(int nestingLevels)
        {
            var nodes = new List<TypeTreeNode>(nestingLevels + 2);
            for (int level = 0; level <= nestingLevels; level++)
            {
                nodes.Add(new TypeTreeNode($"Nested_{level}", level == 0 ? "Base" : $"child_{level}", level, align: false));
            }
            nodes.Add(new TypeTreeNode("int", "m_Leaf", nestingLevels + 1, align: false));
            return new TypeTree { m_Nodes = nodes };
        }

        private static TypeTree BuildIntArrayTypeTree()
        {
            return new TypeTree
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
        }

        private static TypeTree BuildEmptyStructArrayTypeTree()
        {
            return new TypeTree
            {
                m_Nodes = new List<TypeTreeNode>
                {
                    new TypeTreeNode("Root", "Base", 0, false),
                    new TypeTreeNode("vector", "m_Empty", 1, false),
                    new TypeTreeNode("Array", "Array", 2, false),
                    new TypeTreeNode("int", "size", 3, false),
                    new TypeTreeNode("EmptyStruct", "data", 3, false),
                }
            };
        }

        private static void WriteAlignedStringLE(Stream s, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, bytes.Length);
            s.Write(len);
            s.Write(bytes);
            Align4(s);
        }

        private static void Align4(Stream s)
        {
            long mod = s.Position & 3L;
            if (mod != 0)
            {
                for (long i = 0; i < 4 - mod; i++)
                {
                    s.WriteByte(0);
                }
            }
        }

        private static void WriteNullTerminatedAscii(Stream s, string text)
        {
            s.Write(Encoding.ASCII.GetBytes(text));
            s.WriteByte(0);
        }

        private static void WriteNullTerminatedUtf8(Stream s, string text)
        {
            s.Write(Encoding.UTF8.GetBytes(text));
            s.WriteByte(0);
        }

        private static void WriteUInt16BE(Stream s, ushort value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buf, value);
            s.Write(buf);
        }

        private static void WriteInt32BE(Stream s, int value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(buf, value);
            s.Write(buf);
        }

        private static void WriteUInt32BE(Stream s, uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buf, value);
            s.Write(buf);
        }

        private static void WriteInt64BE(Stream s, long value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(buf, value);
            s.Write(buf);
        }

        private static string CreateTempDir(string prefix)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"AssetStudio_Contracts_{prefix}_{Guid.NewGuid():N}");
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
