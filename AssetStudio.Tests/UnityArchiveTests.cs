#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using AssetStudio.Analysis;
using AssetStudio.Editing;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class UnityArchiveTests
    {
        [Fact]
        public void FileReader_DetectsUnityArchiveSignatureAsBundleFile()
        {
            var v6Bytes = BuildUnityArchiveV6Plus(
                version: 6u,
                unityVersion: "5.x.x",
                unityRevision: "2022.3.20f1",
                nodes: [("CAB-v6/data.bin", Encoding.UTF8.GetBytes("hello"), 0u)],
                blocksInfoCompression: CompressionType.None,
                blockCompression: 0);
            using var v6Ms = new MemoryStream(v6Bytes);
            using var v6Reader = new FileReader("archive_v6.unity3d", v6Ms);
            Assert.Equal(FileType.BundleFile, v6Reader.FileType);

            var v5Bytes = BuildUnityArchiveV5(
                unityVersion: "5.x.x",
                unityRevision: "5.3.0f1",
                nodes: [("CAB-v5/data.bin", Encoding.UTF8.GetBytes("hello"), 0u)],
                blockSpecs: [(0, 1, 0u, 0u)]);
            using var v5Ms = new MemoryStream(v5Bytes);
            using var v5Reader = new FileReader("archive_v5.unity3d", v5Ms);
            Assert.Equal(FileType.BundleFile, v5Reader.FileType);
        }

        [Fact]
        public void UnityHeaderProbe_ReportsUnityArchiveVersionsAccurately()
        {
            var v5Bytes = BuildUnityArchiveV5(
                unityVersion: "5.x.x",
                unityRevision: "5.3.0f1",
                nodes: [("CAB-probe/a.bin", CreatePatternBytes(64, 1), 0u)],
                blockSpecs: [(0, 1, 0u, 0u)]);
            Assert.True(UnityHeaderProbe.TryProbeUnityBundleSignature(v5Bytes, out var v5Kind, out var v5Sig, out var v5Ver));
            Assert.Equal(UnityBundleSignatureKind.UnityArchive, v5Kind);
            Assert.Equal("UnityArchive", v5Sig);
            Assert.Equal(5u, v5Ver);

            var v5EofBytes = BuildUnityArchiveV5(
                unityVersion: "5.x.x",
                unityRevision: "5.3.0f1",
                nodes: [("CAB-probe-eof/a.bin", CreatePatternBytes(256, 2), 0u)],
                blockSpecs: [(0, 1, (uint)CompressionType.Lz4, 0u)],
                headerAtEof: true);
            Assert.True(UnityHeaderProbe.TryProbeUnityBundleSignature(v5EofBytes.AsSpan(0, 32), out var eofKind, out var eofSig, out var eofVer));
            Assert.Equal(UnityBundleSignatureKind.UnityArchive, eofKind);
            Assert.Equal("UnityArchive", eofSig);
            Assert.Equal(5u, eofVer);

            foreach (uint v in new[] { 6u, 7u, 8u, 9u })
            {
                var vPlusBytes = BuildUnityArchiveV6Plus(
                    version: v,
                    unityVersion: "5.x.x",
                    unityRevision: "6000.0.1f1",
                    nodes: [("CAB-probe/v.bin", CreatePatternBytes(64, (int)v), 0u)],
                    blocksInfoCompression: CompressionType.None,
                    blockCompression: 0);
                Assert.True(UnityHeaderProbe.TryProbeUnityBundleSignature(vPlusBytes, out var kind, out var sig, out var ver));
                Assert.Equal(UnityBundleSignatureKind.UnityArchive, kind);
                Assert.Equal("UnityArchive", sig);
                Assert.Equal(v, ver);
            }

            Assert.True(UnityHeaderProbe.TryProbeUnityBundleSignature("UnityArchive\0"u8, out var truncKind, out var truncSig, out var truncVer));
            Assert.Equal(UnityBundleSignatureKind.UnityArchive, truncKind);
            Assert.Equal("UnityArchive", truncSig);
            Assert.Equal(0u, truncVer);

            var unsupported = BuildUnsupportedUnityArchiveHeader(99u);
            Assert.True(UnityHeaderProbe.TryProbeUnityBundleSignature(unsupported, out var unsupKind, out var unsupSig, out var unsupVer));
            Assert.Equal(UnityBundleSignatureKind.UnityArchive, unsupKind);
            Assert.Equal("UnityArchive", unsupSig);
            Assert.Equal(99u, unsupVer);
        }

        [Theory]
        [InlineData(0u, false, false)]
        [InlineData((uint)CompressionType.Lz4, false, false)]
        [InlineData((uint)CompressionType.Lz4HC, false, false)]
        [InlineData((uint)CompressionType.Lzma, false, false)]
        [InlineData(5u, false, false)]
        [InlineData((uint)CompressionType.Lz4, true, false)]
        [InlineData(5u, true, true)]
        public void BundleFile_UnityArchiveV5_RoundTripsAllCodecsAndLayouts(
            uint compressionType,
            bool headerAtEof,
            bool useNonZeroFirstBlockOffset)
        {
            byte[] payloadA = CreatePatternBytes(2048, seed: 11);
            byte[] payloadB = CreatePatternBytes(1536, seed: 29);
            byte[] expectedGuid = Enumerable.Range(1, 16).Select(i => (byte)(i * 7)).ToArray();
            ulong firstBlockOffset = useNonZeroFirstBlockOffset ? 4096UL : 0UL;

            byte[] archiveBytes = BuildUnityArchiveV5(
                unityVersion: "5.x.x",
                unityRevision: "5.4.1f1",
                nodes:
                [
                    ("CAB-v5/main.assets", payloadA, 4u),
                    ("CAB-v5/stream.resS", payloadB, 0u)
                ],
                blockSpecs:
                [
                    (0, payloadA.Length, compressionType, 1u),
                    (payloadA.Length, payloadB.Length, compressionType, 0u)
                ],
                guid: expectedGuid,
                headerAtEof: headerAtEof,
                firstBlockOffset: firstBlockOffset);

            using var ms = new MemoryStream(archiveBytes);
            using var reader = new FileReader("test_v5.unity3d", ms);
            using var bundle = new BundleFile(reader, decompressionCache: null, allowParallelDecompression: false, lazyBlockDecompression: false);

            Assert.Equal("UnityArchive", bundle.m_Header.signature);
            Assert.Equal(5u, bundle.m_Header.version);
            Assert.Equal("5.x.x", bundle.m_Header.unityVersion);
            Assert.Equal("5.4.1f1", bundle.m_Header.unityRevision);
            Assert.Equal(expectedGuid, bundle.UncompressedDataHash);
            Assert.Equal(archiveBytes.LongLength, bundle.GetDeclaredContainerByteLength());
            Assert.Equal(2, bundle.StorageBlocks.Count);
            Assert.True((bundle.StorageBlocks[0].flags & StorageBlockFlags.Streamed) != 0);
            Assert.True((bundle.StorageBlocks[1].flags & StorageBlockFlags.Streamed) == 0);
            Assert.Equal(2, bundle.fileList.Length);
            Assert.Equal(payloadA, ReadAll(bundle.fileList[0].stream));
            Assert.Equal(payloadB, ReadAll(bundle.fileList[1].stream));
        }

        [Theory]
        [InlineData(6u, 0u, CompressionType.None)]
        [InlineData(6u, (uint)CompressionType.Lz4, CompressionType.Lz4)]
        [InlineData(7u, (uint)CompressionType.Lz4HC, CompressionType.Lz4HC)]
        [InlineData(8u, (uint)CompressionType.Lzma, CompressionType.Lzma)]
        [InlineData(8u, 5u, CompressionType.Lz4)]
        [InlineData(9u, (uint)CompressionType.Lz4, CompressionType.Lz4)]
        [InlineData(9u, 5u, CompressionType.None)]
        public void BundleFile_UnityArchiveV6ThroughV9_RoundTripsAllCodecs(
            uint version,
            uint blockCompression,
            CompressionType blocksInfoCompression)
        {
            byte[] payloadA = CreatePatternBytes(2048, seed: (int)version * 13);
            byte[] payloadB = CreatePatternBytes(1024, seed: (int)version * 17);
            byte[] archiveBytes = BuildUnityArchiveV6Plus(
                version: version,
                unityVersion: "5.x.x",
                unityRevision: "2022.3.20f1",
                nodes:
                [
                    ("CAB-vplus/main.assets", payloadA, 4u),
                    ("CAB-vplus/stream.resS", payloadB, 0u)
                ],
                blocksInfoCompression: blocksInfoCompression,
                blockCompression: blockCompression,
                splitBlockSize: 512,
                blocksInfoAtEnd: version % 2 == 1);

            using var ms = new MemoryStream(archiveBytes);
            using var reader = new FileReader($"test_v{version}.unity3d", ms);
            using var bundle = new BundleFile(reader, decompressionCache: null, allowParallelDecompression: true, lazyBlockDecompression: false);

            Assert.Equal("UnityArchive", bundle.m_Header.signature);
            Assert.Equal(version, bundle.m_Header.version);
            Assert.Equal(archiveBytes.LongLength, bundle.GetDeclaredContainerByteLength());
            Assert.Equal(2, bundle.fileList.Length);
            Assert.Equal(payloadA, ReadAll(bundle.fileList[0].stream));
            Assert.Equal(payloadB, ReadAll(bundle.fileList[1].stream));
        }

        [Fact]
        public void BundleFile_UnityArchiveV5AndV6_SupportsParallelLazyPartialCacheAndMetadataProbe()
        {
            var tempDir = CreateTempDir("modes");
            var cacheDir = Path.Combine(tempDir, "cache");
            Directory.CreateDirectory(cacheDir);

            try
            {
                byte[] serializedNode = SyntheticSerializedFile.BuildTextAssets([(1L, "ArchDoc", "unity-archive-content")], out _);
                byte[] resourceNode = CreatePatternBytes(8192, seed: 73);
                byte[] combined = serializedNode.Concat(resourceNode).ToArray();
                var v5Blocks = BuildSplitBlockSpecs(combined.Length, blockSize: 1024, (uint)CompressionType.Lz4);

                byte[] v5Bytes = BuildUnityArchiveV5(
                    unityVersion: "5.x.x",
                    unityRevision: "5.3.4f1",
                    nodes:
                    [
                        ("CAB-modes/scene.assets", serializedNode, 4u),
                        ("CAB-modes/scene.assets.resS", resourceNode, 0u)
                    ],
                    blockSpecs: v5Blocks,
                    headerAtEof: true,
                    firstBlockOffset: 512UL);

                byte[] v6Bytes = BuildUnityArchiveV6Plus(
                    version: 8u,
                    unityVersion: "5.x.x",
                    unityRevision: "2022.3.20f1",
                    nodes:
                    [
                        ("CAB-modes/scene.assets", serializedNode, 4u),
                        ("CAB-modes/scene.assets.resS", resourceNode, 0u)
                    ],
                    blocksInfoCompression: CompressionType.Lz4,
                    blockCompression: (uint)CompressionType.Lz4,
                    splitBlockSize: 1024);

                string v5Path = Path.Combine(tempDir, "modes_v5.unity3d");
                string v6Path = Path.Combine(tempDir, "modes_v8.unity3d");
                File.WriteAllBytes(v5Path, v5Bytes);
                File.WriteAllBytes(v6Path, v6Bytes);

                foreach (string path in new[] { v5Path, v6Path })
                {
                    using (var probeReader = new FileReader(path))
                    using (var probed = BundleFile.OpenForMetadataProbe(probeReader, AssetReaderLimits.Default, validateEditLayout: false))
                    {
                        Assert.Equal("UnityArchive", probed.m_Header.signature);
                        Assert.False(probed.HasUnsupportedStorageBlocks);
                        Assert.Equal(2, probed.DirectoryNodes.Count);
                    }

                    using (var parReader = new FileReader(path))
                    using (var parallel = new BundleFile(parReader, decompressionCache: null, allowParallelDecompression: true, lazyBlockDecompression: false))
                    {
                        Assert.True(parallel.UsedParallelDecompression);
                        Assert.Equal(serializedNode, ReadAll(parallel.fileList[0].stream));
                        Assert.Equal(resourceNode, ReadAll(parallel.fileList[1].stream));
                    }

                    using (var seqReader = new FileReader(path))
                    using (var sequential = new BundleFile(seqReader, decompressionCache: null, allowParallelDecompression: false, lazyBlockDecompression: false))
                    {
                        Assert.False(sequential.UsedParallelDecompression);
                        Assert.Equal(serializedNode, ReadAll(sequential.fileList[0].stream));
                        Assert.Equal(resourceNode, ReadAll(sequential.fileList[1].stream));
                    }

                    using (var lazyReader = new FileReader(path))
                    using (var lazy = new BundleFile(lazyReader, decompressionCache: null, allowParallelDecompression: false, lazyBlockDecompression: true))
                    {
                        Assert.True(lazy.UsedLazyBlockDecompression);
                        Assert.Equal(serializedNode, ReadAll(lazy.fileList[0].stream));
                        Assert.Equal(resourceNode, ReadAll(lazy.fileList[1].stream));
                    }

                    using (var partialReader = new FileReader(path))
                    using (var partial = new BundleFile(partialReader, decompressionCache: null, allowParallelDecompression: false, serializedFilesOnly: true, lazyBlockDecompression: false))
                    {
                        Assert.True(partial.UsedPartialDecompression);
                        var onlyFile = Assert.Single(partial.fileList);
                        Assert.Equal("scene.assets", onlyFile.fileName);
                        Assert.Equal(serializedNode, ReadAll(onlyFile.stream));
                    }

                    var cache = new DecompressedBundleCache(cacheDir);
                    using (var firstReader = new FileReader(path))
                    using (var first = new BundleFile(firstReader, cache))
                    {
                        Assert.False(first.LoadedFromDecompressionCache);
                        Assert.Equal(serializedNode, ReadAll(first.fileList[0].stream));
                    }

                    using (var secondReader = new FileReader(path))
                    using (var second = new BundleFile(secondReader, cache))
                    {
                        Assert.True(second.LoadedFromDecompressionCache);
                        Assert.Equal(serializedNode, ReadAll(second.fileList[0].stream));
                        Assert.Equal(resourceNode, ReadAll(second.fileList[1].stream));
                    }

                    using (var manager = new AssetsManager())
                    {
                        var result = manager.LoadFilesWithResult(new[] { path });
                        Assert.Equal(AssetOperationStatus.Succeeded, result.Status);
                        var text = Assert.Single(manager.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>());
                        Assert.Equal("ArchDoc", text.m_Name);
                        Assert.Equal("unity-archive-content", Encoding.UTF8.GetString(text.m_Script));
                    }
                }
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void BundleFile_UnityArchiveV5_MetadataProbeDetectsZstdAndLazyReadsZstd()
        {
            byte[] payload = CreatePatternBytes(4096, seed: 91);
            byte[] v5Zstd = BuildUnityArchiveV5(
                unityVersion: "5.x.x",
                unityRevision: "5.6.0f1",
                nodes: [("CAB-zstd/data.bin", payload, 4u)],
                blockSpecs: BuildSplitBlockSpecs(payload.Length, 1024, 5u));

            using (var probeMs = new MemoryStream(v5Zstd))
            using (var probeReader = new FileReader("v5_zstd.unity3d", probeMs))
            using (var probed = BundleFile.OpenForMetadataProbe(probeReader, AssetReaderLimits.Default, validateEditLayout: false))
            {
                Assert.True(probed.HasZstdStorageBlocks);
                Assert.Equal(5, probed.DetectedZstdCodecId);
                Assert.False(probed.HasUnsupportedStorageBlocks);
            }

            using (var lazyMs = new MemoryStream(v5Zstd))
            using (var lazyReader = new FileReader("v5_zstd.unity3d", lazyMs))
            using (var lazy = new BundleFile(lazyReader, decompressionCache: null, allowParallelDecompression: false, lazyBlockDecompression: true))
            {
                Assert.True(lazy.UsedLazyBlockDecompression);
                Assert.Equal(payload, ReadAll(lazy.fileList[0].stream));
            }
        }

        [Fact]
        public void MultiBundleReader_StructuredEditModel_AndPortableBuildSnapshot_HandleUnityArchiveV5AndV6()
        {
            var tempDir = CreateTempDir("integrations");
            try
            {
                byte[] textV5 = SyntheticSerializedFile.BuildTextAssets([(10L, "SliceV5", "v5-slice")], out _);
                byte[] textV6 = SyntheticSerializedFile.BuildTextAssets([(20L, "SliceV6", "v6-slice")], out _);
                byte[] textV5Eof = SyntheticSerializedFile.BuildTextAssets([(30L, "SliceV5Eof", "v5-eof-slice")], out _);

                byte[] v5Bytes = BuildUnityArchiveV5(
                    unityVersion: "5.x.x",
                    unityRevision: "5.3.0f1",
                    nodes: [("CAB-s1/s1.assets", textV5, 4u)],
                    blockSpecs: [(0, textV5.Length, (uint)CompressionType.Lz4, 0u)]);

                byte[] v6Bytes = BuildUnityArchiveV6Plus(
                    version: 6u,
                    unityVersion: "5.x.x",
                    unityRevision: "2020.3.1f1",
                    nodes: [("CAB-s2/s2.assets", textV6, 4u)],
                    blocksInfoCompression: CompressionType.Lz4,
                    blockCompression: (uint)CompressionType.Lz4HC);

                byte[] v5EofBytes = BuildUnityArchiveV5(
                    unityVersion: "5.x.x",
                    unityRevision: "5.5.0f1",
                    nodes: [("CAB-s3/s3.assets", textV5Eof, 4u)],
                    blockSpecs: [(0, textV5Eof.Length, 5u, 0u)],
                    headerAtEof: true);

                byte[] concat = v5Bytes.Concat(v6Bytes).Concat(v5EofBytes).ToArray();
                string concatPath = Path.Combine(tempDir, "concat.unity3d");
                File.WriteAllBytes(concatPath, concat);

                var segments = MultiBundleReader.FindAllSegments(concatPath);
                Assert.Equal(3, segments.Count);
                Assert.Equal(("UnityArchive", 5u, 0L, v5Bytes.LongLength), (segments[0].Signature, segments[0].Version, segments[0].Offset, segments[0].Size));
                Assert.Equal(("UnityArchive", 6u, v5Bytes.LongLength, v6Bytes.LongLength), (segments[1].Signature, segments[1].Version, segments[1].Offset, segments[1].Size));
                Assert.Equal(("UnityArchive", 5u, v5Bytes.LongLength + v6Bytes.LongLength, v5EofBytes.LongLength), (segments[2].Signature, segments[2].Version, segments[2].Offset, segments[2].Size));

                using (var parent = new FileReader(concatPath))
                using (var first = new BundleFile(parent))
                {
                    var following = MultiBundleReader.FindFollowingSegments(parent.BaseStream, first);
                    Assert.Equal(2, following.Count);
                    Assert.Equal(6u, following[0].Version);
                    Assert.Equal(5u, following[1].Version);
                }

                var readers = MultiBundleReader.OpenAllSegmentReaders(concatPath);
                try
                {
                    Assert.Equal(3, readers.Count);
                    using var b0 = new BundleFile(readers[0]);
                    using var b1 = new BundleFile(readers[1]);
                    using var b2 = new BundleFile(readers[2]);
                    Assert.Equal(textV5, ReadAll(b0.fileList[0].stream));
                    Assert.Equal(textV6, ReadAll(b1.fileList[0].stream));
                    Assert.Equal(textV5Eof, ReadAll(b2.fileList[0].stream));
                }
                finally
                {
                    foreach (var r in readers) r.Dispose();
                }

                string snapshotDir = Path.Combine(tempDir, "snap");
                Directory.CreateDirectory(snapshotDir);
                string v5Path = Path.Combine(snapshotDir, "a_v5.unity3d");
                string v6Path = Path.Combine(snapshotDir, "b_v6.unity3d");
                string v5ZstdPath = Path.Combine(snapshotDir, "c_v5_zstd.unity3d");
                string unsupPath = Path.Combine(tempDir, "unsup_v99.unity3d");
                File.WriteAllBytes(v5Path, v5Bytes);
                File.WriteAllBytes(v6Path, v6Bytes);
                File.WriteAllBytes(v5ZstdPath, v5EofBytes);
                File.WriteAllBytes(unsupPath, BuildUnsupportedUnityArchiveHeader(99u));

                var probeV5 = AssetEditCapabilityRegistry.ProbeContainerCapabilities(v5Path);
                Assert.Equal(ContainerStorageKind.ArchiveContainer, probeV5.StorageKind);
                Assert.False(probeV5.CanRepack);
                Assert.Equal(5u, probeV5.BundleFormatVersion);
                Assert.Equal("UnityArchive", probeV5.BundleSignature);
                Assert.Equal("5.3.0f1", probeV5.BundleUnityRevision);
                Assert.Equal(ContainerCompressionKind.Lz4, probeV5.CompressionKind);

                var probeV6 = AssetEditCapabilityRegistry.ProbeContainerCapabilities(v6Path);
                Assert.Equal(ContainerStorageKind.ArchiveContainer, probeV6.StorageKind);
                Assert.False(probeV6.CanRepack);
                Assert.Equal(6u, probeV6.BundleFormatVersion);
                Assert.Equal("2020.3.1f1", probeV6.BundleUnityRevision);
                Assert.Equal(ContainerCompressionKind.Lz4HC, probeV6.CompressionKind);

                var probeV5Zstd = AssetEditCapabilityRegistry.ProbeContainerCapabilities(v5ZstdPath);
                Assert.Equal(ContainerStorageKind.ArchiveContainer, probeV5Zstd.StorageKind);
                Assert.False(probeV5Zstd.CanRepack);
                Assert.Equal(5u, probeV5Zstd.BundleFormatVersion);
                Assert.Equal(ContainerCompressionKind.Zstd, probeV5Zstd.CompressionKind);

                var probeUnsup = AssetEditCapabilityRegistry.ProbeContainerCapabilities(unsupPath);
                Assert.Equal(ContainerStorageKind.ArchiveContainer, probeUnsup.StorageKind);
                Assert.False(probeUnsup.CanRepack);
                Assert.Equal(99u, probeUnsup.BundleFormatVersion);

                using (var editReader = new FileReader(v5Path))
                {
                    var ex = Assert.Throws<NotSupportedException>(() => BundleFile.OpenForStreamingEdit(editReader, AssetReaderLimits.Default));
                    Assert.Contains("Editing is not supported for UnityArchive v5.", ex.Message, StringComparison.Ordinal);
                }

                using (var editReader = new FileReader(v6Path))
                {
                    var ex = Assert.Throws<NotSupportedException>(() => BundleFile.OpenForStreamingEdit(editReader, AssetReaderLimits.Default));
                    Assert.Contains("Editing is not supported for UnityArchive v6.", ex.Message, StringComparison.Ordinal);
                }

                var snapshot = PortableBuildSnapshotBuilder.CreateFromDirectory(snapshotDir);
                var entryV5 = Assert.Single(snapshot.Files, f => f.RelativePath == "a_v5.unity3d");
                Assert.Equal("UnityArchive", entryV5.ContainerKind);
                Assert.Equal(5u, entryV5.BundleFormatVersion);
                Assert.Equal("LZ4", entryV5.CompressionKind);

                var entryV6 = Assert.Single(snapshot.Files, f => f.RelativePath == "b_v6.unity3d");
                Assert.Equal("UnityArchive", entryV6.ContainerKind);
                Assert.Equal(6u, entryV6.BundleFormatVersion);
                Assert.Equal("LZ4HC", entryV6.CompressionKind);

                var entryV5Zstd = Assert.Single(snapshot.Files, f => f.RelativePath == "c_v5_zstd.unity3d");
                Assert.Equal("UnityArchive", entryV5Zstd.ContainerKind);
                Assert.Equal(5u, entryV5Zstd.BundleFormatVersion);
                Assert.Equal("Zstd", entryV5Zstd.CompressionKind);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Theory]
        [InlineData(4u)]
        [InlineData(5u)]
        [InlineData(10u)]
        [InlineData(99u)]
        public void BundleFile_UnityArchiveUnsupportedVersion_ThrowsNotSupportedException(uint version)
        {
            var archiveBytes = BuildUnsupportedUnityArchiveHeader(version);
            using var ms = new MemoryStream(archiveBytes);
            using var reader = new FileReader("unsupported.unity3d", ms);

            var ex = Assert.Throws<NotSupportedException>(() => new BundleFile(reader));
            Assert.Equal($"UnityArchive format version {version} is not supported.", ex.Message);
        }

        [Fact]
        public void BundleFile_UnityArchiveValidationRejectsMalformedStructuresWithoutLargeAllocation()
        {
            // v5 header whose internal formatVersion != 5
            byte[] badInternalVersion = BuildUnityArchiveV5(
                unityVersion: "5.x.x",
                unityRevision: "5.3.0f1",
                nodes: [],
                blockSpecs: [],
                formatVersionOverride: 4u);
            using (var ms = new MemoryStream(badInternalVersion))
            using (var reader = new FileReader("bad_inner_ver.unity3d", ms))
            {
                var ex = Assert.Throws<NotSupportedException>(() => new BundleFile(reader));
                Assert.Equal("UnityArchive format version 4 is not supported.", ex.Message);
            }

            // Invalid headerOffset values (0, < 21, >= Length)
            foreach (long badHeaderOffset in new[] { 0L, 10L, 128L })
            {
                using var ms = new MemoryStream();
                ms.Write("UnityArchive\0"u8);
                WriteInt64BE(ms, badHeaderOffset);
                ms.Write(new byte[32]);
                ms.Position = 0;
                using var reader = new FileReader("bad_hdr_offset.unity3d", ms);
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }

            // Invalid storageInfoOffset pointing before header end or past EOF
            foreach (uint badStorageOffset in new[] { 0u, 10_000u })
            {
                byte[] badStorage = BuildRawUnityArchiveV5Header(
                    storageInfoOffsetOverride: badStorageOffset,
                    dataOffset: 100u,
                    numNodes: 0u,
                    numBlocks: 0u,
                    trailingBytes: new byte[24]);
                using var ms = new MemoryStream(badStorage);
                using var reader = new FileReader("bad_storage_offset.unity3d", ms);
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }

            // Truncated v5 payload past EOF
            byte[] truncPayload = BuildUnityArchiveV5(
                unityVersion: "5.x.x",
                unityRevision: "5.3.0f1",
                nodes: [("CAB-trunc/a.bin", CreatePatternBytes(128, 3), 0u)],
                blockSpecs: [(0, 128, 0u, 0u)]);
            using (var ms = new MemoryStream(truncPayload.AsSpan(0, truncPayload.Length - 16).ToArray()))
            using (var reader = new FileReader("trunc_v5_payload.unity3d", ms))
            {
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }

            // Non-monotonic uncompressed block offset
            byte[] badUncompOrder = BuildUnityArchiveV5WithRawTables(
                firstBlockOffset: 100UL,
                nextBlockOffsets: [200UL, 150UL],
                blockEntries: [(0UL, 0u, 0u), (100UL, 0u, 0u), (150UL, 0u, 0u)],
                payload: new byte[150]);
            using (var ms = new MemoryStream(badUncompOrder))
            using (var reader = new FileReader("nonmono_uncomp.unity3d", ms))
            {
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }

            // Non-monotonic compressed block offset
            byte[] badCompOrder = BuildUnityArchiveV5WithRawTables(
                firstBlockOffset: 0UL,
                nextBlockOffsets: [100UL, 200UL],
                blockEntries: [(100UL, 0u, 0u), (50UL, 0u, 0u), (200UL, 0u, 0u)],
                payload: new byte[200]);
            using (var ms = new MemoryStream(badCompOrder))
            using (var reader = new FileReader("nonmono_comp.unity3d", ms))
            {
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }

            // Unsupported compression type > 0x3F
            byte[] badCodec = BuildUnityArchiveV5WithRawTables(
                firstBlockOffset: 0UL,
                nextBlockOffsets: [64UL],
                blockEntries: [(0UL, 0x40u, 0u), (64UL, 0u, 0u)],
                payload: new byte[64]);
            using (var ms = new MemoryStream(badCodec))
            using (var reader = new FileReader("bad_codec.unity3d", ms))
            {
                var ex = Assert.Throws<NotSupportedException>(() => new BundleFile(reader));
                Assert.Contains("compression type 64", ex.Message, StringComparison.Ordinal);
            }

            // Node offset preceding firstBlockOffset
            byte[] nodeBeforeFirstBlock = BuildUnityArchiveV5(
                unityVersion: "5.x.x",
                unityRevision: "5.3.0f1",
                nodes: [("CAB-neg/a.bin", CreatePatternBytes(64, 5), 0u)],
                blockSpecs: [(0, 64, 0u, 0u)],
                firstBlockOffset: 512UL,
                skipAddingFirstBlockToNodes: true);
            using (var ms = new MemoryStream(nodeBeforeFirstBlock))
            using (var reader = new FileReader("node_before_first_block.unity3d", ms))
            {
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }

            // OOM node count and block count guards
            byte[] oomNodes = BuildRawUnityArchiveV5Header(null, 100u, uint.MaxValue, 0u, new byte[24]);
            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            using (var ms = new MemoryStream(oomNodes))
            using (var reader = new FileReader("oom_nodes.unity3d", ms))
            {
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }
            Assert.True(GC.GetTotalAllocatedBytes(precise: true) - allocBefore < 4L * 1024 * 1024);

            byte[] oomBlocks = BuildRawUnityArchiveV5Header(null, 100u, 0u, uint.MaxValue, new byte[24]);
            allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            using (var ms = new MemoryStream(oomBlocks))
            using (var reader = new FileReader("oom_blocks.unity3d", ms))
            {
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }
            Assert.True(GC.GetTotalAllocatedBytes(precise: true) - allocBefore < 4L * 1024 * 1024);

            // UnityArchive v9 explicit compressedOffset extending past remaining bytes
            byte[] v9Trunc = BuildUnityFsV9WithExplicitOutOfBoundsBlockOffset();
            using (var ms = new MemoryStream(v9Trunc))
            using (var reader = new FileReader("v9_oob_block.unity3d", ms))
            {
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }

            // v5 storageDataOffset + lastFileOffset near int64 max must throw EndOfStreamException, never OverflowException
            byte[] overflowSpan = BuildUnityArchiveV5WithRawTables(
                firstBlockOffset: 0UL,
                nextBlockOffsets: [10UL],
                blockEntries: [((ulong)(long.MaxValue - 10L), 0u, 0u), ((ulong)long.MaxValue, 0u, 0u)],
                payload: new byte[16]);
            using (var ms = new MemoryStream(overflowSpan))
            using (var reader = new FileReader("overflow_span.unity3d", ms))
            {
                Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
            }

            // MultiBundleReader rejects numBlocks == 0 with sentinel fileOffset > long.MaxValue
            byte[] emptyOverflowSentinel = BuildUnityArchiveV5WithRawTables(
                firstBlockOffset: 0UL,
                nextBlockOffsets: [],
                blockEntries: [((ulong)long.MaxValue + 1UL, 0u, 0u)],
                payload: []);
            using (var ms = new MemoryStream(emptyOverflowSentinel))
            {
                Assert.Empty(MultiBundleReader.FindAllSegments(ms));
                using var reader = new FileReader("empty_overflow_sentinel.unity3d", ms);
                Assert.Throws<InvalidDataException>(() => new BundleFile(reader));
            }
        }

        [Fact]
        public void BundleFile_UnityArchiveV5EmptyArchiveAndSnapshotOverflowGuard_BehaveCleanly()
        {
            byte[] emptyV5 = BuildUnityArchiveV5(
                unityVersion: "5.x.x",
                unityRevision: "5.3.0f1",
                nodes: [],
                blockSpecs: []);

            using (var ms = new MemoryStream(emptyV5))
            {
                var segments = MultiBundleReader.FindAllSegments(ms);
                var seg = Assert.Single(segments);
                Assert.Equal(("UnityArchive", 5u, 0L, emptyV5.LongLength), (seg.Signature, seg.Version, seg.Offset, seg.Size));

                ms.Position = 0;
                using var reader = new FileReader("empty_v5.unity3d", ms);
                using var bundle = new BundleFile(reader);
                Assert.Equal(5u, bundle.m_Header.version);
                Assert.Empty(bundle.DirectoryNodes);
                Assert.Empty(bundle.StorageBlocks);
                Assert.Empty(bundle.fileList);
                Assert.Equal(emptyV5.LongLength, bundle.GetDeclaredContainerByteLength());
            }

            var tempDir = CreateTempDir("empty_and_overflow");
            try
            {
                string emptyDir = Path.Combine(tempDir, "empty");
                Directory.CreateDirectory(emptyDir);
                string emptyPath = Path.Combine(emptyDir, "empty_v5.unity3d");
                File.WriteAllBytes(emptyPath, emptyV5);

                var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(emptyPath);
                Assert.Equal(ContainerStorageKind.ArchiveContainer, probe.StorageKind);
                Assert.False(probe.CanRepack);
                Assert.Equal(5u, probe.BundleFormatVersion);

                var emptySnapshot = PortableBuildSnapshotBuilder.CreateFromDirectory(emptyDir);
                var emptyEntry = Assert.Single(emptySnapshot.Files, f => f.RelativePath == "empty_v5.unity3d");
                Assert.Equal("UnityArchive", emptyEntry.ContainerKind);
                Assert.Equal(5u, emptyEntry.BundleFormatVersion);

                string overflowDir = Path.Combine(tempDir, "overflow");
                Directory.CreateDirectory(overflowDir);
                byte[] overflowZstd = BuildUnityArchiveV5WithRawTables(
                    firstBlockOffset: 0UL,
                    nextBlockOffsets: [10UL],
                    blockEntries: [((ulong)(long.MaxValue - 10L), 5u, 0u), ((ulong)long.MaxValue, 0u, 0u)],
                    payload: new byte[16]);
                string overflowPath = Path.Combine(overflowDir, "overflow_zstd_v5.unity3d");
                File.WriteAllBytes(overflowPath, overflowZstd);

                var overflowProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(overflowPath);
                Assert.Equal(ContainerStorageKind.ArchiveContainer, overflowProbe.StorageKind);
                Assert.False(overflowProbe.CanRepack);
                Assert.Equal(ContainerCompressionKind.Unknown, overflowProbe.CompressionKind);

                var snapshotEx = Assert.Throws<InvalidDataException>(() => PortableBuildSnapshotBuilder.CreateFromDirectory(overflowDir));
                Assert.IsNotType<OverflowException>(snapshotEx.InnerException);
                Assert.Contains("extends beyond stream length", snapshotEx.Message, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void BundleFile_UnityArchiveLargeVirtualStream_DisambiguatesV5V6AndUnsupportedVersions()
        {
            const long v5HeaderOffset = (6L << 32) | 0x100L;
            byte[] payload = CreatePatternBytes(64, seed: 42);
            using var v5MetaMs = new MemoryStream();
            WriteUInt32BE(v5MetaMs, 5u);
            WriteNullTerminatedUtf8(v5MetaMs, "5.x.x");
            WriteNullTerminatedUtf8(v5MetaMs, "5.3.0f1");
            v5MetaMs.Write(new byte[16]);
            WriteUInt32BE(v5MetaMs, 0u);
            WriteUInt32BE(v5MetaMs, 0u);
            WriteUInt32BE(v5MetaMs, (uint)(v5MetaMs.Position + 4));
            WriteUInt32BE(v5MetaMs, 21u); // dataOffset
            WriteUInt32BE(v5MetaMs, 1u);  // numNodes
            WriteUInt64BE(v5MetaMs, 0UL);
            WriteUInt64BE(v5MetaMs, (ulong)payload.Length);
            WriteUInt32BE(v5MetaMs, 4u);
            WriteNullTerminatedUtf8(v5MetaMs, "CAB-big/big.bin");
            WriteUInt32BE(v5MetaMs, 1u);  // numBlocks
            WriteUInt64BE(v5MetaMs, 0UL);
            WriteUInt64BE(v5MetaMs, (ulong)payload.Length);
            WriteUInt64BE(v5MetaMs, 0UL);
            WriteUInt32BE(v5MetaMs, 0u);
            WriteUInt32BE(v5MetaMs, 0u);
            WriteUInt64BE(v5MetaMs, (ulong)payload.Length);
            WriteUInt32BE(v5MetaMs, 0u);
            WriteUInt32BE(v5MetaMs, 0u);
            byte[] v5Meta = v5MetaMs.ToArray();

            using var v5Prefix = new MemoryStream();
            v5Prefix.Write("UnityArchive\0"u8);
            WriteInt64BE(v5Prefix, v5HeaderOffset);
            v5Prefix.Write(payload);

            using (var virtualV5 = new SparseVirtualStream(
                length: v5HeaderOffset + v5Meta.LongLength,
                segments: [(0L, v5Prefix.ToArray()), (v5HeaderOffset, v5Meta)]))
            using (var reader = new FileReader("huge_v5.unity3d", virtualV5))
            using (var bundle = new BundleFile(reader, decompressionCache: null, allowParallelDecompression: false, lazyBlockDecompression: false))
            {
                Assert.Equal(5u, bundle.m_Header.version);
                Assert.Equal("5.3.0f1", bundle.m_Header.unityRevision);
                Assert.Equal(payload, ReadAll(bundle.fileList[0].stream));
            }

            byte[] v6Bytes = BuildUnityArchiveV6Plus(
                version: 6u,
                unityVersion: "5.x.x",
                unityRevision: "2022.3.20f1",
                nodes: [("CAB-big-v6/data.bin", payload, 4u)],
                blocksInfoCompression: CompressionType.None,
                blockCompression: 0u);
            using (var virtualV6 = new SparseVirtualStream(
                length: (6L << 32) + 4096L,
                segments: [(0L, v6Bytes)]))
            using (var reader = new FileReader("huge_v6.unity3d", virtualV6))
            using (var bundle = new BundleFile(reader, decompressionCache: null, allowParallelDecompression: false, lazyBlockDecompression: false))
            {
                Assert.Equal(6u, bundle.m_Header.version);
                Assert.Equal("2022.3.20f1", bundle.m_Header.unityRevision);
                Assert.Equal(payload, ReadAll(bundle.fileList[0].stream));
            }

            using var nonV5LargePrefix = new MemoryStream();
            nonV5LargePrefix.Write("UnityArchive\0"u8);
            WriteInt64BE(nonV5LargePrefix, (10L << 32) | 0x200L);
            using (var virtualUnsupported = new SparseVirtualStream(
                length: (10L << 32) + 4096L,
                segments: [(0L, nonV5LargePrefix.ToArray()), ((10L << 32) | 0x200L, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF })]))
            using (var reader = new FileReader("huge_unsup.unity3d", virtualUnsupported))
            {
                var ex = Assert.Throws<NotSupportedException>(() => new BundleFile(reader));
                Assert.Equal("UnityArchive format version 10 is not supported.", ex.Message);
            }
        }

        private sealed class SparseVirtualStream : Stream
        {
            private readonly long _length;
            private readonly (long Offset, byte[] Data)[] _segments;
            private long _position;

            public SparseVirtualStream(long length, (long Offset, byte[] Data)[] segments)
            {
                _length = length;
                _segments = segments;
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => _length;

            public override long Position
            {
                get => _position;
                set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                if (_position >= _length || buffer.IsEmpty)
                {
                    return 0;
                }

                int toRead = (int)Math.Min(buffer.Length, _length - _position);
                buffer[..toRead].Clear();
                long readEnd = _position + toRead;

                foreach (var (segOffset, segData) in _segments)
                {
                    long segEnd = segOffset + segData.LongLength;
                    long overlapStart = Math.Max(_position, segOffset);
                    long overlapEnd = Math.Min(readEnd, segEnd);
                    if (overlapStart < overlapEnd)
                    {
                        int copyLen = (int)(overlapEnd - overlapStart);
                        segData.AsSpan((int)(overlapStart - segOffset), copyLen)
                            .CopyTo(buffer.Slice((int)(overlapStart - _position), copyLen));
                    }
                }

                _position += toRead;
                return toRead;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                long next = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _position + offset,
                    SeekOrigin.End => _length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin))
                };
                Position = next;
                return _position;
            }

            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [Fact]
        public void BundleFile_UnknownSignature_ThrowsNotSupportedException()
        {
            using var ms = new MemoryStream();
            WriteNullTerminatedUtf8(ms, "UnityUnknown");
            WriteUInt32BE(ms, 1u);
            WriteNullTerminatedUtf8(ms, "5.x.x");
            WriteNullTerminatedUtf8(ms, "5.3.0f1");
            ms.Write(new byte[32]);
            ms.Position = 0;
            using var reader = new FileReader("unknown.bundle", ms);

            var exception = Assert.Throws<NotSupportedException>(() => new BundleFile(reader));
            Assert.Contains("UnityUnknown", exception.Message, StringComparison.Ordinal);
        }

        private static byte[] BuildUnsupportedUnityArchiveHeader(uint version)
        {
            using var ms = new MemoryStream();
            WriteNullTerminatedUtf8(ms, "UnityArchive");
            WriteUInt32BE(ms, version);
            WriteNullTerminatedUtf8(ms, "5.x.x");
            WriteNullTerminatedUtf8(ms, "5.3.0f1");
            ms.Write(new byte[32]);
            return ms.ToArray();
        }

        private static (int Offset, int Length, uint Codec, uint Flag40)[] BuildSplitBlockSpecs(int totalLength, int blockSize, uint codec)
        {
            var specs = new List<(int, int, uint, uint)>();
            for (int off = 0; off < totalLength; off += blockSize)
            {
                specs.Add((off, Math.Min(blockSize, totalLength - off), codec, 0u));
            }
            return specs.ToArray();
        }

        private static byte[] BuildUnityArchiveV5(
            string unityVersion,
            string unityRevision,
            IReadOnlyList<(string Path, byte[] Data, uint Flags)> nodes,
            IReadOnlyList<(int Offset, int Length, uint Codec, uint Flag40)> blockSpecs,
            byte[]? guid = null,
            bool headerAtEof = false,
            ulong firstBlockOffset = 0UL,
            uint formatVersionOverride = 5u,
            bool skipAddingFirstBlockToNodes = false)
        {
            byte[] guidBytes = guid ?? Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
            byte[] combined;
            using (var cMs = new MemoryStream())
            {
                foreach (var n in nodes) cMs.Write(n.Data);
                combined = cMs.ToArray();
            }

            var compressedBlocks = new List<(byte[] Bytes, uint UncompSize, uint Codec, uint Flag40)>(blockSpecs.Count);
            using var payloadMs = new MemoryStream();
            foreach (var spec in blockSpecs)
            {
                var raw = combined.AsSpan(spec.Offset, spec.Length).ToArray();
                byte[] comp = CompressBlock(raw, spec.Codec);
                compressedBlocks.Add((comp, (uint)raw.Length, spec.Codec, spec.Flag40));
                payloadMs.Write(comp);
            }
            byte[] payloadBytes = payloadMs.ToArray();

            byte[] BuildHeaderAndStorage(long headerOffset, uint dataOffset)
            {
                using var hdrMs = new MemoryStream();
                WriteUInt32BE(hdrMs, formatVersionOverride);
                WriteNullTerminatedUtf8(hdrMs, unityVersion);
                WriteNullTerminatedUtf8(hdrMs, unityRevision);
                hdrMs.Write(guidBytes, 0, 16);
                WriteUInt32BE(hdrMs, 0u); // reserved1
                WriteUInt32BE(hdrMs, 0u); // reserved2
                uint storageInfoOffset = (uint)(hdrMs.Position + 4);
                WriteUInt32BE(hdrMs, storageInfoOffset);

                WriteUInt32BE(hdrMs, dataOffset);
                WriteUInt32BE(hdrMs, (uint)nodes.Count);
                ulong nodeCursor = skipAddingFirstBlockToNodes ? 0UL : firstBlockOffset;
                foreach (var node in nodes)
                {
                    WriteUInt64BE(hdrMs, nodeCursor);
                    WriteUInt64BE(hdrMs, (ulong)node.Data.Length);
                    WriteUInt32BE(hdrMs, node.Flags);
                    WriteNullTerminatedUtf8(hdrMs, node.Path);
                    nodeCursor += (ulong)node.Data.Length;
                }

                WriteUInt32BE(hdrMs, (uint)compressedBlocks.Count);
                WriteUInt64BE(hdrMs, firstBlockOffset);
                ulong uncompCursor = firstBlockOffset;
                foreach (var blk in compressedBlocks)
                {
                    uncompCursor += blk.UncompSize;
                    WriteUInt64BE(hdrMs, uncompCursor);
                }

                ulong fileCursor = 0UL;
                foreach (var blk in compressedBlocks)
                {
                    WriteUInt64BE(hdrMs, fileCursor);
                    WriteUInt32BE(hdrMs, blk.Codec);
                    WriteUInt32BE(hdrMs, blk.Flag40);
                    fileCursor += (ulong)blk.Bytes.Length;
                }
                WriteUInt64BE(hdrMs, fileCursor);
                WriteUInt32BE(hdrMs, 0u);
                WriteUInt32BE(hdrMs, 0u);

                _ = headerOffset;
                return hdrMs.ToArray();
            }

            using var outMs = new MemoryStream();
            outMs.Write("UnityArchive\0"u8);
            if (headerAtEof)
            {
                const uint dataOffset = 21u;
                long headerOffset = dataOffset + payloadBytes.LongLength;
                WriteInt64BE(outMs, headerOffset);
                outMs.Write(payloadBytes);
                outMs.Write(BuildHeaderAndStorage(headerOffset, dataOffset));
            }
            else
            {
                const long headerOffset = 21L;
                byte[] dummy = BuildHeaderAndStorage(headerOffset, 0u);
                uint dataOffset = (uint)(headerOffset + dummy.Length);
                byte[] realMeta = BuildHeaderAndStorage(headerOffset, dataOffset);
                WriteInt64BE(outMs, headerOffset);
                outMs.Write(realMeta);
                outMs.Write(payloadBytes);
            }
            return outMs.ToArray();
        }

        private static byte[] BuildRawUnityArchiveV5Header(
            uint? storageInfoOffsetOverride,
            uint dataOffset,
            uint numNodes,
            uint numBlocks,
            byte[] trailingBytes)
        {
            using var ms = new MemoryStream();
            ms.Write("UnityArchive\0"u8);
            WriteInt64BE(ms, 21L);
            WriteUInt32BE(ms, 5u);
            WriteNullTerminatedUtf8(ms, "5.x.x");
            WriteNullTerminatedUtf8(ms, "5.3.0f1");
            ms.Write(new byte[16]);
            WriteUInt32BE(ms, 0u);
            WriteUInt32BE(ms, 0u);
            uint computedStorageOffset = (uint)(ms.Position - 21L + 4L);
            WriteUInt32BE(ms, storageInfoOffsetOverride ?? computedStorageOffset);
            WriteUInt32BE(ms, dataOffset);
            WriteUInt32BE(ms, numNodes);
            if (numNodes == 0)
            {
                WriteUInt32BE(ms, numBlocks);
            }
            ms.Write(trailingBytes);
            return ms.ToArray();
        }

        private static byte[] BuildUnityArchiveV5WithRawTables(
            ulong firstBlockOffset,
            ulong[] nextBlockOffsets,
            (ulong FileOffset, uint Codec, uint Flag40)[] blockEntries,
            byte[] payload)
        {
            byte[] BuildMeta(uint dataOffset)
            {
                using var hdr = new MemoryStream();
                WriteUInt32BE(hdr, 5u);
                WriteNullTerminatedUtf8(hdr, "5.x.x");
                WriteNullTerminatedUtf8(hdr, "5.3.0f1");
                hdr.Write(new byte[16]);
                WriteUInt32BE(hdr, 0u);
                WriteUInt32BE(hdr, 0u);
                WriteUInt32BE(hdr, (uint)(hdr.Position + 4));
                WriteUInt32BE(hdr, dataOffset);
                WriteUInt32BE(hdr, 0u); // numNodes
                WriteUInt32BE(hdr, (uint)nextBlockOffsets.Length);
                WriteUInt64BE(hdr, firstBlockOffset);
                foreach (ulong next in nextBlockOffsets) WriteUInt64BE(hdr, next);
                foreach (var entry in blockEntries)
                {
                    WriteUInt64BE(hdr, entry.FileOffset);
                    WriteUInt32BE(hdr, entry.Codec);
                    WriteUInt32BE(hdr, entry.Flag40);
                }
                return hdr.ToArray();
            }

            byte[] dummy = BuildMeta(0u);
            uint dataOffset = (uint)(21 + dummy.Length);
            using var ms = new MemoryStream();
            ms.Write("UnityArchive\0"u8);
            WriteInt64BE(ms, 21L);
            ms.Write(BuildMeta(dataOffset));
            ms.Write(payload);
            return ms.ToArray();
        }

        private static byte[] BuildUnityArchiveV6Plus(
            uint version,
            string unityVersion,
            string unityRevision,
            IReadOnlyList<(string Path, byte[] Data, uint Flags)> nodes,
            CompressionType blocksInfoCompression,
            uint blockCompression,
            int splitBlockSize = 65536,
            bool blocksInfoAtEnd = false)
        {
            byte[] combined;
            using (var cMs = new MemoryStream())
            {
                foreach (var n in nodes) cMs.Write(n.Data);
                combined = cMs.ToArray();
            }

            var blocks = new List<(uint UncompSize, uint CompSize, ushort Flags, long Offset, byte[] Bytes)>();
            using var payloadMs = new MemoryStream();
            long runningOffset = 0;
            for (int i = 0; i < combined.Length; i += splitBlockSize)
            {
                int len = Math.Min(splitBlockSize, combined.Length - i);
                byte[] slice = combined.AsSpan(i, len).ToArray();
                byte[] comp = CompressBlock(slice, blockCompression);
                blocks.Add(((uint)len, (uint)comp.Length, (ushort)blockCompression, runningOffset, comp));
                payloadMs.Write(comp);
                runningOffset += comp.Length;
            }
            byte[] payloadBytes = payloadMs.ToArray();

            using var biMs = new MemoryStream();
            biMs.Write(new byte[16]);
            WriteInt32BE(biMs, blocks.Count);
            foreach (var b in blocks)
            {
                WriteUInt32BE(biMs, b.UncompSize);
                WriteUInt32BE(biMs, b.CompSize);
                WriteUInt16BE(biMs, b.Flags);
                if (version == 9)
                {
                    WriteInt64BE(biMs, b.Offset);
                }
            }
            WriteInt32BE(biMs, nodes.Count);
            long nodeCursor = 0;
            foreach (var n in nodes)
            {
                WriteInt64BE(biMs, nodeCursor);
                WriteInt64BE(biMs, n.Data.Length);
                WriteUInt32BE(biMs, n.Flags);
                WriteNullTerminatedUtf8(biMs, n.Path);
                nodeCursor += n.Data.Length;
            }
            byte[] rawBi = biMs.ToArray();
            byte[] compBi = CompressBlock(rawBi, (uint)blocksInfoCompression);

            ArchiveFlags flags = ArchiveFlags.BlocksAndDirectoryInfoCombined | (ArchiveFlags)blocksInfoCompression;
            if (blocksInfoAtEnd)
            {
                flags |= ArchiveFlags.BlocksInfoAtTheEnd;
            }

            using var prefixMs = new MemoryStream();
            WriteNullTerminatedUtf8(prefixMs, "UnityArchive");
            WriteUInt32BE(prefixMs, version);
            WriteNullTerminatedUtf8(prefixMs, unityVersion);
            WriteNullTerminatedUtf8(prefixMs, unityRevision);
            long sizePos = prefixMs.Position;
            WriteInt64BE(prefixMs, 0L);
            WriteUInt32BE(prefixMs, (uint)compBi.Length);
            WriteUInt32BE(prefixMs, (uint)rawBi.Length);
            WriteUInt32BE(prefixMs, (uint)flags);
            if (version >= 7)
            {
                while ((prefixMs.Position & 15) != 0) prefixMs.WriteByte(0);
            }

            if (blocksInfoAtEnd)
            {
                prefixMs.Write(payloadBytes);
                prefixMs.Write(compBi);
            }
            else
            {
                prefixMs.Write(compBi);
                prefixMs.Write(payloadBytes);
            }

            byte[] finalBytes = prefixMs.ToArray();
            BinaryPrimitives.WriteInt64BigEndian(finalBytes.AsSpan((int)sizePos, 8), finalBytes.LongLength);
            return finalBytes;
        }

        private static byte[] BuildUnityFsV9WithExplicitOutOfBoundsBlockOffset()
        {
            using var biMs = new MemoryStream();
            biMs.Write(new byte[16]);
            WriteInt32BE(biMs, 1);
            WriteUInt32BE(biMs, 64u);
            WriteUInt32BE(biMs, 64u);
            WriteUInt16BE(biMs, 0);
            WriteInt64BE(biMs, 200L);
            WriteInt32BE(biMs, 0);
            byte[] bi = biMs.ToArray();

            using var ms = new MemoryStream();
            WriteNullTerminatedUtf8(ms, "UnityArchive");
            WriteUInt32BE(ms, 9u);
            WriteNullTerminatedUtf8(ms, "5.x.x");
            WriteNullTerminatedUtf8(ms, "6000.0.0f1");
            long sizePos = ms.Position;
            WriteInt64BE(ms, 0L);
            WriteUInt32BE(ms, (uint)bi.Length);
            WriteUInt32BE(ms, (uint)bi.Length);
            WriteUInt32BE(ms, (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined);
            while ((ms.Position & 15) != 0) ms.WriteByte(0);
            ms.Write(bi);
            ms.Write(new byte[64]);
            byte[] finalBytes = ms.ToArray();
            BinaryPrimitives.WriteInt64BigEndian(finalBytes.AsSpan((int)sizePos, 8), finalBytes.LongLength);
            return finalBytes;
        }

        private static byte[] CompressBlock(byte[] raw, uint codec)
        {
            return codec switch
            {
                0u => raw,
                (uint)CompressionType.Lz4 => EncodeLz4(raw, LZ4Level.L00_FAST),
                (uint)CompressionType.Lz4HC => EncodeLz4(raw, LZ4Level.L09_HC),
                (uint)CompressionType.Lzma => EncodeLzma(raw),
                5u => EncodeZstd(raw),
                _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, "Unsupported test codec.")
            };
        }

        private static byte[] EncodeLz4(byte[] raw, LZ4Level level)
        {
            var dst = new byte[LZ4Codec.MaximumOutputSize(raw.Length)];
            int written = LZ4Codec.Encode(raw, dst, level);
            Assert.True(written > 0);
            return dst.AsSpan(0, written).ToArray();
        }

        private static byte[] EncodeLzma(byte[] raw)
        {
            using var input = new MemoryStream(raw, writable: false);
            using var output = new MemoryStream();
            using var encoder = new SevenZip.Compression.LZMA.Encoder();
            encoder.Configure(dictionarySize: 1 << 16, lc: 3, lp: 0, pb: 2, numFastBytes: 32, writeEndMarker: false);
            encoder.WriteCoderProperties(output);
            encoder.Code(input, output, raw.Length, -1, progress: null);
            return output.ToArray();
        }

        private static byte[] EncodeZstd(byte[] raw)
        {
            var dst = new byte[checked((int)ZstandardEncoder.GetMaxCompressedLength(raw.Length))];
            Assert.True(ZstandardEncoder.TryCompress(raw, dst, out int written, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2));
            return dst.AsSpan(0, written).ToArray();
        }

        private static byte[] ReadAll(Stream stream)
        {
            stream.Position = 0;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        private static byte[] CreatePatternBytes(int length, int seed)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                data[i] = (byte)(((i % 29) * 13 + seed * 17 + (i / 256)) & 0xFF);
            }
            return data;
        }

        private static string CreateTempDir(string suffix)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"AssetStudio_UnityArchive_{suffix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDirectory(string dir)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }

        private static void WriteNullTerminatedUtf8(Stream stream, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            stream.Write(bytes, 0, bytes.Length);
            stream.WriteByte(0);
        }

        private static void WriteUInt16BE(Stream stream, ushort value)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, value);
            stream.Write(b);
        }

        private static void WriteInt32BE(Stream stream, int value)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(b, value);
            stream.Write(b);
        }

        private static void WriteUInt32BE(Stream stream, uint value)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, value);
            stream.Write(b);
        }

        private static void WriteInt64BE(Stream stream, long value)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(b, value);
            stream.Write(b);
        }

        private static void WriteUInt64BE(Stream stream, ulong value)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(b, value);
            stream.Write(b);
        }
    }
}
