#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class LargeBundleLoadingTests : IDisposable
    {
        private const int UnityChunkSize = 128 * 1024;
        private const long TwoGiB = 2L * 1024 * 1024 * 1024;
        private const long FourGiB = 4L * 1024 * 1024 * 1024;
        private static readonly string SourceBundle = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

        private readonly string workDirectory = Path.Combine(Path.GetTempPath(), "AssetStudioLargeBundleTests", Guid.NewGuid().ToString("N"));

        public LargeBundleLoadingTests()
        {
            Directory.CreateDirectory(workDirectory);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(workDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        [Fact]
        public void LzmaBundleStoredAsOneBlockLargerThan256MiB_LoadsLikeTheOriginal()
        {
            var source = SourceContent.Read(SourceBundle);
            var layout = source.WithZerosAfterResourceData(300_000_000 - source.TotalSize);
            var path = WriteBundle("lzma.bundle", source, layout, BlockEncoding.SingleLzma);

            AssertLoadsLikeTheOriginal(path);
        }

        [Fact]
        public void ZstdBundleStoredAsOneHighlyCompressedBlock_LoadsLikeTheOriginalWithoutHoldingTheBlockInMemory()
        {
            var source = SourceContent.Read(SourceBundle);
            var layout = source.WithZerosAfterResourceData(1_000_000_000 - source.TotalSize);
            var path = WriteBundle("zstd.bundle", source, layout, BlockEncoding.SingleZstd);
            Assert.True(new FileInfo(path).Length * 1024 < layout.TotalSize);
            var expected = LoadedSnapshot.Load(SourceBundle);

            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var actual = LoadedSnapshot.Load(path);
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

            AssertSameObjects(expected, actual);
            Assert.True(allocated < 256L * 1024 * 1024, $"Loading allocated {allocated:N0} bytes.");
        }

        [Fact]
        public void LzmaBundleDeclaringADictionaryFarLargerThanItsData_LoadsLikeTheOriginalWithoutReservingIt()
        {
            var original = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lzma/fixture");
            var bytes = File.ReadAllBytes(original);
            var unityLzmaProperties = new byte[] { 0x5D, 0x00, 0x00, 0x08, 0x00 };
            int at = bytes.AsSpan().IndexOf(unityLzmaProperties);
            Assert.True(at > 0);
            Assert.Equal(-1, bytes.AsSpan(at + 1).IndexOf(unityLzmaProperties));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + 1, 4), 3u * 1024 * 1024 * 1024);
            var path = Path.Combine(workDirectory, "large-dictionary.bundle");
            File.WriteAllBytes(path, bytes);
            var expected = LoadedSnapshot.Load(original);

            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var actual = LoadedSnapshot.Load(path);
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

            AssertSameObjects(expected, actual);
            Assert.True(allocated < 256L * 1024 * 1024, $"Loading allocated {allocated:N0} bytes.");
        }

        [Fact]
        public void UncompressedBundleStoredAsOneBlockLargerThan256MiB_LoadsInPlaceLikeTheOriginal()
        {
            var source = SourceContent.Read(SourceBundle);
            var layout = source.WithZerosAfterResourceData(300_000_000 - source.TotalSize);
            var path = WriteBundle("raw.bundle", source, layout, BlockEncoding.SingleUncompressed);

            AssertLoadsInPlaceLikeTheOriginal(path);
        }

        [Fact]
        public void UncompressedBlockLargerThanTwoGiB_LoadsInPlaceAndReadsDataStoredPastTwoGiB()
        {
            var source = SourceContent.Read(SourceBundle);
            var layout = source.WithZerosBeforeResourceData(TwoGiB + 64L * 1024 * 1024, out int movedStreams);
            Assert.True(movedStreams > 0);
            var path = WriteBundle("raw-over-2gib.bundle", source, layout, BlockEncoding.SingleUncompressed);

            var snapshot = AssertLoadsInPlaceLikeTheOriginal(path);
            Assert.Contains(snapshot.StreamOffsets, offset => offset >= TwoGiB);
        }

        [Fact]
        public async Task Lz4BundleLargerThanFourGiB_LoadsInPlaceAndReadsTextureAndAudioDataStoredPastFourGiB()
        {
            var source = SourceContent.Read(SourceBundle);
            var layout = source.WithZerosBeforeResourceData(FourGiB, out int movedStreams);
            Assert.True(movedStreams > 0);
            var path = WriteBundle("lz4-over-4gib.bundle", source, layout, BlockEncoding.Lz4Chunks);
            Assert.True(new FileInfo(path).Length < 64L * 1024 * 1024);

            var snapshot = AssertLoadsInPlaceLikeTheOriginal(path);
            Assert.Contains(snapshot.StreamOffsets, offset => offset >= FourGiB);

            using var indexing = new AssetsManager { LazyLoading = true };
            int indexedObjects = 0;
            indexing.OnLazySerializedFileIndexed = (file, _, _, _) => indexedObjects += file.m_Objects.Count;
            await indexing.IndexSingleFileInWorkerAsync(path);
            Assert.Equal(snapshot.ObjectInfoCount, indexedObjects);
        }

        [Fact]
        public void BundleNeedingMoreFreeDiskSpaceThanAvailable_IsRefusedWithTheRequiredSize()
        {
            var source = SourceContent.Read(SourceBundle);
            var layout = source.WithZerosAfterResourceData(300_000_000 - source.TotalSize);
            var path = WriteBundle("needs-disk.bundle", source, layout, BlockEncoding.SingleLzma);

            BundleFile.AvailableDiskSpaceOverride = _ => 1024 * 1024;
            try
            {
                using (var reader = new FileReader(path))
                {
                    var error = Assert.Throws<IOException>(() => new BundleFile(reader));
                    Assert.Contains("286.1 MiB", error.Message);
                    Assert.Contains("1.0 MiB", error.Message);
                }

                using var manager = new AssetsManager { LazyLoading = false };
                manager.LoadFiles(path);
                Assert.Empty(manager.assetsFileList);
                var diagnostic = Assert.Single(manager.Diagnostics, d => d.Code == AssetDiagnosticCode.DiskSpaceInsufficient);
                Assert.Equal(AssetDiagnosticSeverity.Error, diagnostic.Severity);
                Assert.Contains("needs-disk.bundle", diagnostic.Message);
            }
            finally
            {
                BundleFile.AvailableDiskSpaceOverride = null;
            }
        }

        [Fact]
        public void BundleMissingPartOfItsBlockData_IsRefusedBeforeDecompressing()
        {
            var source = SourceContent.Read(SourceBundle);
            var layout = source.WithZerosAfterResourceData(2_200_000_000 - source.TotalSize);
            var path = WriteBundle("truncated.bundle", source, layout, BlockEncoding.Lz4Chunks);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
            {
                stream.SetLength(stream.Length - 4096);
            }

            bool reachedTemporaryStorage = false;
            BundleFile.AvailableDiskSpaceOverride = _ =>
            {
                reachedTemporaryStorage = true;
                return null;
            };
            try
            {
                using var reader = new FileReader(path);
                var error = Assert.Throws<EndOfStreamException>(() => new BundleFile(reader));
                Assert.Contains("Unexpected end of bundle stream", error.Message);
                Assert.False(reachedTemporaryStorage);
            }
            finally
            {
                BundleFile.AvailableDiskSpaceOverride = null;
            }
        }

        [Fact]
        public void ApkWhoseBundlesUnpackToMoreThan512MiB_LoadsEveryBundleInPlaceLikeTheLooseBundles()
        {
            var source = SourceContent.Read(SourceBundle);
            var bundles = Enumerable.Range(0, 3)
                .Select(i =>
                {
                    var renamed = source.Renamed(i);
                    var layout = renamed.WithZerosAfterResourceData(300_000_000 - renamed.TotalSize);
                    return WriteBundle($"bundle{i}.bundle", renamed, layout, BlockEncoding.Lz4Chunks);
                })
                .ToArray();
            var apkPath = Path.Combine(workDirectory, "game.apk");
            WriteZip(apkPath, bundles.Select(b => ("assets/aa/Android/" + Path.GetFileName(b), b)), CompressionLevel.NoCompression);

            AssertArchiveLoadsInPlaceLikeTheLooseBundles(apkPath, bundles);
        }

        [Fact]
        public void XapkHoldingAnApk_ReadsTheBundlesStoredInsideInPlace()
        {
            var source = SourceContent.Read(SourceBundle);
            var layout = source.WithZerosAfterResourceData(300_000_000 - source.TotalSize);
            var bundle = WriteBundle("raw.bundle", source, layout, BlockEncoding.SingleUncompressed);
            var xapkPath = Path.Combine(workDirectory, "game.xapk");
            using (var output = new FileStream(xapkPath, FileMode.Create, FileAccess.ReadWrite))
            using (var xapk = new ZipArchive(output, ZipArchiveMode.Create))
            {
                using var apkStream = xapk.CreateEntry("com.example.game.apk", CompressionLevel.NoCompression).Open();
                using var apk = new ZipArchive(apkStream, ZipArchiveMode.Create);
                using var bundleStream = apk.CreateEntry("assets/aa/Android/raw.bundle", CompressionLevel.NoCompression).Open();
                using var input = File.OpenRead(bundle);
                input.CopyTo(bundleStream);
            }

            AssertArchiveLoadsInPlaceLikeTheLooseBundles(xapkPath, bundle);
        }

        [Fact]
        public void CompressedZipEntryLargerThanFourGiB_LoadsLikeTheOriginal()
        {
            var source = SourceContent.Read(SourceBundle);
            var layout = source.WithFillerAfterResourceData(uint.MaxValue - source.TotalSize);
            var bundle = WriteBundle("over-4gib.bundle", source, layout, BlockEncoding.SingleUncompressed);
            Assert.True(new FileInfo(bundle).Length > FourGiB);
            var zipPath = Path.Combine(workDirectory, "game-folder.zip");
            WriteZip(zipPath, new[] { ("Game_Data/over-4gib.bundle", bundle) }, CompressionLevel.Fastest);
            File.Delete(bundle);

            var expected = LoadedSnapshot.Load(SourceBundle);
            var actual = LoadedSnapshot.Load(zipPath);

            AssertSameObjects(expected, actual);
        }

        [Fact]
        public void ZipWhoseEntriesShareOneCompressedPayload_IsRefusedOnceItUnpacksMoreThan1032TimesItsSize()
        {
            var path = Path.Combine(workDirectory, "shared-payload.zip");
            long declaredBytes = WriteZipWithEntriesSharingOnePayload(path, zeroCount: 32 * 1024 * 1024, entryCount: 300);
            long fileLength = new FileInfo(path).Length;
            Assert.True(declaredBytes > fileLength * 1032 * 100);

            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            using var manager = new AssetsManager { LazyLoading = false };
            var result = manager.LoadFilesWithResult(new[] { path });
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

            Assert.Empty(manager.assetsFileList);
            var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == AssetDiagnosticCode.NestedVolumeExceeded);
            Assert.Contains("would unpack to more than 1032 times its own size", diagnostic.Message);
            Assert.True(allocated < 256L * 1024 * 1024, $"Unpacking stopped only after allocating {allocated:N0} bytes.");
        }

        [Fact]
        public void ZipNestedSeveralLevelsInsideOtherZips_IsRefusedWithOneDiagnostic()
        {
            var level = ZipOf(new[] { ("zeros.bin", new byte[64 * 1024 * 1024]) });
            for (int depth = 0; depth < 3; depth++)
            {
                var inner = level;
                level = ZipOf(Enumerable.Range(0, 16).Select(i => ($"part{i:D2}.zip", inner)));
            }
            var path = Path.Combine(workDirectory, "layered.zip");
            File.WriteAllBytes(path, level);

            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            using var manager = new AssetsManager { LazyLoading = false };
            var result = manager.LoadFilesWithResult(new[] { path });
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

            Assert.Empty(manager.assetsFileList);
            var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == AssetDiagnosticCode.NestedVolumeExceeded);
            Assert.Contains("would unpack to more than 1032 times its own size", diagnostic.Message);
            Assert.True(allocated < 64L * 1024 * 1024, $"Unpacking stopped only after allocating {allocated:N0} bytes.");
        }

        [Fact]
        public void CompressedApkEntryNeedingMoreFreeDiskSpaceThanAvailable_IsRefusedWithTheRequiredSize()
        {
            var source = SourceContent.Read(SourceBundle);
            var layout = source.WithZerosAfterResourceData(300_000_000 - source.TotalSize);
            var bundle = WriteBundle("needs-disk.bundle", source, layout, BlockEncoding.SingleUncompressed);
            var apkPath = Path.Combine(workDirectory, "compressed.apk");
            WriteZip(apkPath, new[] { ("assets/aa/Android/needs-disk.bundle", bundle) }, CompressionLevel.Fastest);

            BundleFile.AvailableDiskSpaceOverride = _ => 1024 * 1024;
            try
            {
                using var manager = new AssetsManager { LazyLoading = false };
                var result = manager.LoadFilesWithResult(new[] { apkPath });

                Assert.Empty(manager.assetsFileList);
                var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == AssetDiagnosticCode.DiskSpaceInsufficient);
                Assert.Contains("needs-disk.bundle", diagnostic.Message);
                Assert.Contains("286.1 MiB", diagnostic.Message);
                Assert.Contains("1.0 MiB", diagnostic.Message);
            }
            finally
            {
                BundleFile.AvailableDiskSpaceOverride = null;
            }
        }

        [Fact]
        public void CompressedZipEntriesBeyondTheDecompressionMemoryBudget_AreUnpackedToDisk()
        {
            var pattern = new byte[16 * 1024];
            new Random(7).NextBytes(pattern);
            var entryData = new byte[3 * 1024 * 1024];
            for (int offset = 0; offset < entryData.Length; offset += pattern.Length)
            {
                pattern.CopyTo(entryData, offset);
            }
            var path = Path.Combine(workDirectory, "entries.zip");
            File.WriteAllBytes(path, ZipOf(Enumerable.Range(0, 4).Select(i => ($"entry{i}.bin", entryData))));

            int entriesUnpackedToDisk = 0;
            BundleFile.AvailableDiskSpaceOverride = _ =>
            {
                entriesUnpackedToDisk++;
                return null;
            };
            try
            {
                using var manager = new AssetsManager
                {
                    LazyLoading = false,
                    MemoryBudget = new MemoryBudgetTracker(new MemoryBudgetPolicy { MaxDecompressionMemoryBytes = 8L * 1024 * 1024 })
                };
                manager.LoadFilesWithResult(new[] { path });
            }
            finally
            {
                BundleFile.AvailableDiskSpaceOverride = null;
            }

            Assert.Equal(2, entriesUnpackedToDisk);
        }

        private void AssertArchiveLoadsInPlaceLikeTheLooseBundles(string archivePath, params string[] looseBundles)
        {
            var expected = LoadedSnapshot.LoadEveryFile(looseBundles);
            bool reachedDiskStorage = false;
            BundleFile.AvailableDiskSpaceOverride = _ =>
            {
                reachedDiskStorage = true;
                return null;
            };
            Dictionary<string, LoadedObject> actual;
            try
            {
                var decompressionCache = new DecompressedBundleCache(Path.Combine(workDirectory, "cache"), gameScopePath: workDirectory);
                actual = LoadedSnapshot.LoadEveryFile(new[] { archivePath }, decompressionCache);
            }
            finally
            {
                BundleFile.AvailableDiskSpaceOverride = null;
            }

            Assert.False(reachedDiskStorage);
            Assert.Equal(looseBundles.Length * LoadedSnapshot.Load(SourceBundle).Objects.Count, expected.Count);
            Assert.Equal(expected.Keys.OrderBy(k => k, StringComparer.Ordinal), actual.Keys.OrderBy(k => k, StringComparer.Ordinal));
            foreach (var (key, expectedObject) in expected)
            {
                var actualObject = actual[key];
                Assert.Equal(expectedObject.Type, actualObject.Type);
                Assert.Equal(expectedObject.Name, actualObject.Name);
                Assert.Equal(expectedObject.Payload, actualObject.Payload);
            }
            Assert.Contains(expected.Values, o => o.Type == ClassIDType.Texture2D && o.Payload is { Length: > 0 });
            Assert.Contains(expected.Values, o => o.Type == ClassIDType.AudioClip && o.Payload is { Length: > 0 });
        }

        private static void WriteZip(string path, IEnumerable<(string EntryName, string SourceFile)> entries, CompressionLevel level)
        {
            using var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
            using var archive = new ZipArchive(output, ZipArchiveMode.Create);
            foreach (var (entryName, sourceFile) in entries)
            {
                using var entryStream = archive.CreateEntry(entryName, level).Open();
                using var input = File.OpenRead(sourceFile);
                input.CopyTo(entryStream);
            }
        }

        private static byte[] ZipOf(IEnumerable<(string Name, byte[] Data)> entries)
        {
            var buffer = new MemoryStream();
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (name, data) in entries)
                {
                    using var entryStream = archive.CreateEntry(name, CompressionLevel.SmallestSize).Open();
                    entryStream.Write(data);
                }
            }
            return buffer.ToArray();
        }

        private static long WriteZipWithEntriesSharingOnePayload(string path, int zeroCount, int entryCount)
        {
            var compressed = new MemoryStream();
            using (var deflate = new DeflateStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                deflate.Write(new byte[zeroCount]);
            }
            var payload = compressed.ToArray();
            uint crc = Crc32OfZeros(zeroCount);
            var payloadName = Encoding.ASCII.GetBytes("shared.bin");

            using var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
            using var writer = new BinaryWriter(output);
            writer.Write(0x04034B50u);
            writer.Write((ushort)20);
            writer.Write((ushort)0);
            writer.Write((ushort)8);
            writer.Write(0u);
            writer.Write(crc);
            writer.Write((uint)payload.Length);
            writer.Write((uint)zeroCount);
            writer.Write((ushort)payloadName.Length);
            writer.Write((ushort)0);
            writer.Write(payloadName);
            writer.Write(payload);

            long directoryOffset = output.Position;
            for (int i = 0; i < entryCount; i++)
            {
                var entryName = Encoding.ASCII.GetBytes($"copy{i:D5}.bin");
                writer.Write(0x02014B50u);
                writer.Write((ushort)20);
                writer.Write((ushort)20);
                writer.Write((ushort)0);
                writer.Write((ushort)8);
                writer.Write(0u);
                writer.Write(crc);
                writer.Write((uint)payload.Length);
                writer.Write((uint)zeroCount);
                writer.Write((ushort)entryName.Length);
                writer.Write((ushort)0);
                writer.Write((ushort)0);
                writer.Write((ushort)0);
                writer.Write((ushort)0);
                writer.Write(0u);
                writer.Write(0u);
                writer.Write(entryName);
            }
            long directorySize = output.Position - directoryOffset;
            writer.Write(0x06054B50u);
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write((ushort)entryCount);
            writer.Write((ushort)entryCount);
            writer.Write((uint)directorySize);
            writer.Write((uint)directoryOffset);
            writer.Write((ushort)0);
            return (long)zeroCount * entryCount;
        }

        private static uint Crc32OfZeros(int count)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < count; i++)
            {
                for (int bit = 0; bit < 8; bit++)
                {
                    crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1u)));
                }
            }
            return ~crc;
        }

        private static LoadedSnapshot AssertLoadsLikeTheOriginal(string path)
        {
            var expected = LoadedSnapshot.Load(SourceBundle);
            var actual = LoadedSnapshot.Load(path);
            AssertSameObjects(expected, actual);
            return actual;
        }

        private LoadedSnapshot AssertLoadsInPlaceLikeTheOriginal(string path)
        {
            var expected = LoadedSnapshot.Load(SourceBundle);
            bool reachedDiskStorage = false;
            BundleFile.AvailableDiskSpaceOverride = _ =>
            {
                reachedDiskStorage = true;
                return null;
            };
            LoadedSnapshot actual;
            try
            {
                var decompressionCache = new DecompressedBundleCache(Path.Combine(workDirectory, "cache"), gameScopePath: workDirectory);
                actual = LoadedSnapshot.Load(path, decompressionCache);
            }
            finally
            {
                BundleFile.AvailableDiskSpaceOverride = null;
            }

            Assert.False(reachedDiskStorage);
            AssertSameObjects(expected, actual);
            return actual;
        }

        private static void AssertSameObjects(LoadedSnapshot expected, LoadedSnapshot actual)
        {
            Assert.NotEmpty(expected.Objects);
            Assert.Equal(expected.Objects.Keys.OrderBy(k => k), actual.Objects.Keys.OrderBy(k => k));
            foreach (var (pathId, expectedObject) in expected.Objects)
            {
                var actualObject = actual.Objects[pathId];
                Assert.Equal(expectedObject.Type, actualObject.Type);
                Assert.Equal(expectedObject.Name, actualObject.Name);
                Assert.Equal(expectedObject.Payload, actualObject.Payload);
            }
            Assert.Contains(expected.Objects.Values, o => o.Type == ClassIDType.Texture2D && o.Payload is { Length: > 0 });
            Assert.Contains(expected.Objects.Values, o => o.Type == ClassIDType.AudioClip && o.Payload is { Length: > 0 });
        }

        private string WriteBundle(string fileName, SourceContent source, ContentLayout layout, BlockEncoding encoding)
        {
            var path = Path.Combine(workDirectory, fileName);
            List<(uint Uncompressed, uint Compressed, ushort Flags)> blocks;
            List<Action<Stream>> payloadWriters;
            switch (encoding)
            {
                case BlockEncoding.SingleLzma:
                {
                    var encoded = new MemoryStream();
                    var encoder = new ZeroRunLzmaEncoder(encoded);
                    foreach (var segment in layout.Segments)
                    {
                        if (segment.Data != null)
                        {
                            encoder.WriteBytes(segment.Data);
                        }
                        else
                        {
                            Assert.True(segment.IsZeros);
                            encoder.WriteZeros(segment.Length);
                        }
                    }
                    encoder.Finish();
                    var payload = encoded.ToArray();
                    blocks = new() { (checked((uint)layout.TotalSize), (uint)payload.Length, 0x41) };
                    payloadWriters = new() { s => s.Write(payload) };
                    break;
                }
                case BlockEncoding.SingleZstd:
                {
                    var encoded = new MemoryStream();
                    using (var zstd = new ZstandardStream(encoded, new ZstandardCompressionOptions { Quality = 3 }, leaveOpen: true))
                    {
                        zstd.SetSourceLength(layout.TotalSize);
                        layout.CopyTo(zstd);
                    }
                    var payload = encoded.ToArray();
                    blocks = new() { (checked((uint)layout.TotalSize), (uint)payload.Length, 0x45) };
                    payloadWriters = new() { s => s.Write(payload) };
                    break;
                }
                case BlockEncoding.SingleUncompressed:
                    blocks = new() { (checked((uint)layout.TotalSize), checked((uint)layout.TotalSize), 0x40) };
                    payloadWriters = new() { s => layout.CopyTo(s) };
                    break;
                default:
                {
                    var zeroChunk = EncodeLz4(new byte[UnityChunkSize]);
                    blocks = new();
                    payloadWriters = new();
                    for (long start = 0; start < layout.TotalSize; start += UnityChunkSize)
                    {
                        int length = (int)Math.Min(UnityChunkSize, layout.TotalSize - start);
                        var payload = length == UnityChunkSize && layout.IsZeroRange(start, length)
                            ? zeroChunk
                            : EncodeLz4(layout.Read(start, length));
                        blocks.Add(((uint)length, (uint)payload.Length, 0x03));
                        payloadWriters.Add(s => s.Write(payload));
                    }
                    break;
                }
            }

            var info = BuildBlocksInfo(blocks, layout.Nodes);
            var compressedInfo = EncodeLz4(info);
            const uint headerFlags = 0x40 | 0x200 | 0x03;

            using var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
            var header = new MemoryStream();
            header.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
            WriteUInt32BigEndian(header, 8);
            header.Write(Encoding.ASCII.GetBytes(source.UnityVersion + "\0"));
            header.Write(Encoding.ASCII.GetBytes(source.UnityRevision + "\0"));
            long sizePosition = header.Position;
            WriteInt64BigEndian(header, 0);
            WriteUInt32BigEndian(header, (uint)compressedInfo.Length);
            WriteUInt32BigEndian(header, (uint)info.Length);
            WriteUInt32BigEndian(header, headerFlags);
            PadTo16(header);
            header.Write(compressedInfo);
            PadTo16(header);
            output.Write(header.ToArray());
            foreach (var write in payloadWriters)
            {
                write(output);
            }

            long totalLength = output.Length;
            output.Position = sizePosition;
            WriteInt64BigEndian(output, totalLength);
            return path;
        }

        private static byte[] BuildBlocksInfo(List<(uint Uncompressed, uint Compressed, ushort Flags)> blocks, IReadOnlyList<(long Offset, long Size, uint Flags, string Path)> nodes)
        {
            var info = new MemoryStream();
            info.Write(new byte[16]);
            WriteInt32BigEndian(info, blocks.Count);
            foreach (var (uncompressed, compressed, flags) in blocks)
            {
                WriteUInt32BigEndian(info, uncompressed);
                WriteUInt32BigEndian(info, compressed);
                WriteUInt16BigEndian(info, flags);
            }
            WriteInt32BigEndian(info, nodes.Count);
            foreach (var (offset, size, flags, nodePath) in nodes)
            {
                WriteInt64BigEndian(info, offset);
                WriteInt64BigEndian(info, size);
                WriteUInt32BigEndian(info, flags);
                info.Write(Encoding.UTF8.GetBytes(nodePath + "\0"));
            }
            return info.ToArray();
        }

        private static byte[] EncodeLz4(byte[] source)
        {
            var target = new byte[LZ4Codec.MaximumOutputSize(source.Length)];
            int length = LZ4Codec.Encode(source, 0, source.Length, target, 0, target.Length, LZ4Level.L00_FAST);
            Assert.True(length > 0);
            return target.AsSpan(0, length).ToArray();
        }

        private static void PadTo16(Stream stream)
        {
            while (stream.Position % 16 != 0)
            {
                stream.WriteByte(0);
            }
        }

        private static void WriteUInt16BigEndian(Stream stream, ushort value)
        {
            Span<byte> bytes = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
            stream.Write(bytes);
        }

        private static void WriteUInt32BigEndian(Stream stream, uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            stream.Write(bytes);
        }

        private static void WriteInt32BigEndian(Stream stream, int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            stream.Write(bytes);
        }

        private static void WriteInt64BigEndian(Stream stream, long value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            stream.Write(bytes);
        }

        private enum BlockEncoding
        {
            SingleLzma,
            SingleUncompressed,
            SingleZstd,
            Lz4Chunks
        }

        private sealed record LoadedObject(ClassIDType Type, string? Name, byte[]? Payload);

        private sealed class LoadedSnapshot
        {
            public Dictionary<long, LoadedObject> Objects { get; } = new();
            public List<long> StreamOffsets { get; } = new();
            public int ObjectInfoCount { get; private set; }

            public static LoadedSnapshot Load(string path, DecompressedBundleCache? decompressionCache = null)
            {
                var snapshot = new LoadedSnapshot();
                using var manager = new AssetsManager { LazyLoading = false, DecompressionCache = decompressionCache };
                manager.LoadFiles(path);
                var file = Assert.Single(manager.assetsFileList);
                snapshot.ObjectInfoCount = file.m_Objects.Count;
                foreach (var obj in file.Objects)
                {
                    if (obj is Texture2D { m_StreamData: { } stream } && !string.IsNullOrEmpty(stream.path))
                    {
                        snapshot.StreamOffsets.Add(stream.offset);
                    }
                    snapshot.Objects.Add(obj.m_PathID, new LoadedObject(obj.type, (obj as NamedObject)?.m_Name, PayloadOf(obj)));
                }
                return snapshot;
            }

            public static Dictionary<string, LoadedObject> LoadEveryFile(string[] paths, DecompressedBundleCache? decompressionCache = null)
            {
                var objects = new Dictionary<string, LoadedObject>(StringComparer.Ordinal);
                using var manager = new AssetsManager { LazyLoading = false, DecompressionCache = decompressionCache };
                manager.LoadFiles(paths);
                foreach (var file in manager.assetsFileList)
                {
                    foreach (var obj in file.Objects)
                    {
                        objects.Add($"{file.fileName}:{obj.m_PathID}", new LoadedObject(obj.type, (obj as NamedObject)?.m_Name, PayloadOf(obj)));
                    }
                }
                return objects;
            }

            private static byte[]? PayloadOf(Object obj)
            {
                return obj switch
                {
                    Texture2D texture when texture.image_data != null && texture.image_data.Size > 0 => texture.image_data.GetData(),
                    AudioClip clip when clip.m_AudioData != null && clip.m_AudioData.Size > 0 => clip.m_AudioData.GetData(),
                    TextAsset text => text.m_Script,
                    _ => null
                };
            }
        }

        private sealed class SourceContent
        {
            private SourceContent(string unityVersion, string unityRevision, List<(string Path, uint Flags, byte[] Data)> nodes)
            {
                UnityVersion = unityVersion;
                UnityRevision = unityRevision;
                Nodes = nodes;
            }

            public string UnityVersion { get; }
            public string UnityRevision { get; }
            public List<(string Path, uint Flags, byte[] Data)> Nodes { get; }
            public long TotalSize => Nodes.Sum(n => (long)n.Data.Length);

            public static SourceContent Read(string path)
            {
                using var reader = new FileReader(path);
                using var bundle = new BundleFile(reader);
                var nodes = new List<(string, uint, byte[])>();
                for (int i = 0; i < bundle.fileList.Length; i++)
                {
                    var file = bundle.fileList[i];
                    var data = new MemoryStream();
                    file.stream!.Position = 0;
                    file.stream.CopyTo(data);
                    nodes.Add((bundle.DirectoryNodes[i].path, bundle.DirectoryNodes[i].flags, data.ToArray()));
                }
                Assert.Contains(nodes, n => n.Item1.EndsWith(".resS", StringComparison.Ordinal));
                Assert.Contains(nodes, n => n.Item1.EndsWith(".resource", StringComparison.Ordinal));
                return new SourceContent(bundle.m_Header.unityVersion, bundle.m_Header.unityRevision, nodes);
            }

            public SourceContent Renamed(int index)
            {
                var originalName = Nodes.Single(n => (n.Flags & 4u) != 0).Path;
                var newName = $"CAB-{index:x2}" + originalName[6..];
                var from = Encoding.ASCII.GetBytes(originalName);
                var to = Encoding.ASCII.GetBytes(newName);
                var nodes = Nodes
                    .Select(n => (n.Path.Replace(originalName, newName, StringComparison.Ordinal), n.Flags, ReplaceAll(n.Data, from, to)))
                    .ToList();
                return new SourceContent(UnityVersion, UnityRevision, nodes);
            }

            private static byte[] ReplaceAll(byte[] data, byte[] from, byte[] to)
            {
                var result = (byte[])data.Clone();
                int searchFrom = 0;
                while (true)
                {
                    int relative = result.AsSpan(searchFrom).IndexOf(from);
                    if (relative < 0)
                    {
                        return result;
                    }
                    to.CopyTo(result, searchFrom + relative);
                    searchFrom += relative + from.Length;
                }
            }

            public ContentLayout WithZerosAfterResourceData(long zeroCount)
            {
                return BuildLayout(node => node.Path.EndsWith(".resS", StringComparison.Ordinal)
                    ? new[] { Segment.FromBytes(node.Data), Segment.Zeros(zeroCount) }
                    : new[] { Segment.FromBytes(node.Data) });
            }

            public ContentLayout WithFillerAfterResourceData(long fillerCount)
            {
                return BuildLayout(node => node.Path.EndsWith(".resS", StringComparison.Ordinal)
                    ? new[] { Segment.FromBytes(node.Data), Segment.Filler(fillerCount) }
                    : new[] { Segment.FromBytes(node.Data) });
            }

            public ContentLayout WithZerosBeforeResourceData(long zeroCount, out int movedStreams)
            {
                var serializedNode = Nodes.Single(n => (n.Flags & 4u) != 0);
                var resourceNode = Nodes.Single(n => n.Path.EndsWith(".resS", StringComparison.Ordinal));
                var patchedSerialized = (byte[])serializedNode.Data.Clone();
                movedStreams = ShiftStreamingOffsets(patchedSerialized, $"archive:/{serializedNode.Path}/{resourceNode.Path}", zeroCount);
                return BuildLayout(node =>
                {
                    if (ReferenceEquals(node.Data, serializedNode.Data))
                    {
                        return new[] { Segment.FromBytes(patchedSerialized) };
                    }
                    return ReferenceEquals(node.Data, resourceNode.Data)
                        ? new[] { Segment.Zeros(zeroCount), Segment.FromBytes(node.Data) }
                        : new[] { Segment.FromBytes(node.Data) };
                });
            }

            private static int ShiftStreamingOffsets(byte[] serialized, string streamPath, long shift)
            {
                var pathBytes = Encoding.UTF8.GetBytes(streamPath);
                int moved = 0;
                int searchFrom = 0;
                while (true)
                {
                    int relative = serialized.AsSpan(searchFrom).IndexOf(pathBytes);
                    if (relative < 0)
                    {
                        break;
                    }
                    int at = searchFrom + relative;
                    searchFrom = at + pathBytes.Length;
                    if (at < 16 || BinaryPrimitives.ReadInt32LittleEndian(serialized.AsSpan(at - 4, 4)) != pathBytes.Length)
                    {
                        continue;
                    }
                    var offsetSpan = serialized.AsSpan(at - 16, 8);
                    BinaryPrimitives.WriteInt64LittleEndian(offsetSpan, BinaryPrimitives.ReadInt64LittleEndian(offsetSpan) + shift);
                    moved++;
                }
                return moved;
            }

            private ContentLayout BuildLayout(Func<(string Path, uint Flags, byte[] Data), Segment[]> segmentsFor)
            {
                var segments = new List<Segment>();
                var nodes = new List<(long, long, uint, string)>();
                long offset = 0;
                foreach (var node in Nodes)
                {
                    long size = 0;
                    foreach (var segment in segmentsFor(node))
                    {
                        segments.Add(segment);
                        size += segment.Length;
                    }
                    nodes.Add((offset, size, node.Flags, node.Path));
                    offset += size;
                }
                return new ContentLayout(segments, nodes);
            }
        }

        private sealed class Segment
        {
            private static readonly byte[] FillerPattern = CreateFillerPattern();

            private Segment(byte[]? data, long length, byte[]? repeated = null)
            {
                Data = data;
                Length = length;
                Repeated = repeated;
            }

            public byte[]? Data { get; }
            public long Length { get; }
            public byte[]? Repeated { get; }
            public bool IsZeros => Data == null && Repeated == null;

            public static Segment FromBytes(byte[] data) => new(data, data.Length);

            public static Segment Zeros(long count) => new(null, count);

            public static Segment Filler(long count) => new(null, count, FillerPattern);

            private static byte[] CreateFillerPattern()
            {
                var pattern = new byte[16 * 1024];
                new Random(11).NextBytes(pattern);
                return pattern;
            }
        }

        private sealed class ContentLayout
        {
            private readonly long[] starts;

            public ContentLayout(List<Segment> segments, List<(long Offset, long Size, uint Flags, string Path)> nodes)
            {
                Segments = segments;
                Nodes = nodes;
                starts = new long[segments.Count];
                long position = 0;
                for (int i = 0; i < segments.Count; i++)
                {
                    starts[i] = position;
                    position += segments[i].Length;
                }
                TotalSize = position;
            }

            public List<Segment> Segments { get; }
            public List<(long Offset, long Size, uint Flags, string Path)> Nodes { get; }
            public long TotalSize { get; }

            public bool IsZeroRange(long start, int length)
            {
                for (int i = 0; i < Segments.Count; i++)
                {
                    if (Segments[i].IsZeros && starts[i] <= start && start + length <= starts[i] + Segments[i].Length)
                    {
                        return true;
                    }
                }
                return false;
            }

            public byte[] Read(long start, int length)
            {
                var result = new byte[length];
                long end = start + length;
                for (int i = 0; i < Segments.Count; i++)
                {
                    long segmentStart = starts[i];
                    long segmentEnd = segmentStart + Segments[i].Length;
                    long from = Math.Max(start, segmentStart);
                    long to = Math.Min(end, segmentEnd);
                    if (from >= to)
                    {
                        continue;
                    }
                    if (Segments[i].Data is { } data)
                    {
                        Buffer.BlockCopy(data, (int)(from - segmentStart), result, (int)(from - start), (int)(to - from));
                    }
                    else if (Segments[i].Repeated is { } repeated)
                    {
                        for (long position = from; position < to; position++)
                        {
                            result[position - start] = repeated[(position - segmentStart) % repeated.Length];
                        }
                    }
                }
                return result;
            }

            public void CopyTo(Stream output)
            {
                foreach (var segment in Segments)
                {
                    if (segment.Data != null)
                    {
                        output.Write(segment.Data);
                    }
                    else if (segment.Repeated is { } repeated)
                    {
                        for (long written = 0; written < segment.Length; written += repeated.Length)
                        {
                            output.Write(repeated, 0, (int)Math.Min(repeated.Length, segment.Length - written));
                        }
                    }
                    else if (output.CanSeek)
                    {
                        output.Seek(segment.Length, SeekOrigin.Current);
                    }
                    else
                    {
                        var zeros = new byte[1024 * 1024];
                        for (long written = 0; written < segment.Length; written += zeros.Length)
                        {
                            output.Write(zeros, 0, (int)Math.Min(zeros.Length, segment.Length - written));
                        }
                    }
                }
                if (output.CanSeek && output.Length < output.Position)
                {
                    output.SetLength(output.Position);
                }
            }
        }

        private sealed class ZeroRunLzmaEncoder
        {
            private const int MaxMatchLength = 273;
            private const int DictionarySize = 1 << 20;
            private readonly Stream output;
            private readonly ushort[] isMatch = NewProbabilities(12 << 4);
            private readonly ushort[] isRep = NewProbabilities(12);
            private readonly ushort[] isRepG0 = NewProbabilities(12);
            private readonly ushort[] isRep0Long = NewProbabilities(12 << 4);
            private readonly ushort[] literals = NewProbabilities(0x300 << 3);
            private readonly ushort[] lengthChoice = NewProbabilities(2);
            private readonly ushort[] lengthLow = NewProbabilities(16 << 3);
            private readonly ushort[] lengthMid = NewProbabilities(16 << 3);
            private readonly ushort[] lengthHigh = NewProbabilities(256);
            private ulong low;
            private uint range = 0xFFFFFFFF;
            private long cacheSize = 1;
            private byte cache;
            private int state;
            private byte previousByte;
            private long position;

            public ZeroRunLzmaEncoder(Stream output)
            {
                this.output = output;
                output.WriteByte((2 * 5 + 0) * 9 + 3);
                Span<byte> dictionary = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(dictionary, DictionarySize);
                output.Write(dictionary);
            }

            public void WriteBytes(byte[] data)
            {
                foreach (var value in data)
                {
                    EncodeLiteral(value);
                }
            }

            public void WriteZeros(long count)
            {
                if (count <= 0)
                {
                    return;
                }
                if (position == 0 || previousByte != 0)
                {
                    EncodeLiteral(0);
                    count--;
                }
                while (count >= 2)
                {
                    int length = (int)Math.Min(MaxMatchLength, count);
                    EncodeRepeatOfPreviousByte(length);
                    count -= length;
                }
                if (count == 1)
                {
                    EncodeLiteral(0);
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
                int posState = (int)(position & 3);
                EncodeBit(isMatch, (state << 4) + posState, 0);
                int baseIndex = 0x300 * (previousByte >> 5);
                int context = 1;
                bool matched = state >= 7;
                for (int i = 7; i >= 0; i--)
                {
                    int bit = (value >> i) & 1;
                    int index = context;
                    if (matched)
                    {
                        int matchBit = (previousByte >> i) & 1;
                        index += (1 + matchBit) << 8;
                        matched = matchBit == bit;
                    }
                    EncodeBit(literals, baseIndex + index, bit);
                    context = (context << 1) | bit;
                }
                state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6;
                previousByte = value;
                position++;
            }

            private void EncodeRepeatOfPreviousByte(int length)
            {
                int posState = (int)(position & 3);
                EncodeBit(isMatch, (state << 4) + posState, 1);
                EncodeBit(isRep, state, 1);
                EncodeBit(isRepG0, state, 0);
                EncodeBit(isRep0Long, (state << 4) + posState, 1);
                int symbol = length - 2;
                if (symbol < 8)
                {
                    EncodeBit(lengthChoice, 0, 0);
                    EncodeTree(lengthLow, posState << 3, 3, symbol);
                }
                else if (symbol < 16)
                {
                    EncodeBit(lengthChoice, 0, 1);
                    EncodeBit(lengthChoice, 1, 0);
                    EncodeTree(lengthMid, posState << 3, 3, symbol - 8);
                }
                else
                {
                    EncodeBit(lengthChoice, 0, 1);
                    EncodeBit(lengthChoice, 1, 1);
                    EncodeTree(lengthHigh, 0, 8, symbol - 16);
                }
                state = state < 7 ? 8 : 11;
                position += length;
            }

            private void EncodeTree(ushort[] probabilities, int offset, int bitCount, int symbol)
            {
                int node = 1;
                for (int i = bitCount - 1; i >= 0; i--)
                {
                    int bit = (symbol >> i) & 1;
                    EncodeBit(probabilities, offset + node, bit);
                    node = (node << 1) | bit;
                }
            }

            private void EncodeBit(ushort[] probabilities, int index, int bit)
            {
                uint probability = probabilities[index];
                uint bound = (range >> 11) * probability;
                if (bit == 0)
                {
                    range = bound;
                    probabilities[index] = (ushort)(probability + ((2048 - probability) >> 5));
                }
                else
                {
                    low += bound;
                    range -= bound;
                    probabilities[index] = (ushort)(probability - (probability >> 5));
                }
                while (range < (1u << 24))
                {
                    range <<= 8;
                    ShiftLow();
                }
            }

            private void ShiftLow()
            {
                if ((uint)low < 0xFF000000u || (uint)(low >> 32) == 1)
                {
                    byte carry = (byte)(low >> 32);
                    byte pending = cache;
                    do
                    {
                        output.WriteByte((byte)(pending + carry));
                        pending = 0xFF;
                    }
                    while (--cacheSize != 0);
                    cache = (byte)((uint)low >> 24);
                }
                cacheSize++;
                low = (uint)low << 8;
            }

            private static ushort[] NewProbabilities(int count)
            {
                var probabilities = new ushort[count];
                Array.Fill(probabilities, (ushort)1024);
                return probabilities;
            }
        }
    }
}
