#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Live2D;
using K4os.Compression.LZ4;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests
{
    [CollectionDefinition("CoreMediaPoolIsolated", DisableParallelization = true)]
    public sealed class CoreMediaPoolIsolatedCollection
    {
    }

    [Collection("CoreMediaPoolIsolated")]
    public sealed class CorpusCoreMediaLive2DTests : IDisposable
    {
        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "AssetStudioCoreMediaLive2DTests", Guid.NewGuid().ToString("N"));

        public CorpusCoreMediaLive2DTests()
        {
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }
            }
            catch
            {
            }
        }

        [Fact]
        public void LazyLoadFolder_UsesLazyBlockDecompressionAndAvoidsEagerResourceBlockReads()
        {
            var folder = Path.Combine(_tempRoot, "lazy-folder");
            Directory.CreateDirectory(folder);

            var sfBytes = SyntheticSerializedFile.BuildTextAssets([(11, "greeting", "hello lazy blocks")], out _);
            var resBytes = CreateCompressibleBytes(512 * 1024, seed: 17);
            var bundleBytes = BuildUnityFsV6Bundle(
                [
                    ("CAB-lazy01", sfBytes, 4u),
                    ("CAB-lazy01.resS", resBytes, 0u)
                ],
                CompressionType.Lz4,
                CompressionType.Lz4,
                splitBlockSize: 64 * 1024);

            File.WriteAllBytes(Path.Combine(folder, "sample.bundle"), bundleBytes);

            using (var manager = new AssetsManager { LazyLoading = true })
            {
                manager.LoadFolder(folder);

                Assert.Single(manager.assetsFileList);
                var lazyStream = Assert.Single(manager.bundleStreams.OfType<UnityFsBlockStream>());
                Assert.True(lazyStream.BlockCount >= 8);
                Assert.True(
                    lazyStream.DecompressedBlockReadCount < lazyStream.BlockCount,
                    $"Expected lazy folder load to avoid eagerly decompressing all {lazyStream.BlockCount} blocks, but read {lazyStream.DecompressedBlockReadCount}.");

                var sf = manager.assetsFileList[0];
                var rr = new ResourceReader("CAB-lazy01.resS", sf, 1024, 256);
                Assert.Equal(resBytes.AsSpan(1024, 256).ToArray(), rr.GetData());
            }

            using (var manager2 = new AssetsManager { LazyLoading = true })
            {
                var result = manager2.LoadFolderWithResult(folder);
                Assert.Equal(AssetOperationStatus.Succeeded, result.Status);
                Assert.Equal(1, result.Value);
                Assert.Single(manager2.bundleStreams.OfType<UnityFsBlockStream>());
            }
        }

        [Fact]
        public void MultiBundleLazyPool_BoundsOpenHandlesAndGlobalCacheForLz4LzmaAndWrappedStreams()
        {
            int originalMaxHandles = BundleFile.MaxPooledLazyFileHandles;
            long originalGlobalMaxBytes = UnityFsBlockStream.GlobalMaxCachedBytes;

            try
            {
                BundleFile.MaxPooledLazyFileHandles = 12;
                UnityFsBlockStream.GlobalMaxCachedBytes = 512 * 1024;

                var folder = Path.Combine(_tempRoot, "multi-bundle-pool");
                Directory.CreateDirectory(folder);

                var expectedPayloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < 30; i++)
                {
                    string cab = $"CAB-lz4-{i:D3}";
                    string resName = $"{cab}.resS";
                    var sfBytes = SyntheticSerializedFile.BuildTextAssets([(100 + i, $"item_{i}", $"payload_{i}")], out _);
                    var resBytes = CreateCompressibleBytes(256 * 1024, seed: (byte)(i + 1));
                    expectedPayloads[cab] = resBytes;

                    var bundleBytes = BuildUnityFsV6Bundle(
                        [(cab, sfBytes, 4u), (resName, resBytes, 0u)],
                        CompressionType.Lz4,
                        CompressionType.Lz4,
                        splitBlockSize: 64 * 1024);
                    File.WriteAllBytes(Path.Combine(folder, $"b_lz4_{i:D3}.bundle"), bundleBytes);
                }

                for (int i = 0; i < 6; i++)
                {
                    string cab = $"CAB-lzma-{i:D3}";
                    string resName = $"{cab}.resS";
                    var sfBytes = SyntheticSerializedFile.BuildTextAssets([(200 + i, $"lzma_{i}", $"lzma_payload_{i}")], out _);
                    var resBytes = CreateCompressibleBytes(192 * 1024, seed: (byte)(80 + i));
                    expectedPayloads[cab] = resBytes;

                    var bundleBytes = BuildUnityFsV6Bundle(
                        [(cab, sfBytes, 4u), (resName, resBytes, 0u)],
                        CompressionType.Lz4,
                        CompressionType.Lzma,
                        splitBlockSize: 256 * 1024);
                    File.WriteAllBytes(Path.Combine(folder, $"b_lzma_{i:D3}.bundle"), bundleBytes);
                }

                using (var manager = new AssetsManager { LazyLoading = true })
                {
                    manager.LoadFolder(folder);
                    Assert.Equal(36, manager.assetsFileList.Count);
                    Assert.Equal(36, manager.bundleStreams.OfType<UnityFsBlockStream>().Count());
                    Assert.True(BundleFile.ActivePooledFileHandleCount <= 12,
                        $"Expected <= 12 pooled handles after load, observed {BundleFile.ActivePooledFileHandleCount}.");

                    // Read from all 36 bundles (triggers handle eviction/reopen and global LRU eviction).
                    Parallel.ForEach(manager.assetsFileList, new ParallelOptions { MaxDegreeOfParallelism = 4 }, sf =>
                    {
                        var expected = expectedPayloads[sf.fileName];
                        var rr = new ResourceReader($"{sf.fileName}.resS", sf, 4096, 1024);
                        var actual = rr.GetData();
                        Assert.Equal(expected.AsSpan(4096, 1024).ToArray(), actual);
                    });

                    Assert.True(BundleFile.ActivePooledFileHandleCount <= 12,
                        $"Expected <= 12 pooled handles after concurrent reads, observed {BundleFile.ActivePooledFileHandleCount}.");

                    // Verify resident cache stays far below total ~9 MB of touched blocks.
                    Assert.True(UnityFsBlockStream.GlobalCachedBytes <= 2L * 1024 * 1024,
                        $"Expected bounded global block cache, observed {UnityFsBlockStream.GlobalCachedBytes:N0} bytes.");
                }

                Assert.Equal(0, BundleFile.ActivePooledFileHandleCount);
                Assert.Equal(0, UnityFsBlockStream.GlobalCachedBytes);

                // Verify transform-wrapped FileStreams (e.g. XorTransformStream) also use the bounded handle pool.
                var wrappedBundles = new List<BundleFile>();
                try
                {
                    byte[] xorKey = [0x5A, 0xA5, 0x3C, 0xC3];
                    for (int i = 0; i < 20; i++)
                    {
                        var sfBytes = SyntheticSerializedFile.BuildTextAssets([(300 + i, $"xor_{i}", $"xor_body_{i}")], out _);
                        var rawBundle = BuildUnityFsV6Bundle(
                            [($"CAB-xor-{i:D2}", sfBytes, 4u)],
                            CompressionType.Lz4,
                            CompressionType.Lz4,
                            splitBlockSize: 64 * 1024);
                        for (int b = 0; b < rawBundle.Length; b++)
                        {
                            rawBundle[b] ^= xorKey[b % xorKey.Length];
                        }

                        var path = Path.Combine(folder, $"wrapped_{i:D2}.bundle");
                        File.WriteAllBytes(path, rawBundle);

                        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var xorStream = new XorTransformStream(fs, xorKey);
                        using var reader = FileReader.OpenPlain(path, xorStream);
                        var bundle = new BundleFile(reader, decompressionCache: null, allowParallelDecompression: true, lowMemoryThresholdOverride: null, serializedFilesOnly: false, lazyBlockDecompression: true);
                        Assert.True(bundle.UsedLazyBlockDecompression);
                        wrappedBundles.Add(bundle);

                        byte[] probe = new byte[16];
                        int read = bundle.fileList[0].stream.Read(probe, 0, probe.Length);
                        Assert.Equal(16, read);
                        Assert.Equal(sfBytes.AsSpan(0, 16).ToArray(), probe);
                    }

                    Assert.True(BundleFile.ActivePooledFileHandleCount <= 12,
                        $"Expected <= 12 pooled handles across wrapped bundles, observed {BundleFile.ActivePooledFileHandleCount}.");
                }
                finally
                {
                    foreach (var bundle in wrappedBundles)
                    {
                        bundle.Dispose();
                    }
                }

                Assert.Equal(0, BundleFile.ActivePooledFileHandleCount);
                Assert.Equal(0, UnityFsBlockStream.GlobalCachedBytes);
            }
            finally
            {
                BundleFile.MaxPooledLazyFileHandles = originalMaxHandles;
                UnityFsBlockStream.GlobalMaxCachedBytes = originalGlobalMaxBytes;
            }
        }

        [Fact]
        public void CorruptLz4BundleBurst_ReleasesResourcesAndCoalescesRepeatedDiagnostics()
        {
            var folder = Path.Combine(_tempRoot, "corrupt-lz4-burst");
            Directory.CreateDirectory(folder);

            byte[] corruptBundle = BuildCorruptLz4BlocksInfoBundle();
            for (int i = 0; i < 320; i++)
            {
                File.WriteAllBytes(Path.Combine(folder, $"corrupt_{i:D4}.bundle"), corruptBundle);
            }

            using var manager = new AssetsManager { LazyLoading = true };
            var result = manager.LoadFolderWithResult(folder);

            Assert.Equal(AssetOperationStatus.Failed, result.Status);
            Assert.Equal(0, result.Value);
            Assert.Empty(manager.assetsFileList);
            Assert.Empty(manager.bundleStreams);
            Assert.Equal(0, BundleFile.ActivePooledFileHandleCount);

            // Identical errors are bounded/coalesced with a summary warning rather than retaining all 320 duplicates.
            Assert.True(manager.Diagnostics.Count <= 260,
                $"Expected coalesced diagnostics <= 260 for 320 identical failures, observed {manager.Diagnostics.Count}.");
            Assert.Contains(manager.Diagnostics, d => d.Severity == AssetDiagnosticSeverity.Warning
                && d.Message.Contains("suppressed", StringComparison.OrdinalIgnoreCase));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void BundleScopedResourceLookup_ResolvesCollidingResourceNamesFromOwningBundle(bool lazyLoading)
        {
            var folder = Path.Combine(_tempRoot, $"scoped-resource-{lazyLoading}");
            Directory.CreateDirectory(folder);

            byte[] resourceA = CreateDeterministicBytes(1024, seed: 31);
            byte[] resourceB = CreateDeterministicBytes(256, seed: 97);

            var sfA = SyntheticSerializedFile.BuildTextAssets([(1, "alpha", "from_a")], out _);
            var sfB = SyntheticSerializedFile.BuildTextAssets([(2, "beta", "from_b")], out _);

            var bundleA = BuildUnityFsV6Bundle(
                [("CAB-alpha", sfA, 4u), ("CAB-shared.resource", resourceA, 0u)],
                CompressionType.Lz4,
                CompressionType.Lz4,
                splitBlockSize: 64 * 1024);
            var bundleB = BuildUnityFsV6Bundle(
                [("CAB-beta", sfB, 4u), ("CAB-shared.resource", resourceB, 0u)],
                CompressionType.Lz4,
                CompressionType.Lz4,
                splitBlockSize: 64 * 1024);

            Directory.CreateDirectory(Path.Combine(folder, "variant_a"));
            Directory.CreateDirectory(Path.Combine(folder, "variant_b"));
            File.WriteAllBytes(Path.Combine(folder, "variant_a", "pack.bundle"), bundleA);
            File.WriteAllBytes(Path.Combine(folder, "variant_b", "pack.bundle"), bundleB);

            using var manager = new AssetsManager { LazyLoading = lazyLoading };
            manager.LoadFolder(folder);

            var fileA = Assert.Single(manager.assetsFileList, f => f.fileName == "CAB-alpha");
            var fileB = Assert.Single(manager.assetsFileList, f => f.fileName == "CAB-beta");

            // Reading near the end of resourceA (beyond resourceB's 256-byte length) must succeed from bundle A.
            var readerA = new ResourceReader("archive:/CAB-alpha/CAB-shared.resource", fileA, 512, 256);
            Assert.Equal(resourceA.AsSpan(512, 256).ToArray(), readerA.GetData());

            // Reading offset 0 of resourceB must return bundle B's exact bytes, not bundle A's.
            var readerB = new ResourceReader("archive:/CAB-beta/CAB-shared.resource", fileB, 0, 128);
            Assert.Equal(resourceB.AsSpan(0, 128).ToArray(), readerB.GetData());
        }

        [Fact]
        public void UnityAudioDecoder_DecodesNativeRiffWavePcmAndImaAdpcmAndNativeOggS()
        {
            // 1) Native RIFF/WAVE PCM pass-through
            short[] sourceSamples = new short[128];
            for (int i = 0; i < sourceSamples.Length; i++)
            {
                sourceSamples[i] = (short)(Math.Sin(i * 0.25) * 16000);
            }
            byte[] nativePcmWav = BuildPcmWav(sourceSamples, sampleRate: 44100, channels: 1);
            byte[]? decodedPcmWav = UnityAudioDecoder.ConvertToWav(nativePcmWav);
            Assert.NotNull(decodedPcmWav);
            Assert.Equal(nativePcmWav, decodedPcmWav);

            // 2) Native RIFF/WAVE IMA-ADPCM (mono and stereo)
            foreach (int channels in new[] { 1, 2 })
            {
                byte[] imaWav = BuildWavImaAdpcm(sampleRate: 22050, channels: channels, blockCount: 2);
                byte[]? decodedIma = UnityAudioDecoder.ConvertToWav(imaWav);
                Assert.NotNull(decodedIma);
                Assert.True(decodedIma!.Length > 44);
                Assert.Equal("RIFF", Encoding.ASCII.GetString(decodedIma, 0, 4));
                Assert.Equal("WAVE", Encoding.ASCII.GetString(decodedIma, 8, 4));
                Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(decodedIma.AsSpan(20, 2))); // PCM
                Assert.Equal((ushort)channels, BinaryPrimitives.ReadUInt16LittleEndian(decodedIma.AsSpan(22, 2)));
                Assert.Equal(22050u, BinaryPrimitives.ReadUInt32LittleEndian(decodedIma.AsSpan(24, 4)));

                bool hasNonZeroSample = false;
                for (int off = 44; off + 2 <= decodedIma.Length; off += 2)
                {
                    if (BinaryPrimitives.ReadInt16LittleEndian(decodedIma.AsSpan(off, 2)) != 0)
                    {
                        hasNonZeroSample = true;
                        break;
                    }
                }
                Assert.True(hasNonZeroSample);
            }

            // 3) Native OggS stream pass-through
            byte[] nativeOgg = new byte[64];
            "OggS"u8.CopyTo(nativeOgg);
            nativeOgg[4] = 0;
            nativeOgg[5] = 2; // BOS
            for (int i = 6; i < nativeOgg.Length; i++) nativeOgg[i] = (byte)(i * 3);
            byte[]? decodedOgg = UnityAudioDecoder.ConvertToOgg(nativeOgg);
            Assert.NotNull(decodedOgg);
            Assert.Equal(nativeOgg, decodedOgg);

            Assert.True(UnityAudioDecoder.TryDecode(nativeOgg, 0, out var tryOgg, out var ext));
            Assert.Equal(".ogg", ext);
            Assert.Equal(nativeOgg, tryOgg);
        }

        [Fact]
        public void SerializedFile_SanitizesEmbeddedControlCharactersInUnityVersion()
        {
            byte[] sfBytes = BuildSerializedFileWithVersion("2022.3.62t19\n2");
            using var ms = new MemoryStream(sfBytes);
            using var reader = FileReader.OpenPlain("version_test.assets", ms);
            using var manager = new AssetsManager();

            var sf = new SerializedFile(reader, manager);

            Assert.Equal("2022.3.62t19", sf.unityVersion);
            Assert.DoesNotContain('\n', sf.unityVersion);
            Assert.DoesNotContain('\r', sf.unityVersion);
            Assert.Equal(new[] { 2022, 3, 62, 19 }, sf.version);

            sf.SetVersion("  6000.3.18f1\r\n9  ");
            Assert.Equal("6000.3.18f1", sf.unityVersion);
            Assert.Equal(new[] { 6000, 3, 18, 1 }, sf.version);
        }

        [Fact]
        public void Live2D_FlatSectionTableMoc3AndLazyDiscovery_DecodeDrawablesParametersWithoutMutationError()
        {
            byte[] flatMoc3 = BuildSyntheticFlatCubism3Moc3();

            Assert.True(CubismMoc3ModelReader.TryReadModel(flatMoc3, out var modelData, out var err), err);
            Assert.NotNull(modelData);
            Assert.Single(modelData!.Parts);
            Assert.Equal(2, modelData.Parameters.Count);
            Assert.Equal("ParamAngleX", modelData.Parameters[0].Id);
            Assert.Equal("ParamMouthOpenY", modelData.Parameters[1].Id);
            Assert.Single(modelData.Drawables);
            Assert.Equal("ArtMesh0", modelData.Drawables[0].Id);
            Assert.Equal(4, modelData.Drawables[0].VertexCount);
            Assert.Equal(8, modelData.Drawables[0].Positions.Length);
            Assert.Equal(6, modelData.Drawables[0].Indices.Length);
            Assert.Equal(8, modelData.Drawables[0].Uvs.Length);
            Assert.True(modelData.Drawables[0].DefaultOpacity > 0.5f);

            using var texBitmap = new SKBitmap(16, 16, SKColorType.Rgba8888, SKAlphaType.Premul);
            texBitmap.Erase(new SKColor(220, 70, 40, 255));
            var pose = Live2DInteractiveEvaluator.EvaluatePose(modelData, null, 0.0, null);
            using var rendered = Live2DInteractiveEvaluator.RenderFrame(modelData, new[] { texBitmap }, pose, 128, 128);
            Assert.NotNull(rendered);
            bool foundCharacterPixel = false;
            foreach (var px in rendered.Pixels)
            {
                if (px.Red > 150 && px.Green < 120 && px.Blue < 100 && px.Alpha > 200)
                {
                    foundCharacterPixel = true;
                    break;
                }
            }
            Assert.True(foundCharacterPixel, "Expected flat-table .moc3 model render to draw textured mesh pixels.");

            // Build a lazy SerializedFile containing:
            //  - AssetBundle (pathId=1) referencing MonoBehaviour (pathId=2) and Texture2D (pathId=3)
            //  - Stripped-TypeTree MonoBehaviour (pathId=2) with length-prefixed MOC3 payload
            //  - Texture2D (pathId=3)
            byte[] lazySfBytes = BuildSyntheticLazyLive2DSerializedFile(flatMoc3);
            using var sfStream = new MemoryStream(lazySfBytes);
            using var sfReader = FileReader.OpenPlain("live2d_lazy.assets", sfStream);
            using var manager = new AssetsManager { LazyLoading = true };
            var sf = new SerializedFile(sfReader, manager);

            // Simulate lazy loading state: only AssetBundle materialized in sf.Objects; MonoBehaviour & Texture2D are lazy.
            var abInfo = Assert.Single(sf.m_Objects, o => ClassIDTypeHelper.FromClassId(o.classID) == ClassIDType.AssetBundle);
            using (var abReader = sf.reader.Clone())
            {
                var abObj = AssetsManager.CreateObjectFromReader(new ObjectReader(abReader, sf, abInfo));
                Assert.NotNull(abObj);
                sf.AddObject(abObj!);
            }
            Assert.True(sf.Objects.Count < sf.m_Objects.Count);

            // DiscoverModels must NOT throw InvalidOperationException when AssetBundle.TryGet mutates sf.Objects,
            // and must recover the raw MOC3 payload from the stripped-TypeTree MonoBehaviour!
            var discovered = Live2DPreviewDiscoveryService.DiscoverModels(new[] { sf });
            try
            {
                var modelBundle = Assert.Single(discovered);
                Assert.Single(modelBundle.Model.Drawables);
                Assert.Equal(2, modelBundle.Model.Parameters.Count);
                Assert.Single(modelBundle.Textures);
            }
            finally
            {
                foreach (var item in discovered)
                {
                    item.Dispose();
                }
            }
        }

        [Theory]
        [InlineData("single6")]
        [InlineData("padded6")]
        [InlineData("sequential6")]
        public void CrunchedCubemap_DecodesAllSixFacesAccuratelyAcrossContainerLayouts(string layout)
        {
            // Distinct RGB565 solid colors for each of the 6 cubemap faces (+X, -X, +Y, -Y, +Z, -Z).
            (byte R, byte G, byte B)[] faceColors =
            [
                (248, 0, 0),     // +X Red
                (0, 252, 0),     // -X Green
                (0, 0, 248),     // +Y Blue
                (248, 252, 0),   // -Y Yellow
                (0, 252, 248),   // +Z Cyan
                (248, 0, 248)    // -Z Magenta
            ];

            byte[] payload;
            if (layout == "single6")
            {
                payload = BuildSyntheticUnityCrunchDxt1(8, 8, faceColors);
            }
            else if (layout == "padded6")
            {
                byte[] single = BuildSyntheticUnityCrunchDxt1(8, 8, faceColors);
                payload = new byte[single.Length * 6];
                Buffer.BlockCopy(single, 0, payload, 0, single.Length);
                Array.Fill(payload, (byte)0xCD, single.Length, payload.Length - single.Length);
            }
            else
            {
                using var ms = new MemoryStream();
                for (int f = 0; f < 6; f++)
                {
                    byte[] faceBlob = BuildSyntheticUnityCrunchDxt1(8, 8, [faceColors[f]]);
                    ms.Write(faceBlob, 0, faceBlob.Length);
                }
                payload = ms.ToArray();
            }

            var cubemap = CreateSyntheticCubemap(8, 8, TextureFormat.DXT1Crunched, mipCount: 1, payload);
            var converter = Texture2DArrayConverter.FromCubemap(cubemap);

            Assert.True(converter.IsCubemap);
            Assert.True(converter.IsFormatSupported);
            Assert.False(converter.IsTruncated);
            Assert.Equal(6, converter.SliceCount);

            var allFaces = converter.ConvertAllSlicesToImages(flip: true);
            try
            {
                Assert.Equal(6, allFaces.Count);
                for (int f = 0; f < 6; f++)
                {
                    using var singleFace = converter.ConvertSliceToImage(f, flip: true);
                    Assert.NotNull(singleFace);
                    Assert.Equal(8, singleFace!.Width);
                    Assert.Equal(8, singleFace.Height);
                    Assert.Equal(8, allFaces[f].Width);
                    Assert.Equal(8, allFaces[f].Height);

                    var expected = faceColors[f];
                    var actualSingle = singleFace.GetPixel(4, 4);
                    var actualBatch = allFaces[f].GetPixel(4, 4);

                    Assert.InRange(Math.Abs(actualSingle.Red - expected.R), 0, 8);
                    Assert.InRange(Math.Abs(actualSingle.Green - expected.G), 0, 8);
                    Assert.InRange(Math.Abs(actualSingle.Blue - expected.B), 0, 8);
                    Assert.Equal(actualSingle, actualBatch);
                }
            }
            finally
            {
                foreach (var bmp in allFaces)
                {
                    bmp.Dispose();
                }
            }
        }

        // =========================================================================
        // Synthetic Fixture Builders (100% self-contained, zero external dependencies)
        // =========================================================================

        private static byte[] CreateCompressibleBytes(int length, byte seed)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                data[i] = (byte)(((i / 64) + seed + (i & 3)) & 0xFF);
            }
            return data;
        }

        private static byte[] CreateDeterministicBytes(int length, byte seed)
        {
            var data = new byte[length];
            uint state = (uint)(seed * 2654435761u + 1u);
            for (int i = 0; i < length; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                data[i] = (byte)(state & 0xFF);
            }
            return data;
        }

        private static byte[] BuildUnityFsV6Bundle(
            (string Path, byte[] Payload, uint Flags)[] nodes,
            CompressionType blocksInfoCompression,
            CompressionType blockCompression,
            int splitBlockSize)
        {
            using var rawBlocks = new MemoryStream();
            var nodeOffsets = new (string Path, long Offset, long Size, uint Flags)[nodes.Length];
            for (int i = 0; i < nodes.Length; i++)
            {
                long offset = rawBlocks.Position;
                rawBlocks.Write(nodes[i].Payload, 0, nodes[i].Payload.Length);
                nodeOffsets[i] = (nodes[i].Path, offset, nodes[i].Payload.Length, nodes[i].Flags);
            }

            byte[] uncompressedStream = rawBlocks.ToArray();
            var blocks = new List<(uint UncompressedSize, uint CompressedSize, ushort Flags, byte[] Data)>();

            if (blockCompression == CompressionType.Lzma)
            {
                byte[] compressed = CompressLzma(uncompressedStream);
                blocks.Add(((uint)uncompressedStream.Length, (uint)compressed.Length, (ushort)CompressionType.Lzma, compressed));
            }
            else
            {
                int pos = 0;
                while (pos < uncompressedStream.Length)
                {
                    int len = Math.Min(splitBlockSize, uncompressedStream.Length - pos);
                    var slice = uncompressedStream.AsSpan(pos, len);
                    byte[] encoded = EncodeBlock(slice, blockCompression);
                    blocks.Add(((uint)len, (uint)encoded.Length, (ushort)blockCompression, encoded));
                    pos += len;
                }
            }

            byte[] uncompressedBlocksInfo;
            using (var biMs = new MemoryStream())
            using (var biBw = new BinaryWriter(biMs))
            {
                biBw.Write(new byte[16]); // hash
                WriteInt32BE(biBw, blocks.Count);
                foreach (var b in blocks)
                {
                    WriteUInt32BE(biBw, b.UncompressedSize);
                    WriteUInt32BE(biBw, b.CompressedSize);
                    WriteUInt16BE(biBw, b.Flags);
                }
                WriteInt32BE(biBw, nodeOffsets.Length);
                foreach (var n in nodeOffsets)
                {
                    WriteInt64BE(biBw, n.Offset);
                    WriteInt64BE(biBw, n.Size);
                    WriteUInt32BE(biBw, n.Flags);
                    biBw.Write(Encoding.UTF8.GetBytes(n.Path));
                    biBw.Write((byte)0);
                }
                biBw.Flush();
                uncompressedBlocksInfo = biMs.ToArray();
            }

            byte[] compressedBlocksInfo = EncodeBlock(uncompressedBlocksInfo, blocksInfoCompression);
            uint flags = (uint)blocksInfoCompression | (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined;

            using var outMs = new MemoryStream();
            using var bw = new BinaryWriter(outMs);
            bw.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
            WriteUInt32BE(bw, 6);
            bw.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
            bw.Write(Encoding.ASCII.GetBytes("2022.3.20f1\0"));
            long sizeFieldPos = outMs.Position;
            WriteInt64BE(bw, 0);
            WriteUInt32BE(bw, (uint)compressedBlocksInfo.Length);
            WriteUInt32BE(bw, (uint)uncompressedBlocksInfo.Length);
            WriteUInt32BE(bw, flags);
            bw.Write(compressedBlocksInfo);
            foreach (var b in blocks)
            {
                bw.Write(b.Data);
            }
            bw.Flush();

            byte[] result = outMs.ToArray();
            BinaryPrimitives.WriteInt64BigEndian(result.AsSpan((int)sizeFieldPos, 8), result.Length);
            return result;
        }

        private static byte[] BuildCorruptLz4BlocksInfoBundle()
        {
            byte[] garbage = CreateDeterministicBytes(128, seed: 42);
            // Force invalid LZ4 sequence (literal length exceeds encoded block).
            garbage[0] = 0xFF;
            garbage[1] = 0xFF;

            uint flags = (uint)CompressionType.Lz4 | (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
            WriteUInt32BE(bw, 6);
            bw.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
            bw.Write(Encoding.ASCII.GetBytes("2022.3.20f1\0"));
            long sizePos = ms.Position;
            WriteInt64BE(bw, 0);
            WriteUInt32BE(bw, (uint)garbage.Length);
            WriteUInt32BE(bw, 512u);
            WriteUInt32BE(bw, flags);
            bw.Write(garbage);
            bw.Flush();
            byte[] bytes = ms.ToArray();
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan((int)sizePos, 8), bytes.Length);
            return bytes;
        }

        private static byte[] EncodeBlock(ReadOnlySpan<byte> input, CompressionType compression)
        {
            if (compression == CompressionType.None)
            {
                return input.ToArray();
            }

            if (compression is CompressionType.Lz4 or CompressionType.Lz4HC)
            {
                var level = compression == CompressionType.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
                var dst = new byte[LZ4Codec.MaximumOutputSize(input.Length)];
                int written = LZ4Codec.Encode(input, dst, level);
                return dst.AsSpan(0, written).ToArray();
            }

            throw new NotSupportedException($"Unsupported test compression {compression}");
        }

        private static byte[] CompressLzma(byte[] input)
        {
            using var outMs = new MemoryStream();
            var encoder = new MinimalLiteralLzmaEncoder(outMs);
            encoder.WriteBytes(input);
            encoder.Finish();
            return outMs.ToArray();
        }

        private sealed class MinimalLiteralLzmaEncoder
        {
            private const int DictionarySize = 1 << 20;
            private readonly Stream _output;
            private readonly ushort[] _isMatch = NewProbs(12 << 4);
            private readonly ushort[] _literals = NewProbs(0x300 << 3);
            private ulong _low;
            private uint _range = 0xFFFFFFFF;
            private long _cacheSize = 1;
            private byte _cache;
            private int _state;
            private byte _prevByte;
            private long _position;

            public MinimalLiteralLzmaEncoder(Stream output)
            {
                _output = output;
                _output.WriteByte((2 * 5 + 0) * 9 + 3); // lc=3, lp=0, pb=2
                Span<byte> dict = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(dict, DictionarySize);
                _output.Write(dict);
            }

            public void WriteBytes(byte[] data)
            {
                for (int i = 0; i < data.Length; i++)
                {
                    EncodeLiteral(data[i]);
                }
            }

            public void Finish()
            {
                for (int i = 0; i < 5; i++)
                {
                    ShiftLow();
                }
            }

            private void EncodeLiteral(byte value)
            {
                int posState = (int)(_position & 3);
                EncodeBit(_isMatch, (_state << 4) + posState, 0);
                int baseIndex = 0x300 * (_prevByte >> 5);
                int context = 1;
                for (int i = 7; i >= 0; i--)
                {
                    int bit = (value >> i) & 1;
                    EncodeBit(_literals, baseIndex + context, bit);
                    context = (context << 1) | bit;
                }
                _state = _state < 4 ? 0 : _state < 10 ? _state - 3 : _state - 6;
                _prevByte = value;
                _position++;
            }

            private void EncodeBit(ushort[] probs, int index, int bit)
            {
                uint prob = probs[index];
                uint bound = (_range >> 11) * prob;
                if (bit == 0)
                {
                    _range = bound;
                    probs[index] = (ushort)(prob + ((2048 - prob) >> 5));
                }
                else
                {
                    _low += bound;
                    _range -= bound;
                    probs[index] = (ushort)(prob - (prob >> 5));
                }
                while (_range < (1u << 24))
                {
                    _range <<= 8;
                    ShiftLow();
                }
            }

            private void ShiftLow()
            {
                if ((uint)_low < 0xFF000000u || (uint)(_low >> 32) == 1)
                {
                    byte carry = (byte)(_low >> 32);
                    byte pending = _cache;
                    do
                    {
                        _output.WriteByte((byte)(pending + carry));
                        pending = 0xFF;
                    }
                    while (--_cacheSize != 0);
                    _cache = (byte)((uint)_low >> 24);
                }
                _cacheSize++;
                _low = (uint)_low << 8;
            }

            private static ushort[] NewProbs(int count)
            {
                var p = new ushort[count];
                Array.Fill(p, (ushort)1024);
                return p;
            }
        }

        private static byte[] BuildPcmWav(short[] samples, int sampleRate, int channels)
        {
            int dataLen = samples.Length * 2;
            byte[] wav = new byte[44 + dataLen];
            "RIFF"u8.CopyTo(wav);
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), (uint)(36 + dataLen));
            "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28, 4), (uint)(sampleRate * channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), 16);
            "data"u8.CopyTo(wav.AsSpan(36, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), (uint)dataLen);
            for (int i = 0; i < samples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 2, 2), samples[i]);
            }
            return wav;
        }

        private static byte[] BuildWavImaAdpcm(int sampleRate, int channels, int blockCount)
        {
            int blockAlign = 36 * channels; // 4-byte header + 32 data bytes per channel = 65 samples/block
            int samplesPerBlock = 1 + ((blockAlign - 4 * channels) * 2) / channels;
            int dataLen = blockAlign * blockCount;
            uint totalFrames = (uint)(samplesPerBlock * blockCount);

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write("RIFF"u8);
            bw.Write(0u); // patched below
            bw.Write("WAVE"u8);

            // fmt chunk (20 bytes for IMA-ADPCM)
            bw.Write("fmt "u8);
            bw.Write(20u);
            bw.Write((ushort)0x0011); // WAVE_FORMAT_DVI_ADPCM
            bw.Write((ushort)channels);
            bw.Write((uint)sampleRate);
            bw.Write((uint)(sampleRate * blockAlign / samplesPerBlock));
            bw.Write((ushort)blockAlign);
            bw.Write((ushort)4); // bits per sample
            bw.Write((ushort)2); // cbSize
            bw.Write((ushort)samplesPerBlock);

            // fact chunk
            bw.Write("fact"u8);
            bw.Write(4u);
            bw.Write(totalFrames);

            // data chunk
            bw.Write("data"u8);
            bw.Write((uint)dataLen);
            for (int b = 0; b < blockCount; b++)
            {
                for (int c = 0; c < channels; c++)
                {
                    bw.Write((short)(1200 + b * 300 + c * 150)); // predictor
                    bw.Write((byte)20); // step index
                    bw.Write((byte)0);  // reserved
                }
                int payloadBytes = blockAlign - 4 * channels;
                for (int i = 0; i < payloadBytes; i++)
                {
                    bw.Write((byte)(0x3A ^ (i & 0xF)));
                }
            }
            bw.Flush();
            byte[] bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(bytes.Length - 8));
            return bytes;
        }

        private static byte[] BuildSerializedFileWithVersion(string rawVersion)
        {
            const int headerSize = 48;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes(rawVersion));
            bw.Write((byte)0);
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(false); // enableTypeTree
            bw.Write(0); // type count
            bw.Write(0); // object count
            bw.Write(0); // script types
            bw.Write(0); // externals
            bw.Write(0); // ref types
            bw.Write((byte)0); // user info
            uint metadataSize = (uint)(ms.Position - headerSize);
            while (ms.Position % 16 != 0) bw.Write((byte)0);
            long dataOffset = ms.Position;
            bw.Flush();

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 22u);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static byte[] BuildSyntheticFlatCubism3Moc3()
        {
            // Real Cubism 3/4/5 flat SectionOffsetTable layout (countInfoOff >= 64 + 80 * 4).
            const int sectionTableOffset = 64;
            const int tableSlots = 128;
            using var ms = new MemoryStream();
            ms.SetLength(sectionTableOffset + tableSlots * 4);
            ms.Position = sectionTableOffset + tableSlots * 4;
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

            uint[] slots = new uint[tableSlots];
            uint AlignAndMark()
            {
                while ((ms.Position & 3) != 0) bw.Write((byte)0);
                return (uint)ms.Position;
            }

            // [0] CountInfo (18 uint32s)
            slots[0] = AlignAndMark();
            bw.Write(1u); // [0] Parts = 1
            bw.Write(0u); // [1] Deformers
            bw.Write(0u); // [2] WarpDeformers
            bw.Write(0u); // [3] RotationDeformers
            bw.Write(1u); // [4] ArtMeshes = 1
            bw.Write(2u); // [5] Parameters = 2
            bw.Write(1u); // [6] PartKeyforms = 1
            bw.Write(0u); // [7] WarpDeformerKeyforms
            bw.Write(0u); // [8] RotationDeformerKeyforms
            bw.Write(1u); // [9] ArtMeshKeyforms = 1
            bw.Write(8u); // [10] KeyformPositions = 8 floats (4 vertices * 2)
            bw.Write(0u); // [11] ParameterBindingIndices
            bw.Write(0u); // [12] KeyformBindings
            bw.Write(0u); // [13] ParameterBindings
            bw.Write(0u); // [14] Keys
            bw.Write(8u); // [15] Uvs = 8 floats (4 vertices * 2)
            bw.Write(6u); // [16] VertexIndices = 6 uint16s
            bw.Write(0u); // [17] ArtMeshMasks

            // [1] CanvasInfo (ppu, originX, originY, width, height in pixel units)
            slots[1] = AlignAndMark();
            bw.Write(1000f);
            bw.Write(500f);
            bw.Write(500f);
            bw.Write(1000f);
            bw.Write(1000f);

            // [3] Parts.Ids (64 bytes each)
            slots[3] = AlignAndMark();
            WriteFixedAscii(bw, "Part0", 64);

            // [9] Parts.ParentPartIndices
            slots[9] = AlignAndMark();
            bw.Write(-1);

            // [33] ArtMeshes.Ids (64 bytes each)
            slots[33] = AlignAndMark();
            WriteFixedAscii(bw, "ArtMesh0", 64);

            // [34] ArtMeshes.KeyformBindingIndices
            slots[34] = AlignAndMark();
            bw.Write(0);

            // [35] ArtMeshes.KeyformSourcesBeginIndices
            slots[35] = AlignAndMark();
            bw.Write(0);

            // [36] ArtMeshes.KeyformSourcesCounts
            slots[36] = AlignAndMark();
            bw.Write(1);

            // [39] ArtMeshes.ParentPartIndices
            slots[39] = AlignAndMark();
            bw.Write(0);

            // [41] ArtMeshes.TextureNos
            slots[41] = AlignAndMark();
            bw.Write(0);

            // [42] ArtMeshes.DrawableFlags (1 byte per mesh)
            slots[42] = AlignAndMark();
            bw.Write((byte)0);

            // [43] ArtMeshes.VertexCounts
            slots[43] = AlignAndMark();
            bw.Write(4);

            // [44] ArtMeshes.UvSourcesBeginIndices (in floats)
            slots[44] = AlignAndMark();
            bw.Write(0);

            // [45] ArtMeshes.PositionIndexSourcesBeginIndices
            slots[45] = AlignAndMark();
            bw.Write(0);

            // [46] ArtMeshes.PositionIndexSourcesCounts
            slots[46] = AlignAndMark();
            bw.Write(6);

            // [50..53] Parameters: Ids, Max, Min, Default
            slots[50] = AlignAndMark();
            WriteFixedAscii(bw, "ParamAngleX", 64);
            WriteFixedAscii(bw, "ParamMouthOpenY", 64);

            slots[51] = AlignAndMark();
            bw.Write(30f);
            bw.Write(1f);

            slots[52] = AlignAndMark();
            bw.Write(-30f);
            bw.Write(0f);

            slots[53] = AlignAndMark();
            bw.Write(0f);
            bw.Write(0f);

            // [68] ArtMeshKeyforms.Opacities
            slots[68] = AlignAndMark();
            bw.Write(1.0f);

            // [69] ArtMeshKeyforms.DrawOrders
            slots[69] = AlignAndMark();
            bw.Write(500.0f);

            // [70] ArtMeshKeyforms.KeyformPositionSourcesBeginIndices (in floats)
            slots[70] = AlignAndMark();
            bw.Write(0);

            // [71] KeyformPositions (pixel units matching ppu=1000: [-350..350] -> [-0.35..0.35] canvas units)
            slots[71] = AlignAndMark();
            float[] positions = [-350f, -350f, 350f, -350f, 350f, 350f, -350f, 350f];
            foreach (float p in positions) bw.Write(p);

            // [78] Uvs (4 vertices * 2 floats)
            slots[78] = AlignAndMark();
            float[] uvs = [0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f];
            foreach (float uv in uvs) bw.Write(uv);

            // [79] VertexIndices (6 uint16s = 2 triangles)
            slots[79] = AlignAndMark();
            ushort[] indices = [0, 1, 2, 0, 2, 3];
            foreach (ushort idx in indices) bw.Write(idx);

            bw.Flush();
            byte[] moc = ms.ToArray();

            // Write 64-byte MOC3 header
            "MOC3"u8.CopyTo(moc);
            moc[4] = 3; // Cubism 4.0 (format version 3)
            moc[5] = 0; // little-endian
            for (int i = 0; i < tableSlots; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(moc.AsSpan(sectionTableOffset + i * 4, 4), slots[i]);
            }

            return moc;
        }

        private static byte[] BuildSyntheticLazyLive2DSerializedFile(byte[] mocBytes)
        {
            // Object 1: AssetBundle (classID 142) referencing MonoBehaviour (pathId=2) and Texture2D (pathId=3)
            byte[] abBlob;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                WriteAlignedString(bw, ms, "live2d_pack");
                bw.Write(0); // m_PreloadTable count
                bw.Write(2); // m_Container count
                WriteAlignedString(bw, ms, "assets/live2d/hero/hero.moc3.asset");
                bw.Write(0); // preloadIndex
                bw.Write(0); // preloadSize
                bw.Write(0); // PPtr m_FileID
                bw.Write(2L); // PPtr m_PathID (MonoBehaviour)

                WriteAlignedString(bw, ms, "assets/live2d/hero/texture_00.png");
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(3L); // PPtr m_PathID (Texture2D)

                // m_MainAsset AssetInfo
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0L);
                bw.Flush();
                abBlob = ms.ToArray();
            }

            // Object 2: Stripped-TypeTree MonoBehaviour (classID 114) containing length-prefixed MOC3 payload
            byte[] mbBlob;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(0); bw.Write(0L); // m_GameObject PPtr
                bw.Write((byte)1); while (ms.Position % 4 != 0) bw.Write((byte)0); // m_Enabled + align
                bw.Write(0); bw.Write(0L); // m_Script PPtr
                WriteAlignedString(bw, ms, "hero.moc3"); // m_Name
                // Raw serialized byte[] _bytes (int32 length + MOC3 bytes)
                bw.Write(mocBytes.Length);
                bw.Write(mocBytes);
                while (ms.Position % 4 != 0) bw.Write((byte)0);
                bw.Flush();
                mbBlob = ms.ToArray();
            }

            // Object 3: Texture2D (classID 28, Unity 2022.3 layout, 4x4 RGBA32)
            byte[] texBlob;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                WriteAlignedString(bw, ms, "texture_00");
                bw.Write(0); // m_ForcedFallbackFormat
                bw.Write(false); // m_DownscaleFallback
                bw.Write(false); // m_IsAlphaChannelOptional
                while (ms.Position % 4 != 0) bw.Write((byte)0);
                bw.Write(4); // m_Width
                bw.Write(4); // m_Height
                bw.Write(4 * 4 * 4); // m_CompleteImageSize
                bw.Write(0); // m_MipsStripped
                bw.Write((int)TextureFormat.RGBA32);
                bw.Write(1); // m_MipCount
                bw.Write(false); // m_IsReadable
                bw.Write(false); // m_IsPreProcessed
                bw.Write(false); // m_IgnoreMipmapLimit
                while (ms.Position % 4 != 0) bw.Write((byte)0);
                WriteAlignedString(bw, ms, string.Empty); // m_MipmapLimitGroupName (Unity 2022.2+)
                bw.Write(false); // m_StreamingMipmaps
                while (ms.Position % 4 != 0) bw.Write((byte)0);
                bw.Write(0); // m_StreamingMipmapsPriority
                bw.Write(1); // m_ImageCount
                bw.Write(2); // m_TextureDimension
                // GLTextureSettings (6 ints)
                bw.Write(1); bw.Write(1); bw.Write(0f); bw.Write(0); bw.Write(0); bw.Write(0);
                bw.Write(0); // m_LightmapFormat
                bw.Write(1); // m_ColorSpace
                bw.Write(0); // m_PlatformBlob byte[]
                byte[] pixels = new byte[4 * 4 * 4];
                for (int p = 0; p < 16; p++)
                {
                    pixels[p * 4 + 0] = 220;
                    pixels[p * 4 + 1] = 80;
                    pixels[p * 4 + 2] = 40;
                    pixels[p * 4 + 3] = 255;
                }
                bw.Write(pixels.Length);
                bw.Write(pixels);
                while (ms.Position % 4 != 0) bw.Write((byte)0);
                // StreamingInfo (Unity 2022.3: ulong offset, uint size, string path)
                bw.Write(0UL);
                bw.Write(0u);
                WriteAlignedString(bw, ms, string.Empty);
                bw.Flush();
                texBlob = ms.ToArray();
            }

            (long PathId, int TypeIdx, byte[] Blob)[] entries =
            [
                (1L, 0, abBlob),
                (2L, 1, mbBlob),
                (3L, 2, texBlob)
            ];

            const int headerSize = 48;
            using var sfMs = new MemoryStream();
            using var sfBw = new BinaryWriter(sfMs, Encoding.UTF8);
            sfBw.Write(new byte[headerSize]);
            sfBw.Write(Encoding.ASCII.GetBytes("2022.3.20f1\0"));
            sfBw.Write((int)BuildTarget.StandaloneWindows64);
            sfBw.Write(false); // stripped TypeTrees!
            sfBw.Write(3); // 3 types: AssetBundle, MonoBehaviour, Texture2D

            // Type 0: AssetBundle (142)
            sfBw.Write(142); sfBw.Write(false); sfBw.Write((short)-1); sfBw.Write(new byte[16]);
            // Type 1: MonoBehaviour (114) — scriptTypeIndex 0 + scriptId(16) + oldTypeHash(16)
            sfBw.Write(114); sfBw.Write(false); sfBw.Write((short)0); sfBw.Write(new byte[16]); sfBw.Write(new byte[16]);
            // Type 2: Texture2D (28)
            sfBw.Write(28); sfBw.Write(false); sfBw.Write((short)-1); sfBw.Write(new byte[16]);

            sfBw.Write(entries.Length);
            long start = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                while (sfMs.Position % 4 != 0) sfBw.Write((byte)0);
                sfBw.Write(entries[i].PathId);
                sfBw.Write(start);
                sfBw.Write((uint)entries[i].Blob.Length);
                sfBw.Write(entries[i].TypeIdx);
                start += (entries[i].Blob.Length + 7) & ~7;
            }

            sfBw.Write(0); // script types
            sfBw.Write(0); // externals
            sfBw.Write(0); // ref types
            sfBw.Write((byte)0); // user info
            uint metadataSize = (uint)(sfMs.Position - headerSize);
            while (sfMs.Position % 16 != 0) sfBw.Write((byte)0);
            long dataOffset = sfMs.Position;
            foreach (var entry in entries)
            {
                sfBw.Write(entry.Blob);
                while ((sfMs.Position - dataOffset) % 8 != 0) sfBw.Write((byte)0);
            }
            sfBw.Flush();

            var bytes = sfMs.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 22u);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static Cubemap CreateSyntheticCubemap(int width, int height, TextureFormat format, int mipCount, byte[] payload)
        {
            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.m_Name = "synthetic_cubemap";
            tex.version = [2023, 2, 22, 1];
            tex.m_Width = width;
            tex.m_Height = height;
            tex.m_TextureFormat = format;
            tex.m_MipCount = mipCount;
            tex.m_ImageCount = 6;
            tex.m_TextureDimension = 4;
            tex.image_data = new ResourceReader(payload);

            var cm = (Cubemap)RuntimeHelpers.GetUninitializedObject(typeof(Cubemap));
            cm.m_Name = "synthetic_cubemap";
            cm.version = [2023, 2, 22, 1];
            typeof(Cubemap)
                .GetField("<Image>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(cm, tex);
            return cm;
        }

        /// <summary>
        /// Builds a valid Unity Crunch (cCRNFmtDXT1) binary container where every face (1 or 6)
        /// decodes to its specified solid RGB color across an 8x8 (2x2 DXT1 block) face.
        /// </summary>
        private static byte[] BuildSyntheticUnityCrunchDxt1(int width, int height, (byte R, byte G, byte B)[] faceColors)
        {
            int faces = faceColors.Length;
            Assert.True(faces == 1 || faces == 6);
            Assert.Equal(8, width);
            Assert.Equal(8, height);

            // Encode each face's RGB565 color endpoint as (r5, g6, b5) with c0 == c1 so selector 0 renders exact solid color.
            // unitycrunch decode_color_endpoints reads 6 deltas per endpoint: a(r5), b(g6), c(b5), d(r5), e(g6), f(b5)
            // using dm[0] for 5-bit channels and dm[1] for 6-bit channels.
            var r5 = new int[faces];
            var g6 = new int[faces];
            var b5 = new int[faces];
            for (int f = 0; f < faces; f++)
            {
                r5[f] = faceColors[f].R >> 3;
                g6[f] = faceColors[f].G >> 2;
                b5[f] = faceColors[f].B >> 3;
            }

            // Palette 1: color endpoints (using fixed 5-bit & 6-bit uniform Huffman tables: 32 syms @ len 5, 64 syms @ len 6)
            byte[] colorEndpointsData;
            {
                var bw = new MsbBitWriter();
                WriteUniformHuffmanModel(bw, numSyms: 32, codeLen: 5); // dm[0] (5-bit deltas 0..31)
                WriteUniformHuffmanModel(bw, numSyms: 64, codeLen: 6); // dm[1] (6-bit deltas 0..63)
                int prevA = 0, prevB = 0, prevC = 0, prevD = 0, prevE = 0, prevF = 0;
                for (int f = 0; f < faces; f++)
                {
                    int da = (r5[f] - prevA) & 31; prevA = r5[f];
                    int db = (g6[f] - prevB) & 63; prevB = g6[f];
                    int dc = (b5[f] - prevC) & 31; prevC = b5[f];
                    int dd = (r5[f] - prevD) & 31; prevD = r5[f];
                    int de = (g6[f] - prevE) & 63; prevE = g6[f];
                    int df = (b5[f] - prevF) & 31; prevF = b5[f];
                    bw.WriteBits((uint)da, 5);
                    bw.WriteBits((uint)db, 6);
                    bw.WriteBits((uint)dc, 5);
                    bw.WriteBits((uint)dd, 5);
                    bw.WriteBits((uint)de, 6);
                    bw.WriteBits((uint)df, 5);
                }
                colorEndpointsData = bw.ToArray();
            }

            // Palette 2: 1 color selector (all zeros -> selects c0 for every texel)
            byte[] colorSelectorsData;
            {
                var bw = new MsbBitWriter();
                WriteTwoSymbolHuffmanModel(bw, totalSyms: 2, sym0: 0, sym1: 1); // symbol 0 -> bit 0
                for (int j = 0; j < 8; j++) bw.WriteBits(0, 1); // 8 nibbles of 0
                colorSelectorsData = bw.ToArray();
            }

            // Tables section: m_reference_encoding_dm, m_endpoint_delta_dm[0], m_selector_delta_dm[0]
            // - reference_encoding_dm: symbols {0 (new endpoint for all 4 blocks in 2x2 chunk), 0x55 (reuse left/top)}
            //   Wait: in unpack_dxt1, reference_group is 8 bits (2 bits per block in 2x2 macroblock:
            //   bits 0..1 = (0,0), bits 2..3 = (0,1), bits 4..5 = (1,0), bits 6..7 = (1,1)).
            //   Setting reference_group = 0x54 = 0b_01_01_01_00 means:
            //     block (0,0) = 0 -> advance endpoint index by endpoint_delta_dm[0]!
            //     blocks (0,1), (1,0), (1,1) = 1 -> reuse current endpoint index!
            //   Even simpler: 0x00 advances on all 4 blocks; emitting delta=1 on block (0,0) and delta=0 on blocks (0,1),(1,0),(1,1)
            //   lets us pick any face endpoint with just a 2-symbol delta model {0, 1}!
            byte[] tablesData;
            {
                var bw = new MsbBitWriter();
                WriteTwoSymbolHuffmanModel(bw, totalSyms: 2, sym0: 0, sym1: 1); // reference_encoding_dm: sym 0 = 0x00 (bit 0)
                WriteTwoSymbolHuffmanModel(bw, totalSyms: 2, sym0: 0, sym1: 1); // endpoint_delta_dm[0]: 0 -> bit 0, 1 -> bit 1
                WriteTwoSymbolHuffmanModel(bw, totalSyms: 2, sym0: 0, sym1: 1); // selector_delta_dm[0]: 0 -> bit 0
                tablesData = bw.ToArray();
            }

            // Level 0 compressed block stream:
            // For each face f = 0..faces-1 (each 8x8 face = one 2x2 macroblock of 4x4 DXT1 blocks):
            //   - Emit reference_group = 0 (bit 0) -> all 4 blocks in this 2x2 macroblock read endpoint_delta
            //   - Block (0,0): delta = (f == 0 ? 0 : 1) to advance endpoint_index to f; selector = 0
            //   - Blocks (1,0), (0,1), (1,1): delta = 0 (stay on endpoint f); selector = 0
            byte[] level0Data;
            {
                var bw = new MsbBitWriter();
                for (int f = 0; f < faces; f++)
                {
                    bw.WriteBits(0, 1); // reference_group = 0x00
                    // (x=0, y=0): endpoint delta, selector
                    bw.WriteBits(f == 0 ? 0u : 1u, 1);
                    bw.WriteBits(0, 1);
                    // (x=1, y=0): endpoint delta=0, selector=0
                    bw.WriteBits(0, 1);
                    bw.WriteBits(0, 1);
                    // (x=0, y=1): endpoint delta=0, selector=0
                    bw.WriteBits(0, 1);
                    bw.WriteBits(0, 1);
                    // (x=1, y=1): endpoint delta=0, selector=0
                    bw.WriteBits(0, 1);
                    bw.WriteBits(0, 1);
                }
                level0Data = bw.ToArray();
            }

            const int headerSize = 74; // sizeof(crn_header) for levels == 1
            int colorEpOff = headerSize;
            int colorSelOff = colorEpOff + colorEndpointsData.Length;
            int tablesOff = colorSelOff + colorSelectorsData.Length;
            int level0Off = tablesOff + tablesData.Length;
            int totalSize = level0Off + level0Data.Length;

            byte[] crn = new byte[totalSize];
            // Write big-endian crn_header fields
            BinaryPrimitives.WriteUInt16BigEndian(crn.AsSpan(0, 2), (ushort)(('H' << 8) | 'x'));
            BinaryPrimitives.WriteUInt16BigEndian(crn.AsSpan(2, 2), headerSize);
            BinaryPrimitives.WriteUInt32BigEndian(crn.AsSpan(6, 4), (uint)totalSize);
            BinaryPrimitives.WriteUInt16BigEndian(crn.AsSpan(12, 2), (ushort)width);
            BinaryPrimitives.WriteUInt16BigEndian(crn.AsSpan(14, 2), (ushort)height);
            crn[16] = 1; // m_levels
            crn[17] = (byte)faces; // m_faces
            crn[18] = 0; // cCRNFmtDXT1

            // m_color_endpoints at offset 33 (3B ofs, 3B size, 2B num)
            WriteCrnPalette(crn, 33, colorEpOff, colorEndpointsData.Length, faces);
            // m_color_selectors at offset 41
            WriteCrnPalette(crn, 41, colorSelOff, colorSelectorsData.Length, 1);
            // m_alpha_endpoints (49) & m_alpha_selectors (57) stay zero
            // m_tables_size (2B @ 65), m_tables_ofs (3B @ 67)
            BinaryPrimitives.WriteUInt16BigEndian(crn.AsSpan(65, 2), (ushort)tablesData.Length);
            WriteUInt24BE(crn, 67, tablesOff);
            // m_level_ofs[0] (4B @ 70)
            BinaryPrimitives.WriteUInt32BigEndian(crn.AsSpan(70, 4), (uint)level0Off);

            Buffer.BlockCopy(colorEndpointsData, 0, crn, colorEpOff, colorEndpointsData.Length);
            Buffer.BlockCopy(colorSelectorsData, 0, crn, colorSelOff, colorSelectorsData.Length);
            Buffer.BlockCopy(tablesData, 0, crn, tablesOff, tablesData.Length);
            Buffer.BlockCopy(level0Data, 0, crn, level0Off, level0Data.Length);

            // Compute data_crc16 (over [headerSize..totalSize]) and header_crc16 (over [6..headerSize])
            ushort dataCrc = ComputeCrunchCrc16(crn.AsSpan(headerSize, totalSize - headerSize));
            BinaryPrimitives.WriteUInt16BigEndian(crn.AsSpan(10, 2), dataCrc);
            ushort headerCrc = ComputeCrunchCrc16(crn.AsSpan(6, headerSize - 6));
            BinaryPrimitives.WriteUInt16BigEndian(crn.AsSpan(4, 2), headerCrc);

            return crn;
        }

        private static void WriteUniformHuffmanModel(MsbBitWriter bw, int numSyms, int codeLen)
        {
            // g_most_probable_codelength_codes order:
            // [0]=17,[1]=18,[2]=19,[3]=20,[4]=0,[5]=8,[6]=7,[7]=9,[8]=6,[9]=10,[10]=5,[11]=11,[12]=4,[13]=12,[14]=3,[15]=13,[16]=2,[17]=14,[18]=1,[19]=15,[20]=16
            // Give both code 0 (index 4) and `codeLen` (index 10 for 5, index 8 for 6) length 1 in codelength Huffman tree.
            int codeLenOrderIdx = codeLen switch
            {
                5 => 10,
                6 => 8,
                _ => throw new ArgumentOutOfRangeException(nameof(codeLen))
            };
            int numClCodes = codeLenOrderIdx + 1;
            bw.WriteBits((uint)numSyms, 14);
            bw.WriteBits((uint)numClCodes, 5);
            for (int i = 0; i < numClCodes; i++)
            {
                bw.WriteBits((i == 4 || i == codeLenOrderIdx) ? 1u : 0u, 3);
            }
            // In canonical Huffman with 2 symbols {0, codeLen} of length 1: 0 -> bit 0, codeLen -> bit 1.
            for (int s = 0; s < numSyms; s++)
            {
                bw.WriteBits(1u, 1);
            }
        }

        private static void WriteTwoSymbolHuffmanModel(MsbBitWriter bw, int totalSyms, int sym0, int sym1)
        {
            // Give code 0 (index 4) and code 1 (index 18) length 1 in codelength Huffman tree -> 0 = bit 0, 1 = bit 1.
            bw.WriteBits((uint)totalSyms, 14);
            bw.WriteBits(19u, 5);
            for (int i = 0; i < 19; i++)
            {
                bw.WriteBits((i == 4 || i == 18) ? 1u : 0u, 3);
            }
            for (int s = 0; s < totalSyms; s++)
            {
                bw.WriteBits((s == sym0 || s == sym1) ? 1u : 0u, 1);
            }
        }

        private static void WriteCrnPalette(byte[] buf, int offset, int ofs, int size, int num)
        {
            WriteUInt24BE(buf, offset, ofs);
            WriteUInt24BE(buf, offset + 3, size);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset + 6, 2), (ushort)num);
        }

        private static void WriteUInt24BE(byte[] buf, int offset, int value)
        {
            buf[offset] = (byte)((value >> 16) & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
            buf[offset + 2] = (byte)(value & 0xFF);
        }

        private static ushort ComputeCrunchCrc16(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFF;
            for (int i = 0; i < data.Length; i++)
            {
                uint x = ((crc >> 8) ^ data[i]) & 0xFF;
                x ^= x >> 4;
                crc = ((crc << 8) ^ (x << 12) ^ (x << 5) ^ x) & 0xFFFF;
            }
            return (ushort)(~crc & 0xFFFF);
        }

        private sealed class MsbBitWriter
        {
            private readonly List<byte> _bytes = new();
            private uint _current;
            private int _bitCount;

            public void WriteBits(uint value, int count)
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    _current = (_current << 1) | ((value >> i) & 1u);
                    _bitCount++;
                    if (_bitCount == 8)
                    {
                        _bytes.Add((byte)_current);
                        _current = 0;
                        _bitCount = 0;
                    }
                }
            }

            public byte[] ToArray()
            {
                if (_bitCount > 0)
                {
                    _bytes.Add((byte)(_current << (8 - _bitCount)));
                    _current = 0;
                    _bitCount = 0;
                }
                return _bytes.ToArray();
            }
        }

        private static void WriteFixedAscii(BinaryWriter bw, string value, int width)
        {
            byte[] buf = new byte[width];
            Encoding.ASCII.GetBytes(value, 0, Math.Min(value.Length, width - 1), buf, 0);
            bw.Write(buf);
        }

        private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            bw.Write(utf8.Length);
            bw.Write(utf8);
            while (ms.Position % 4 != 0) bw.Write((byte)0);
        }

        private static void WriteUInt16BE(BinaryWriter bw, ushort value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buf, value);
            bw.Write(buf);
        }

        private static void WriteInt32BE(BinaryWriter bw, int value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(buf, value);
            bw.Write(buf);
        }

        private static void WriteUInt32BE(BinaryWriter bw, uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buf, value);
            bw.Write(buf);
        }

        private static void WriteInt64BE(BinaryWriter bw, long value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(buf, value);
            bw.Write(buf);
        }
    }
}
