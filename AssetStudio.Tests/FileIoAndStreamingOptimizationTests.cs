#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Containers;
using AssetStudio.Tests.LargeScaleBenchmarks;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class FileIoAndStreamingOptimizationTests
{
    private const long TwoGiB = 2L * 1024 * 1024 * 1024;
    private const long FourGiB = 4L * 1024 * 1024 * 1024;
    private const long AllocationGranularity = 64L * 1024;

    [Fact]
    public void StorageVolumeProfiler_GetProfileForMedia_DifferentiatesAllMediaKindsAndCompression()
    {
        StorageMediaKind[] allKinds =
        [
            StorageMediaKind.Hdd,
            StorageMediaKind.SataSsd,
            StorageMediaKind.NvmeSsd,
            StorageMediaKind.ExternalRemovable,
            StorageMediaKind.Network,
            StorageMediaKind.Unknown
        ];

        var uncompressed = new Dictionary<StorageMediaKind, StorageIoProfile>();
        var compressed = new Dictionary<StorageMediaKind, StorageIoProfile>();

        foreach (StorageMediaKind kind in allKinds)
        {
            StorageIoProfile plain = StorageVolumeProfiler.GetProfileForMedia(kind, isCompressed: false);
            StorageIoProfile comp = StorageVolumeProfiler.GetProfileForMedia(kind, isCompressed: true);

            Assert.Equal(kind, plain.MediaKind);
            Assert.Equal(kind, comp.MediaKind);
            AssertValidProfile(plain);
            AssertValidProfile(comp);

            uncompressed[kind] = plain;
            compressed[kind] = comp;

            if (kind != StorageMediaKind.Unknown)
            {
                Assert.NotEqual(plain, comp);
                Assert.True(comp.SequentialBufferBytes < plain.SequentialBufferBytes);
                Assert.True(comp.CoalesceGapBytes > plain.CoalesceGapBytes);
                Assert.True(comp.RandomReadAheadBytes < plain.RandomReadAheadBytes);
                Assert.True(comp.DirectReadThresholdBytes < plain.DirectReadThresholdBytes);
            }
            else
            {
                Assert.True(comp.RandomReadAheadBytes < plain.RandomReadAheadBytes);
                Assert.True(comp.CoalesceGapBytes > plain.CoalesceGapBytes);
            }
        }

        Assert.Equal(1, uncompressed[StorageMediaKind.Hdd].MaxConcurrentReads);
        Assert.Equal(1, compressed[StorageMediaKind.Hdd].MaxConcurrentReads);
        Assert.True(uncompressed[StorageMediaKind.Hdd].MaxConcurrentReads < uncompressed[StorageMediaKind.NvmeSsd].MaxConcurrentReads);
        Assert.True(uncompressed[StorageMediaKind.ExternalRemovable].MaxConcurrentReads < uncompressed[StorageMediaKind.NvmeSsd].MaxConcurrentReads);

        Assert.True(uncompressed[StorageMediaKind.Hdd].SequentialBufferBytes > uncompressed[StorageMediaKind.NvmeSsd].SequentialBufferBytes);
        Assert.True(uncompressed[StorageMediaKind.Network].SequentialBufferBytes > uncompressed[StorageMediaKind.NvmeSsd].SequentialBufferBytes);
        Assert.True(uncompressed[StorageMediaKind.Hdd].CoalesceGapBytes > uncompressed[StorageMediaKind.SataSsd].CoalesceGapBytes);
        Assert.True(uncompressed[StorageMediaKind.Network].CoalesceGapBytes > uncompressed[StorageMediaKind.SataSsd].CoalesceGapBytes);
        Assert.True(uncompressed[StorageMediaKind.Hdd].MaxCoalescedRegionBytes > uncompressed[StorageMediaKind.NvmeSsd].MaxCoalescedRegionBytes);
        Assert.True(uncompressed[StorageMediaKind.Network].MaxCoalescedRegionBytes > uncompressed[StorageMediaKind.NvmeSsd].MaxCoalescedRegionBytes);

        Assert.NotEqual(uncompressed[StorageMediaKind.Hdd], uncompressed[StorageMediaKind.SataSsd]);
        Assert.NotEqual(uncompressed[StorageMediaKind.SataSsd], uncompressed[StorageMediaKind.NvmeSsd]);
        Assert.NotEqual(uncompressed[StorageMediaKind.NvmeSsd], uncompressed[StorageMediaKind.ExternalRemovable]);
        Assert.NotEqual(uncompressed[StorageMediaKind.ExternalRemovable], uncompressed[StorageMediaKind.Network]);
        Assert.NotEqual(uncompressed[StorageMediaKind.Hdd], uncompressed[StorageMediaKind.Network]);
        Assert.NotEqual(uncompressed[StorageMediaKind.Unknown], uncompressed[StorageMediaKind.NvmeSsd]);
    }

    [Fact]
    public void StorageVolumeProfiler_CreateReadFileStreamOptions_SetsShareAndDistinguishesAccessPattern()
    {
        using var temp = new TempDirectoryScope();
        StorageIoProfile plainProfile = StorageVolumeProfiler.GetProfileForPath(temp.Path, isCompressed: false);
        StorageIoProfile compressedProfile = StorageVolumeProfiler.GetProfileForPath(temp.Path, isCompressed: true);

        FileStreamOptions seqPlain = StorageVolumeProfiler.CreateReadFileStreamOptions(temp.Path, FileAccessPattern.Sequential, isCompressed: false);
        FileStreamOptions randPlain = StorageVolumeProfiler.CreateReadFileStreamOptions(temp.Path, FileAccessPattern.Random, isCompressed: false);
        FileStreamOptions seqComp = StorageVolumeProfiler.CreateReadFileStreamOptions(temp.Path, FileAccessPattern.Sequential, isCompressed: true);
        FileStreamOptions randComp = StorageVolumeProfiler.CreateReadFileStreamOptions(temp.Path, FileAccessPattern.Random, isCompressed: true);

        AssertReadOptionsMatch(seqPlain, plainProfile.SequentialBufferBytes, plainProfile.PreferredSequentialOptions);
        AssertReadOptionsMatch(randPlain, plainProfile.RandomReadAheadBytes, plainProfile.PreferredRandomOptions);
        AssertReadOptionsMatch(seqComp, compressedProfile.SequentialBufferBytes, compressedProfile.PreferredSequentialOptions);
        AssertReadOptionsMatch(randComp, compressedProfile.RandomReadAheadBytes, compressedProfile.PreferredRandomOptions);
        Assert.True(seqPlain.BufferSize > randPlain.BufferSize);
        Assert.NotEqual(seqPlain.Options, randPlain.Options);
    }

    [Theory]
    [InlineData(256UL, false, 128)]
    [InlineData(1024UL, false, 512)]
    [InlineData(65536UL, false, 1024)]
    [InlineData(32UL, false, 16)]
    [InlineData(10UL, false, 16)]
    [InlineData(0UL, false, 128)]
    [InlineData(null, false, 128)]
    [InlineData(null, true, 512)]
    [InlineData(32UL, true, 512)]
    public void StorageVolumeProfiler_ComputeAdaptiveHandleLimit_RespectsOsHeadroomAndBounds(
        ulong? osSoftLimit,
        bool isWindows,
        int expected)
    {
        int actual = StorageVolumeProfiler.ComputeAdaptiveHandleLimit(osSoftLimit, isWindows);
        Assert.Equal(expected, actual);

        if (!isWindows && osSoftLimit is 256UL)
        {
            Assert.True(actual < 256);
        }
    }

    [Theory]
    [InlineData("nvme0n1p1", "nvme0n1")]
    [InlineData("sda1", "sda")]
    [InlineData("mmcblk0p2", "mmcblk0")]
    [InlineData("md0p1", "md0")]
    [InlineData("md0", "md0")]
    [InlineData("dm-0", "dm-0")]
    [InlineData("zram0", "zram0")]
    [InlineData("loop0p1", "loop0")]
    public void StorageVolumeProfiler_StripLinuxPartitionSuffix_HandlesBlockDeviceNames(string deviceName, string expectedBase)
    {
        Assert.Equal(expectedBase, StorageVolumeProfiler.StripLinuxPartitionSuffix(deviceName));
    }

    [Fact]
    public void StorageVolumeProfiler_GetProfileForPath_TempDirectoryAndEmptyPath_ReturnValidProfiles()
    {
        using var temp = new TempDirectoryScope();
        StorageIoProfile dirProfile = StorageVolumeProfiler.GetProfileForPath(temp.Path);
        Assert.True(Enum.IsDefined(dirProfile.MediaKind));
        AssertValidProfile(dirProfile);

        StorageIoProfile nullProfile = StorageVolumeProfiler.GetProfileForPath(null);
        Assert.Equal(StorageMediaKind.Unknown, nullProfile.MediaKind);
        AssertValidProfile(nullProfile);

        StorageIoProfile emptyProfile = StorageVolumeProfiler.GetProfileForPath("   ");
        Assert.Equal(StorageMediaKind.Unknown, emptyProfile.MediaKind);
        AssertValidProfile(emptyProfile);
    }

    [Fact]
    public async Task CentralFileHandlePool_CapsOpenHandlesAcrossManyFilesAndUnlocksOnTrim()
    {
        const int fileCount = 260;
        using var temp = new TempDirectoryScope();
        var paths = new string[fileCount];
        var payloads = new byte[fileCount][];

        for (int i = 0; i < fileCount; i++)
        {
            paths[i] = Path.Combine(temp.Path, $"asset_{i:D4}.bin");
            payloads[i] = CreateDeterministicPayload(2048 + (i % 7) * 513, seed: i + 1);
            File.WriteAllBytes(paths[i], payloads[i]);
        }

        using var pool = new CentralFileHandlePool();
        pool.MaxOpenHandles = 8;

        var streams = new List<RandomAccessFileStream>(fileCount);
        try
        {
            for (int i = 0; i < fileCount; i++)
            {
                streams.Add(new RandomAccessFileStream(pool, paths[i], payloads[i].Length));
            }

            Assert.Equal(0, pool.ActiveOpenHandleCount);

            for (int i = 0; i < fileCount; i++)
            {
                byte[] actual = ReadAllFromStart(streams[i]);
                Assert.Equal(payloads[i], actual);
            }

            Assert.InRange(pool.ActiveOpenHandleCount, 1, 8);
            Assert.True(pool.EvictionCount > 0);

            Parallel.For(0, fileCount * 2, new ParallelOptions { MaxDegreeOfParallelism = 8 }, iteration =>
            {
                int index = iteration % fileCount;
                using var clone = (RandomAccessFileStream)streams[index].CloneWithIndependentPosition();
                byte[] actual = ReadAllFromStart(clone);
                Assert.Equal(payloads[index], actual);
            });

            Task[] asyncTasks = Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
            {
                for (int i = worker; i < fileCount; i += 8)
                {
                    using var clone = (RandomAccessFileStream)streams[i].CloneWithIndependentPosition();
                    byte[] buffer = new byte[payloads[i].Length];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = await clone.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset));
                        Assert.True(read > 0);
                        offset += read;
                    }
                    Assert.Equal(payloads[i], buffer);
                }
            })).ToArray();
            await Task.WhenAll(asyncTasks);

            Assert.InRange(pool.ActiveOpenHandleCount, 1, 8);
            Assert.True(pool.EvictionCount > 0);
            Assert.True(pool.ReopenCount > 0);

            int trimmed = pool.TrimIdleHandles();
            Assert.True(trimmed > 0);
            Assert.Equal(0, pool.ActiveOpenHandleCount);

            for (int i = 0; i < fileCount; i++)
            {
                string renamed = paths[i] + ".moved";
                File.Move(paths[i], renamed);
                Assert.True(File.Exists(renamed));
                File.Delete(renamed);
                Assert.False(File.Exists(renamed));
            }
        }
        finally
        {
            for (int i = 0; i < streams.Count; i++)
            {
                streams[i].Dispose();
            }
        }
    }

    [Fact]
    public void CentralFileHandlePool_EvictsTrueLruTailAndPreservesRecentlyTouchedMruEntry()
    {
        using var temp = new TempDirectoryScope();
        using var pool = new CentralFileHandlePool();
        pool.MaxOpenHandles = 4;

        var entries = new CentralFileHandlePool.PoolEntry[5];
        try
        {
            for (int i = 0; i < entries.Length; i++)
            {
                string filePath = Path.Combine(temp.Path, $"lru_{i}.bin");
                File.WriteAllBytes(filePath, CreateDeterministicPayload(512, seed: i + 10));
                entries[i] = pool.AcquireEntry(filePath, 512);
            }

            for (int i = 0; i < 4; i++)
            {
                using var lease = pool.AcquireLease(entries[i]);
                Assert.True(lease.IsValid);
            }

            Assert.Equal(4, pool.ActiveOpenHandleCount);
            Assert.Equal(0, pool.EvictionCount);

            using (var touchOldest = pool.AcquireLease(entries[0]))
            {
                Assert.True(touchOldest.IsValid);
            }

            using (var openFifth = pool.AcquireLease(entries[4]))
            {
                Assert.True(openFifth.IsValid);
            }

            Assert.Equal(4, pool.ActiveOpenHandleCount);
            Assert.Equal(1, pool.EvictionCount);
            Assert.True(pool.IsEntryOpen(entries[0]));
            Assert.False(pool.IsEntryOpen(entries[1]));
            Assert.True(pool.IsEntryOpen(entries[2]));
            Assert.True(pool.IsEntryOpen(entries[3]));
            Assert.True(pool.IsEntryOpen(entries[4]));

            using (var reopenFirstEvicted = pool.AcquireLease(entries[1]))
            {
                Assert.True(reopenFirstEvicted.IsValid);
            }

            Assert.Equal(4, pool.ActiveOpenHandleCount);
            Assert.Equal(1, pool.ReopenCount);
            Assert.Equal(2, pool.EvictionCount);
            Assert.True(pool.IsEntryOpen(entries[1]));
            Assert.False(pool.IsEntryOpen(entries[2]));
            Assert.True(pool.IsEntryOpen(entries[0]));
        }
        finally
        {
            for (int i = 0; i < entries.Length; i++)
            {
                if (entries[i] != null)
                {
                    pool.ReleaseEntry(entries[i]);
                }
            }
        }
    }

    [Fact]
    public void CentralFileHandlePool_Dispose_ClosesAllHandlesAndUnlocksFilesImmediately()
    {
        using var temp = new TempDirectoryScope();
        var paths = new string[8];
        var streams = new RandomAccessFileStream[8];
        var pool = new CentralFileHandlePool();
        pool.MaxOpenHandles = 8;

        try
        {
            for (int i = 0; i < paths.Length; i++)
            {
                paths[i] = Path.Combine(temp.Path, $"dispose_{i}.bin");
                byte[] data = CreateDeterministicPayload(1024, seed: 100 + i);
                File.WriteAllBytes(paths[i], data);
                streams[i] = new RandomAccessFileStream(pool, paths[i], data.Length);
                Assert.Equal(data, ReadAllFromStart(streams[i]));
            }

            Assert.Equal(8, pool.ActiveOpenHandleCount);
            pool.Dispose();
            Assert.Equal(0, pool.ActiveOpenHandleCount);

            foreach (string filePath in paths)
            {
                File.Delete(filePath);
                Assert.False(File.Exists(filePath));
            }
        }
        finally
        {
            for (int i = 0; i < streams.Length; i++)
            {
                streams[i]?.Dispose();
            }
            pool.Dispose();
        }
    }

    [Fact]
    public async Task RandomAccessFileStream_AndSubStream_CloneWithIndependentPosition_IsolatesConcurrentReads()
    {
        const int fileSize = 256 * 1024;
        const int sliceOffset = 4096;
        const int sliceLength = 192 * 1024;

        using var temp = new TempDirectoryScope();
        string filePath = Path.Combine(temp.Path, "concurrent.bin");
        byte[] fullPayload = CreateDeterministicPayload(fileSize, seed: 73);
        File.WriteAllBytes(filePath, fullPayload);

        using var pool = new CentralFileHandlePool();
        pool.MaxOpenHandles = 4;

        using var randomAccess = new RandomAccessFileStream(pool, filePath, fileSize);
        using var subStream = new SubStream(filePath, sliceOffset, sliceLength);

        randomAccess.Position = 1234;
        subStream.Position = 2345;

        await VerifyConcurrentClonedReadsAsync(randomAccess, fullPayload, baseOffset: 0, workerCount: 8);
        await VerifyConcurrentClonedReadsAsync(subStream, fullPayload, baseOffset: sliceOffset, workerCount: 8);

        Assert.Equal(1234, randomAccess.Position);
        Assert.Equal(2345, subStream.Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FileReader_Clone_NestedSubStreams_RemainReadableAfterOriginalDisposal(bool fileBacked)
    {
        const int innerOffset = 1000;
        const int innerLength = 4000;
        const int outerOffset = 500;
        const int outerLength = 2000;

        using var temp = new TempDirectoryScope();
        byte[] payload = CreateDeterministicPayload(8192, seed: fileBacked ? 55 : 89);
        byte[] expected = payload.AsSpan(innerOffset + outerOffset, outerLength).ToArray();

        Stream backing;
        if (fileBacked)
        {
            string filePath = Path.Combine(temp.Path, "nested_source.bin");
            File.WriteAllBytes(filePath, payload);
            backing = new FileStream(filePath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete
            });
        }
        else
        {
            backing = new MemoryStream(payload, writable: false);
        }

        var inner = new SubStream(backing, innerOffset, innerLength, leaveOpen: false);
        var outer = new SubStream(inner, outerOffset, outerLength, leaveOpen: false);
        var original = FileReader.OpenPlain(fileBacked ? "nested_fs.bin" : "nested_ms.bin", outer);
        FileReader clone;

        using (original)
        {
            clone = original.Clone();
        }

        using (clone)
        {
            Assert.False(outer.CanRead);
            Assert.False(inner.CanRead);
            Assert.False(backing.CanRead);

            Assert.Equal(outerLength, clone.BaseStream.Length);
            clone.Position = 0;
            byte[] fullRead = clone.ReadBytes(outerLength);
            Assert.Equal(expected, fullRead);

            clone.Position = 777;
            byte[] middleRead = clone.ReadBytes(333);
            Assert.Equal(expected.AsSpan(777, 333).ToArray(), middleRead);
        }
    }

    [Fact]
    public void MmapProjectIndexSidecar_WindowedMode_MapsOnlyActiveWindowAndMatchesDirectMode()
    {
        using var temp = new TempDirectoryScope();
        string idxPath = Path.Combine(temp.Path, "project.idx");
        const string signature = "sig-windowed-validation-001";
        const int schemaVersion = 7;

        var handles = CreateSyntheticHandles(sourceCount: 10, assetsPerSource: 250);
        Assert.True(MmapProjectIndexSidecar.TryStageSidecar(
            idxPath,
            signature,
            schemaVersion,
            handles,
            caseSensitivePaths: false,
            out string stagedPath));
        Assert.True(MmapProjectIndexSidecar.TryPublishStagedSidecar(stagedPath, idxPath, alreadyValidated: true));

        long fileLength = new FileInfo(idxPath).Length;
        Assert.True(fileLength > 128 * 1024);

        const long fullMapThreshold = 4096;
        const long windowSize = 64 * 1024;
        long directThreshold = fileLength + 1024;

        using (var directSnapshot = OpenSnapshotRequired(idxPath, signature, schemaVersion, directThreshold, windowSize))
        using (var windowedSnapshot = OpenSnapshotRequired(idxPath, signature, schemaVersion, fullMapThreshold, windowSize))
        {
            Assert.False(directSnapshot.IsWindowed);
            Assert.True(windowedSnapshot.IsWindowed);
            Assert.Equal(0L, windowedSnapshot.MappedWindowBytes);

            Assert.Throws<NotSupportedException>(() => { _ = windowedSnapshot.FileBytes.Length; });
            Assert.Throws<NotSupportedException>(() => { _ = windowedSnapshot.SourceFiles.Length; });
            Assert.Throws<NotSupportedException>(() => { _ = windowedSnapshot.Records.Length; });
            Assert.Throws<NotSupportedException>(() => { _ = windowedSnapshot.StringPool.Length; });
            Assert.Throws<NotSupportedException>(() => { _ = windowedSnapshot.GetUtf8Span(0, 1).Length; });

            Assert.Equal(MmapProjectIndexSidecar.CurrentFormatVersion, directSnapshot.FormatVersion);
            Assert.Equal(MmapProjectIndexSidecar.CurrentFormatVersion, windowedSnapshot.FormatVersion);
            Assert.Throws<NotSupportedException>(() => { _ = directSnapshot.SourceFiles.Length; });
            Assert.Throws<NotSupportedException>(() => { _ = directSnapshot.Records.Length; });

            var directEnumerated = directSnapshot.EnumerateAssets().ToList();
            var windowedEnumerated = windowedSnapshot.EnumerateAssets().ToList();
            Assert.Equal(directSnapshot.RecordCount, directEnumerated.Count);
            Assert.Equal(directEnumerated, windowedEnumerated);
            Assert.InRange(windowedSnapshot.MappedWindowBytes, 1L, fileLength - 1);

            var directSlice = new List<MmapAssetRecordData>();
            var windowedSlice = new List<MmapAssetRecordData>();
            int offset = 0;
            while (offset < directSnapshot.RecordCount)
            {
                int count = Math.Min(128, directSnapshot.RecordCount - offset);
                Assert.True(directSnapshot.TryReadAssetSlice(offset, count, directSlice));
                Assert.True(windowedSnapshot.TryReadAssetSlice(offset, count, windowedSlice));
                Assert.Equal(directSlice, windowedSlice);
                offset += count;
            }
            Assert.InRange(windowedSnapshot.MappedWindowBytes, 1L, fileLength - 1);

            int sampleLen = Math.Min(16, (int)Math.Min(directSnapshot.StringPool.Length, int.MaxValue));
            if (sampleLen > 0)
            {
                string directSample = directSnapshot.GetString(0, sampleLen);
                string windowedSample = windowedSnapshot.GetString(0, sampleLen);
                Assert.Equal(directSample, windowedSample);

                byte[] utf8Buf = new byte[sampleLen];
                Assert.False(windowedSnapshot.TryCopyUtf8Bytes(0, sampleLen, utf8Buf.AsSpan(0, sampleLen - 1)));
                Assert.True(windowedSnapshot.TryCopyUtf8Bytes(0, sampleLen, utf8Buf));
                Assert.Equal(directSnapshot.StringPool.Slice(0, sampleLen).ToArray(), utf8Buf);
                Assert.InRange(windowedSnapshot.MappedWindowBytes, 1L, fileLength - 1);
            }
        }

        Assert.True(MmapProjectIndexSidecar.TryLoadHandles(idxPath, signature, schemaVersion, directThreshold, out var directHandles, windowSize));
        Assert.True(MmapProjectIndexSidecar.TryLoadHandles(idxPath, signature, schemaVersion, fullMapThreshold, out var windowedHandles, windowSize));
        AssertHandleListsEqual(directHandles, windowedHandles);

        var directArena = new ProjectIndex();
        var windowedArena = new ProjectIndex();
        Assert.True(MmapProjectIndexSidecar.TryLoadIntoArena(
            idxPath, signature, schemaVersion, directArena, directThreshold, out var directMeta, out bool directMissingPaths, windowSize));
        Assert.True(MmapProjectIndexSidecar.TryLoadIntoArena(
            idxPath, signature, schemaVersion, windowedArena, fullMapThreshold, out var windowedMeta, out bool windowedMissingPaths, windowSize));
        Assert.Equal(directMissingPaths, windowedMissingPaths);
        Assert.True(directMissingPaths);
        Assert.Equal(directMeta, windowedMeta);
        AssertHandleListsEqual(directArena.GetHandles().ToList(), windowedArena.GetHandles().ToList());

        var allowed = new HashSet<(string SerializedFileName, string OriginalPath)>
        {
            (directMeta![0].SerializedFileName, directMeta[0].OriginalPath),
            (directMeta[2].SerializedFileName, directMeta[2].OriginalPath)
        };
        var directFiltered = new ProjectIndex();
        var windowedFiltered = new ProjectIndex();
        Assert.True(MmapProjectIndexSidecar.TryLoadFilteredIntoArena(
            idxPath, signature, schemaVersion, allowed, directFiltered, directThreshold, out var directFilteredMeta, windowSize));
        Assert.True(MmapProjectIndexSidecar.TryLoadFilteredIntoArena(
            idxPath, signature, schemaVersion, allowed, windowedFiltered, fullMapThreshold, out var windowedFilteredMeta, windowSize));
        Assert.Equal(directFilteredMeta, windowedFilteredMeta);
        Assert.Equal(500, windowedFiltered.Count);
        AssertHandleListsEqual(directFiltered.GetHandles().ToList(), windowedFiltered.GetHandles().ToList());

        File.Delete(idxPath);
        Assert.False(File.Exists(idxPath));
    }

    [Theory]
    [InlineData(0L, AllocationGranularity)]
    [InlineData(1L, AllocationGranularity)]
    [InlineData(AllocationGranularity, AllocationGranularity)]
    [InlineData(AllocationGranularity + 1L, AllocationGranularity * 2)]
    [InlineData(long.MaxValue, long.MaxValue - (long.MaxValue % AllocationGranularity))]
    [InlineData(long.MaxValue - 1L, long.MaxValue - (long.MaxValue % AllocationGranularity))]
    [InlineData(long.MaxValue - 65535L, long.MaxValue - (long.MaxValue % AllocationGranularity))]
    [InlineData(long.MaxValue - 65536L, long.MaxValue - (long.MaxValue % AllocationGranularity))]
    public void MmapProjectIndexSidecar_NormalizeWindowSize_HandlesBoundariesWithoutOverflow(long input, long expected)
    {
        long normalized = MmapProjectIndexSidecar.NormalizeWindowSize(input);
        Assert.Equal(expected, normalized);
        Assert.True(normalized > 0);
        Assert.Equal(0L, normalized % AllocationGranularity);
    }

    [Fact]
    public async Task ObjectReader_BoundedStreamAndIncrementalHelpers_RespectBoundsAndPreserveBaseStream()
    {
        const int prefixLen = 128;
        const int payloadLen = 200 * 1024;
        const int sentinelLen = 256;
        const byte sentinelByte = 0xA5;

        byte[] prefix = CreateDeterministicPayload(prefixLen, seed: 3);
        byte[] payload = CreateDeterministicPayload(payloadLen, seed: 41);
        byte[] sentinel = new byte[sentinelLen];
        Array.Fill(sentinel, sentinelByte);

        byte[] combined = new byte[prefixLen + payloadLen + sentinelLen];
        Buffer.BlockCopy(prefix, 0, combined, 0, prefixLen);
        Buffer.BlockCopy(payload, 0, combined, prefixLen, payloadLen);
        Buffer.BlockCopy(sentinel, 0, combined, prefixLen + payloadLen, sentinelLen);

        SerializedFile serializedFile = CreateMinimalSerializedFile();
        using var backing = new MemoryStream(combined, writable: false);
        using var baseReader = new EndianBinaryReader(backing, EndianType.LittleEndian);
        var info = new ObjectInfo
        {
            m_PathID = 99L,
            byteStart = prefixLen,
            byteSize = payloadLen,
            classID = (int)ClassIDType.TextAsset
        };
        var objReader = new ObjectReader(baseReader, serializedFile, info);

        using (Stream bounded = objReader.CreateBoundedStream())
        {
            Assert.True(bounded.CanRead);
            Assert.True(bounded.CanSeek);
            Assert.False(bounded.CanWrite);
            Assert.Equal(payloadLen, bounded.Length);
            Assert.Equal(0L, bounded.Position);

            byte[] chunkBuffer = new byte[16384];
            using var arrayReadOut = new MemoryStream(payloadLen);
            int read;
            while ((read = bounded.Read(chunkBuffer, 0, chunkBuffer.Length)) > 0)
            {
                arrayReadOut.Write(chunkBuffer, 0, read);
            }
            Assert.Equal(payload, arrayReadOut.ToArray());
            Assert.Equal(0, bounded.Read(chunkBuffer, 0, chunkBuffer.Length));

            bounded.Position = 0;
            byte[] oversizedSpan = new byte[payloadLen + sentinelLen];
            Array.Fill(oversizedSpan, (byte)0x5C);
            int totalSpanRead = 0;
            while (totalSpanRead < oversizedSpan.Length)
            {
                int n = bounded.Read(oversizedSpan.AsSpan(totalSpanRead));
                if (n == 0)
                {
                    break;
                }
                totalSpanRead += n;
            }
            Assert.Equal(payloadLen, totalSpanRead);
            Assert.Equal(payload, oversizedSpan.AsSpan(0, payloadLen).ToArray());
            Assert.All(oversizedSpan.AsSpan(payloadLen).ToArray(), b => Assert.Equal((byte)0x5C, b));

            Assert.Equal(payloadLen - 1, bounded.Seek(-1, SeekOrigin.End));
            Assert.Equal(payload[^1], bounded.ReadByte());
            Assert.Equal(-1, bounded.ReadByte());
            Assert.Throws<ArgumentOutOfRangeException>(() => bounded.Position = -1);
            Assert.Throws<ArgumentOutOfRangeException>(() => bounded.Position = payloadLen + 1);
            Assert.Throws<ArgumentOutOfRangeException>(() => bounded.Seek(1, SeekOrigin.End));

            Assert.Equal(0L, bounded.Seek(0, SeekOrigin.Begin));
            byte[] asyncBuf = new byte[payloadLen + 64];
            int asyncOffset = 0;
            while (asyncOffset < asyncBuf.Length)
            {
                int n = await bounded.ReadAsync(asyncBuf.AsMemory(asyncOffset));
                if (n == 0)
                {
                    break;
                }
                asyncOffset += n;
            }
            Assert.Equal(payloadLen, asyncOffset);
            Assert.Equal(payload, asyncBuf.AsSpan(0, payloadLen).ToArray());

            Assert.Equal(payloadLen - 17, bounded.Seek(payloadLen - 17, SeekOrigin.Begin));
            byte[] tailBuf = new byte[64];
            int tailRead = await bounded.ReadAsync(tailBuf, 0, tailBuf.Length, CancellationToken.None);
            Assert.Equal(17, tailRead);
            Assert.Equal(payload.AsSpan(payloadLen - 17, 17).ToArray(), tailBuf.AsSpan(0, 17).ToArray());
        }

        Assert.True(backing.CanRead);
        backing.Position = prefixLen + payloadLen;
        Assert.Equal(sentinelByte, backing.ReadByte());

        objReader.Position = prefixLen;
        using (var incOut = new MemoryStream(payloadLen))
        {
            byte[] scratch = new byte[7777];
            int n;
            while ((n = objReader.ReadIncremental(scratch)) > 0)
            {
                incOut.Write(scratch, 0, n);
            }
            Assert.Equal(payload, incOut.ToArray());
            Assert.Equal(prefixLen + payloadLen, backing.Position);
            Assert.Equal(0, objReader.ReadIncremental(scratch));
        }

        objReader.Position = prefixLen + 1000;
        using (var copyOut = new MemoryStream(payloadLen - 1000))
        {
            long copied = objReader.CopyRemainingTo(copyOut, bufferSize: 4096);
            Assert.Equal(payloadLen - 1000, copied);
            Assert.Equal(payload.AsSpan(1000).ToArray(), copyOut.ToArray());
            Assert.Equal(prefixLen + payloadLen, backing.Position);
        }

        var negativeStartInfo = new ObjectInfo { m_PathID = 100L, byteStart = -1, byteSize = 16, classID = (int)ClassIDType.TextAsset };
        var negativeReader = new ObjectReader(baseReader, serializedFile, negativeStartInfo);
        Assert.Throws<EndOfStreamException>(() => negativeReader.CreateBoundedStream());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ResourceReader_WriteData_ThrowsEndOfStreamOnTruncatedSource(bool simulateMidReadEof, bool useMemoryBudget)
    {
        const int declaredSize = 300 * 1024;
        byte[] truncatedData = CreateDeterministicPayload(90 * 1024, seed: 23);

        using var temp = new TempDirectoryScope();
        string outputPath = Path.Combine(temp.Path, "truncated_output.bin");

        using Stream source = simulateMidReadEof
            ? new TruncatedMidReadStream(truncatedData, declaredLength: declaredSize)
            : new MemoryStream(truncatedData, writable: false);
        using var binaryReader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
        var resourceReader = new ResourceReader(binaryReader, offset: 0, size: declaredSize);

        var policy = new MemoryBudgetPolicy
        {
            MaxExportMemoryBytes = 1024L * 1024L,
            MaxIoConcurrency = 2
        };
        using var budget = useMemoryBudget ? new MemoryBudgetTracker(policy) : null;

        Assert.Throws<EndOfStreamException>(() => resourceReader.WriteData(outputPath, budget));
    }

    [Fact]
    public async Task LargeSparseFile_Beyond4GiBAndAvailableRam_StreamsBitExactAt64BitOffsets()
    {
        const int markerLength = 16 * 1024;
        long availablePhys = new SystemMemorySensor().Capture(0, 0).AvailablePhysicalMemoryBytes;
        long gcAvailable = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        long ramBaseline = Math.Max(availablePhys, gcAvailable);
        long desiredLength = ramBaseline > 0
            ? checked(ramBaseline + TwoGiB)
            : FourGiB + TwoGiB;
        long logicalLength = Math.Max(FourGiB + 2L * 1024 * 1024, desiredLength);
        logicalLength = (logicalLength + AllocationGranularity - 1L) & ~(AllocationGranularity - 1L);

        long offset0 = 0L;
        long offset2G = TwoGiB + 4096L;
        long offset4G = FourGiB + 8192L;
        long offsetTail = logicalLength - AllocationGranularity;

        byte[] marker0 = CreateNonZeroMarkerPayload(markerLength, seed: 11);
        byte[] marker2G = CreateNonZeroMarkerPayload(markerLength, seed: 29);
        byte[] marker4G = CreateNonZeroMarkerPayload(markerLength, seed: 47);
        byte[] markerTail = CreateNonZeroMarkerPayload(markerLength, seed: 61);

        (long Offset, byte[] Expected)[] markers =
        [
            (offset0, marker0),
            (offset2G, marker2G),
            (offset4G, marker4G),
            (offsetTail, markerTail)
        ];

        using var temp = new TempDirectoryScope();
        string sparsePath = Path.Combine(temp.Path, "huge_sparse.bin");
        string resourceOutPlain = Path.Combine(temp.Path, "resource_4g_plain.bin");
        string resourceOutBudget = Path.Combine(temp.Path, "resource_4g_budget.bin");

        SparseFileSupport.CreateSparseFile(sparsePath, logicalLength, marker0, offsetTail, markerTail);
        using (var patchStream = new FileStream(sparsePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            RandomAccess.Write(patchStream.SafeFileHandle, marker2G, offset2G);
            RandomAccess.Write(patchStream.SafeFileHandle, marker4G, offset4G);
            patchStream.Flush(flushToDisk: false);
        }

        Assert.Equal(logicalLength, new FileInfo(sparsePath).Length);
        Assert.True(logicalLength > FourGiB);
        if (ramBaseline > 0)
        {
            Assert.True(logicalLength > ramBaseline);
        }
        if (SparseFileSupport.TryGetPhysicalAllocatedBytes(sparsePath, out long physicalBytes))
        {
            Assert.True(physicalBytes < 16L * 1024 * 1024);
        }

        SerializedFile serializedFile = CreateMinimalSerializedFile();
        var policy = new MemoryBudgetPolicy
        {
            MaxExportMemoryBytes = 1024L * 1024L,
            MaxIoConcurrency = 2
        };

        long totalAllocBefore = GC.GetTotalAllocatedBytes(precise: true);

        using (var pool = new CentralFileHandlePool())
        using (var raStream = new RandomAccessFileStream(pool, sparsePath, logicalLength))
        using (var budget = new MemoryBudgetTracker(policy))
        {
            pool.MaxOpenHandles = 8;

            Task[] concurrentTasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
            {
                using var clone = (RandomAccessFileStream)raStream.CloneWithIndependentPosition();
                byte[] buffer = new byte[markerLength];
                for (int round = 0; round < markers.Length; round++)
                {
                    var target = markers[(worker + round) % markers.Length];
                    clone.Position = target.Offset;
                    ReadExactlyFromStream(clone, buffer);
                    Assert.Equal(target.Expected, buffer);
                }
            })).ToArray();

            await Task.WhenAll(concurrentTasks);

            using (var sub4G = new SubStream(sparsePath, offset4G, markerLength))
            using (var sub4GClone = (SubStream)((IIndependentPositionStream)sub4G).CloneWithIndependentPosition())
            using (var subTail = new SubStream(sparsePath, offsetTail, markerLength))
            {
                byte[] buf4G = new byte[markerLength];
                ReadExactlyFromStream(sub4G, buf4G);
                Assert.Equal(marker4G, buf4G);

                byte[] buf4GClone = new byte[markerLength];
                Assert.Equal(markerLength, sub4GClone.ReadAt(0, buf4GClone, 0, markerLength));
                Assert.Equal(marker4G, buf4GClone);

                byte[] bufTail = new byte[markerLength];
                ReadExactlyFromStream(subTail, bufTail);
                Assert.Equal(markerTail, bufTail);
            }

            using (var objStream = new RandomAccessFileStream(pool, sparsePath, logicalLength))
            using (var objBaseReader = new EndianBinaryReader(objStream, EndianType.LittleEndian))
            {
                var objInfo = new ObjectInfo
                {
                    m_PathID = 404L,
                    byteStart = offset4G,
                    byteSize = markerLength,
                    classID = (int)ClassIDType.TextAsset
                };
                var objReader = new ObjectReader(objBaseReader, serializedFile, objInfo);

                using (Stream bounded = objReader.CreateBoundedStream())
                {
                    Assert.Equal(markerLength, bounded.Length);
                    byte[] boundedBuf = new byte[markerLength];
                    ReadExactlyFromStream(bounded, boundedBuf);
                    Assert.Equal(marker4G, boundedBuf);
                    Assert.Equal(0, bounded.Read(boundedBuf, 0, 1));
                }

                objReader.Reset();
                Assert.Equal(offset4G, objReader.Position);
                byte[] incBuf = new byte[markerLength];
                int incCopied = 0;
                while (incCopied < markerLength)
                {
                    int n = objReader.ReadIncremental(incBuf.AsSpan(incCopied));
                    Assert.True(n > 0);
                    incCopied += n;
                }
                Assert.Equal(marker4G, incBuf);

                objReader.Reset();
                using var copyTarget = new MemoryStream(markerLength);
                Assert.Equal(markerLength, objReader.CopyRemainingTo(copyTarget, bufferSize: 4096));
                Assert.Equal(marker4G, copyTarget.ToArray());
            }

            using (var resStream = new RandomAccessFileStream(pool, sparsePath, logicalLength))
            using (var resReader = new BinaryReader(resStream, Encoding.UTF8))
            {
                var resource = new ResourceReader(resReader, offset4G, markerLength);
                Assert.Equal(markerLength, resource.LongSize);

                resource.WriteData(resourceOutPlain);
                Assert.Equal(marker4G, File.ReadAllBytes(resourceOutPlain));

                resource.WriteData(resourceOutBudget, budget);
                Assert.Equal(marker4G, File.ReadAllBytes(resourceOutBudget));
            }

            pool.TrimIdleHandles();
            Assert.Equal(0, pool.ActiveOpenHandleCount);
        }

        long totalAllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - totalAllocBefore;
        Assert.InRange(totalAllocatedBytes, 0L, 64L * 1024 * 1024 - 1L);

        File.Delete(sparsePath);
        Assert.False(File.Exists(sparsePath));
    }

    [Fact]
    public void ProjectScanner_AndImportHelper_SinglePassDiscoveryMergesSplitAssets()
    {
        using var temp = new TempDirectoryScope();
        string scanRoot = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(scanRoot);

        byte[] bundleBytes = BuildUnityFsV6Bundle(
            [new SyntheticBundleNode("CAB-scan/data.assets", CreateDeterministicPayload(512, seed: 5))],
            CompressionType.Lz4,
            CompressionType.Lz4,
            blocksInfoAtEnd: false,
            splitBlockSize: 512);
        File.WriteAllBytes(Path.Combine(scanRoot, "scene.bundle"), bundleBytes);

        byte[] serializedBytes = SyntheticSerializedFile.BuildTextAssets([(1, "alpha", "hello")], out _);
        File.WriteAllBytes(Path.Combine(scanRoot, "shared.assets"), serializedBytes);

        byte[] part0 = CreateDeterministicPayload(1200, seed: 1);
        byte[] part1 = CreateDeterministicPayload(1500, seed: 2);
        byte[] part2 = CreateDeterministicPayload(900, seed: 3);
        File.WriteAllBytes(Path.Combine(scanRoot, "splitdata.bin.split0"), part0);
        File.WriteAllBytes(Path.Combine(scanRoot, "splitdata.bin.split1"), part1);
        File.WriteAllBytes(Path.Combine(scanRoot, "splitdata.bin.split2"), part2);

        File.WriteAllBytes(Path.Combine(scanRoot, "extra.bin"), CreateDeterministicPayload(256, seed: 9));

        ProjectScanResult scanResult = ProjectScanner.ScanFolder(scanRoot);
        Assert.Equal(6, scanResult.TotalFiles);
        Assert.Equal(1, scanResult.UnityBundleCount);
        Assert.Equal(1, scanResult.SerializedFileCount);
        Assert.Equal(0, scanResult.ErrorCount);
        Assert.Contains(scanResult.SampleUnityBundles, p => p.EndsWith("scene.bundle", StringComparison.OrdinalIgnoreCase));

        string[] discoveredPaths = scanResult.Files.Select(static f => f.Path).ToArray();
        ImportHelper.MergeSplitAssetsFromDiscoveredFiles(discoveredPaths);

        string mergedPath = Path.Combine(scanRoot, "splitdata.bin");
        Assert.True(File.Exists(mergedPath));
        byte[] expectedMerged = ConcatBytes(ConcatBytes(part0, part1), part2);
        Assert.Equal(expectedMerged, File.ReadAllBytes(mergedPath));
    }

    [Fact]
    public void ProjectScanner_ReportsSmoothMonotonicProgress_AcrossMultiThreadedScan()
    {
        using var temp = new TempDirectoryScope();
        string scanRoot = Path.Combine(temp.Path, "smooth_progress");
        Directory.CreateDirectory(scanRoot);

        const int fileCount = 1200;
        byte[] payload = CreateDeterministicPayload(64, seed: 31);
        for (int i = 0; i < fileCount; i++)
        {
            string sub = Path.Combine(scanRoot, $"d{i % 8}");
            if (i < 8)
            {
                Directory.CreateDirectory(sub);
            }

            File.WriteAllBytes(Path.Combine(sub, $"f_{i:D4}.dat"), payload);
        }

        var reports = new List<ScanProgress>();
        var gate = new object();
        var progress = new DelegateProgress<ScanProgress>(p =>
        {
            lock (gate)
            {
                reports.Add(p);
            }
        });

        ProjectScanResult scanResult = ProjectScanner.ScanFolder(scanRoot, CancellationToken.None, progress);
        Assert.Equal(fileCount, scanResult.TotalFiles);
        Assert.True(reports.Count >= 12, $"Expected smooth multi-thread progress updates, got only {reports.Count}.");

        int prevScanned = 0;
        int maxGap = 0;
        for (int i = 0; i < reports.Count; i++)
        {
            ScanProgress report = reports[i];
            Assert.Equal(fileCount, report.TotalFiles);
            Assert.True(report.ScannedFiles >= prevScanned, $"Progress moved backwards at index {i}: {report.ScannedFiles} < {prevScanned}.");
            int gap = report.ScannedFiles - prevScanned;
            if (gap > maxGap)
            {
                maxGap = gap;
            }

            prevScanned = report.ScannedFiles;
        }

        Assert.Equal(fileCount, reports[^1].ScannedFiles);
        int maxAllowedGap = Math.Max(256, AssetsManager.GetConfiguredThreadCount("ASSETSTUDIO_SCAN_THREADS", 0.6) * 24 + 64);
        Assert.True(maxGap <= maxAllowedGap, $"Unexpectedly large unreported gap of {maxGap} files out of {fileCount} (limit {maxAllowedGap}).");
    }

    private sealed class DelegateProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    [Fact]
    public void ChunkedCatalogVfsReader_DiscoveredFiles_EnforcesRootContainmentGuard()
    {
        using var temp = new TempDirectoryScope();
        string parentVfs = Path.Combine(temp.Path, "VFS");
        string rootDir = Path.Combine(parentVfs, "game");
        string outsideDir = Path.Combine(parentVfs, "outsideGroup");
        string siblingPrefixDir = Path.Combine(parentVfs, "game_other", "VFS", "trickyGroup");
        string insideDir = Path.Combine(rootDir, "VFS", "innerGroup");

        string outsideCatalog = WritePlaintextCatalogGroup(outsideDir, "11111111", "OutsideGroup", "Data/outside.bin", CreateDeterministicPayload(64, seed: 1));
        string trickyCatalog = WritePlaintextCatalogGroup(siblingPrefixDir, "22222222", "TrickyGroup", "Data/tricky.bin", CreateDeterministicPayload(64, seed: 2));
        string insideCatalog = WritePlaintextCatalogGroup(insideDir, "33333333", "InsideGroup", "Data/inside.bin", CreateDeterministicPayload(96, seed: 3));

        var profile = ChunkedCatalogVfsProfile.CreatePlaintextDefault("containment-test");
        profile.CatalogSubdirectory = "VFS";

        string relativeOutside = Path.Combine(rootDir, "..", "outsideGroup", "11111111.blc").Replace('\\', '/');
        Assert.False(ChunkedCatalogVfsReader.TryOpen(rootDir, profile, [outsideCatalog, trickyCatalog, relativeOutside], out var rejectedReader));
        Assert.Null(rejectedReader);

        Assert.True(ChunkedCatalogVfsReader.TryOpen(rootDir, profile, [outsideCatalog, trickyCatalog, relativeOutside, insideCatalog], out var acceptedReader));
        Assert.NotNull(acceptedReader);
        using (acceptedReader!)
        {
            Assert.Single(acceptedReader.Catalogs);
            Assert.Equal("InsideGroup", acceptedReader.Catalogs[0].GroupName);
            Assert.Equal(1, acceptedReader.EntryCount);
            Assert.True(acceptedReader.TryFindEntry("Data/inside.bin", out int idx));
            Assert.False(acceptedReader.TryFindEntry("Data/outside.bin", out _));
            Assert.False(acceptedReader.TryFindEntry("Data/tricky.bin", out _));
            using var stream = acceptedReader.OpenEntryStream(idx);
            Assert.Equal(CreateDeterministicPayload(96, seed: 3), ReadAllFromStart(stream));
        }
    }

    [Theory]
    [InlineData(CompressionType.Lz4)]
    [InlineData(CompressionType.None)]
    public async Task BundleFile_MultiBlockCoalescedParallelAndPartialReads_MatchExpectedConcurrently(CompressionType compression)
    {
        const int blockSize = 4096;
        byte[] serializedA = CreateCompressiblePayload(20000, seed: 13);
        byte[] serializedB = CreateCompressiblePayload(16000, seed: 29);
        byte[] resourceC = CreateCompressiblePayload(16 * blockSize - 36000, seed: 47);

        SyntheticBundleNode[] nodes =
        [
            new SyntheticBundleNode("CAB-coalesce/level0", serializedA, Flags: 4),
            new SyntheticBundleNode("CAB-coalesce/shared.assets", serializedB, Flags: 4),
            new SyntheticBundleNode("CAB-coalesce/stream.resS", resourceC, Flags: 0)
        ];

        byte[] bundleBytes = BuildUnityFsV6Bundle(nodes, compression, compression, blocksInfoAtEnd: false, splitBlockSize: blockSize);

        using var temp = new TempDirectoryScope();
        string bundlePath = Path.Combine(temp.Path, $"coalesce_{compression}.bundle");
        File.WriteAllBytes(bundlePath, bundleBytes);

        Task[] parallelTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            using var reader = new FileReader(bundlePath);
            using var bundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: true,
                lowMemoryThresholdOverride: long.MaxValue,
                serializedFilesOnly: false,
                lazyBlockDecompression: false);

            Assert.True(bundle.UsedParallelDecompression);
            Assert.Equal(3, bundle.fileList.Length);
            Assert.Equal(serializedA, ReadAllFromStart(bundle.fileList[0].stream));
            Assert.Equal(serializedB, ReadAllFromStart(bundle.fileList[1].stream));
            Assert.Equal(resourceC, ReadAllFromStart(bundle.fileList[2].stream));
        })).ToArray();
        await Task.WhenAll(parallelTasks);

        Task[] partialTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            using var reader = new FileReader(bundlePath);
            using var bundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: long.MaxValue,
                serializedFilesOnly: true,
                lazyBlockDecompression: false);

            Assert.True(bundle.UsedPartialDecompression);
            Assert.True(bundle.DecompressedBlockCount < 16);
            Assert.Equal(2, bundle.fileList.Length);
            Assert.Equal(serializedA, ReadAllFromStart(bundle.fileList[0].stream));
            Assert.Equal(serializedB, ReadAllFromStart(bundle.fileList[1].stream));
        })).ToArray();
        await Task.WhenAll(partialTasks);
    }

    private readonly record struct SyntheticBundleNode(string Path, byte[] Payload, uint Flags = 4);

    private sealed class TempDirectoryScope : IDisposable
    {
        public string Path { get; }

        public TempDirectoryScope()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"AssetStudio_IoOptTests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class TruncatedMidReadStream : Stream
    {
        private readonly byte[] _data;
        private readonly long _declaredLength;
        private long _position;

        public TruncatedMidReadStream(byte[] data, long declaredLength)
        {
            _data = data;
            _declaredLength = declaredLength;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _declaredLength;

        public override long Position
        {
            get => _position;
            set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position >= _data.Length || buffer.IsEmpty)
            {
                return 0;
            }

            int remaining = (int)Math.Min(buffer.Length, _data.Length - _position);
            _data.AsSpan((int)_position, remaining).CopyTo(buffer);
            _position += remaining;
            return remaining;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _declaredLength + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (next < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }
            _position = next;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static void AssertValidProfile(StorageIoProfile profile)
    {
        Assert.True(profile.SequentialBufferBytes > 0);
        Assert.True(profile.RandomReadAheadBytes > 0);
        Assert.True(profile.CoalesceGapBytes > 0);
        Assert.True(profile.MaxCoalescedRegionBytes >= profile.CoalesceGapBytes);
        Assert.True(profile.DirectReadThresholdBytes > 0);
        Assert.True(profile.MaxConcurrentReads >= 1);
    }

    private static void AssertReadOptionsMatch(FileStreamOptions options, int expectedBufferSize, FileOptions expectedFileOptions)
    {
        Assert.Equal(FileMode.Open, options.Mode);
        Assert.Equal(FileAccess.Read, options.Access);
        Assert.Equal(FileShare.ReadWrite | FileShare.Delete, options.Share);
        Assert.Equal(expectedBufferSize, options.BufferSize);
        Assert.Equal(expectedFileOptions, options.Options);
    }

    private static async Task VerifyConcurrentClonedReadsAsync(Stream template, byte[] fullFilePayload, int baseOffset, int workerCount)
    {
        int sliceLength = (int)template.Length;
        int[] readSizes = [13, 257, 4096, 40960];

        Task[] workers = Enumerable.Range(0, workerCount).Select(worker => Task.Run(() =>
        {
            using Stream clone = ((IIndependentPositionStream)template).CloneWithIndependentPosition();
            var rng = new Random(1000 + worker);
            for (int op = 0; op < 32; op++)
            {
                int size = readSizes[(worker + op) % readSizes.Length];
                int offset = rng.Next(0, sliceLength - size + 1);
                clone.Seek(offset, SeekOrigin.Begin);
                byte[] actual = new byte[size];
                ReadExactlyFromStream(clone, actual);
                Assert.Equal(fullFilePayload.AsSpan(baseOffset + offset, size).ToArray(), actual);
            }
        })).ToArray();

        await Task.WhenAll(workers);
    }

    private static MmapProjectIndexSnapshot OpenSnapshotRequired(
        string idxPath,
        string signature,
        int schemaVersion,
        long fullMapThresholdBytes,
        long windowSizeBytes)
    {
        Assert.True(MmapProjectIndexSidecar.TryOpenSnapshot(
            idxPath,
            signature,
            schemaVersion,
            fullMapThresholdBytes,
            out MmapProjectIndexSnapshot? snapshot,
            windowSizeBytes));
        Assert.NotNull(snapshot);
        return snapshot!;
    }

    private static List<AssetHandle> CreateSyntheticHandles(int sourceCount, int assetsPerSource)
    {
        var handles = new List<AssetHandle>(sourceCount * assetsPerSource);
        for (int s = 0; s < sourceCount; s++)
        {
            string sfn = $"CAB-source_{s:D2}.assets";
            string orig = s == sourceCount - 1 ? string.Empty : $@"C:\synthetic\project\bundles\group_{s:D2}.bundle";
            for (int a = 0; a < assetsPerSource; a++)
            {
                long pathId = (long)(s + 1) * 10000L + a;
                handles.Add(new AssetHandle
                {
                    UniqueID = AssetHandle.BuildUniqueID(sfn, orig, pathId),
                    SerializedFileName = sfn,
                    OriginalPath = orig,
                    UnityVersion = "2022.3.20f1",
                    PathID = pathId,
                    Name = $"Asset_模型_{s:D2}_{a:D4}_éàü",
                    Type = (a % 3) switch
                    {
                        0 => ClassIDType.Texture2D,
                        1 => ClassIDType.Mesh,
                        _ => ClassIDType.TextAsset
                    },
                    Container = $"assets/content/group_{s:D2}/subfolder_{a % 5}/item_{a:D4}.asset",
                    ByteStart = (long)a * 256L,
                    ByteSize = 128L + (a % 64)
                });
            }
        }
        return handles;
    }

    private static void AssertHandleListsEqual(IReadOnlyList<AssetHandle> expected, IReadOnlyList<AssetHandle> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            AssetHandle e = expected[i];
            AssetHandle a = actual[i];
            Assert.Equal(e.UniqueID, a.UniqueID);
            Assert.Equal(e.PathID, a.PathID);
            Assert.Equal(e.Name, a.Name);
            Assert.Equal(e.Type, a.Type);
            Assert.Equal(e.Container, a.Container);
            Assert.Equal(e.SerializedFileName, a.SerializedFileName);
            Assert.Equal(e.OriginalPath, a.OriginalPath);
            Assert.Equal(e.ByteStart, a.ByteStart);
            Assert.Equal(e.ByteSize, a.ByteSize);
        }
    }

    private static SerializedFile CreateMinimalSerializedFile()
    {
        byte[] bytes = SyntheticSerializedFile.BuildTextAssets([(1, "stub", "data")], out _);
        using var ms = new MemoryStream(bytes, writable: false);
        using var fileReader = new FileReader("stub.assets", ms);
        return new SerializedFile(fileReader, new AssetsManager());
    }

    private static string WritePlaintextCatalogGroup(
        string groupDir,
        string groupDirName,
        string groupName,
        string entryPath,
        byte[] entryPayload)
    {
        Directory.CreateDirectory(groupDir);
        byte[] md5 = MD5.HashData(entryPayload);
        string chunkPath = Path.Combine(groupDir, Convert.ToHexString(md5) + ".chk");
        File.WriteAllBytes(chunkPath, entryPayload);

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(5);
            bw.Write(100);
            byte[] nameBytes = Encoding.UTF8.GetBytes(groupName);
            bw.Write((ushort)nameBytes.Length);
            bw.Write(nameBytes);
            bw.Write(0x01020304L);
            bw.Write(1);
            bw.Write((long)entryPayload.Length);
            bw.Write((byte)11);
            bw.Write(1);

            bw.Write(md5);
            bw.Write(md5);
            bw.Write((long)entryPayload.Length);
            bw.Write((byte)11);
            bw.Write(0x1122334455667788UL);

            bw.Write(1);
            byte[] pathBytes = Encoding.UTF8.GetBytes(entryPath);
            bw.Write((ushort)pathBytes.Length);
            bw.Write(pathBytes);
            bw.Write(1L);
            bw.Write(md5);
            bw.Write(new byte[16]);
            bw.Write(0L);
            bw.Write((long)entryPayload.Length);
            bw.Write((byte)11);
            bw.Write((byte)0);
            bw.Write(0x1122334455667788UL);

            bw.Write(1700000000L);
            bw.Write((ushort)0);
        }

        byte[] body = ms.ToArray();
        uint crc = ChunkedCatalogVfsReader.IeeeCrc32.Compute(body);
        byte[] catalogBytes = new byte[body.Length + 4];
        Buffer.BlockCopy(body, 0, catalogBytes, 0, body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(catalogBytes.AsSpan(body.Length, 4), crc);

        string catalogPath = Path.Combine(groupDir, groupDirName + ".blc");
        File.WriteAllBytes(catalogPath, catalogBytes);
        return catalogPath;
    }

    private static byte[] BuildUnityFsV6Bundle(
        SyntheticBundleNode[] nodes,
        CompressionType blocksInfoCompression,
        CompressionType blockCompression,
        bool blocksInfoAtEnd,
        int splitBlockSize)
    {
        using var combinedPayload = new MemoryStream();
        var dirEntries = new List<(long Offset, long Size, uint Flags, string Path)>(nodes.Length);
        foreach (SyntheticBundleNode node in nodes)
        {
            long offset = combinedPayload.Position;
            combinedPayload.Write(node.Payload, 0, node.Payload.Length);
            dirEntries.Add((offset, node.Payload.Length, node.Flags, node.Path));
        }

        byte[] rawBlocks = combinedPayload.ToArray();
        var blockInfos = new List<(uint UncompressedSize, uint CompressedSize, StorageBlockFlags Flags)>();
        using var compressedBlocksStream = new MemoryStream();
        int cursor = 0;
        while (cursor < rawBlocks.Length || blockInfos.Count == 0)
        {
            int chunkLen = Math.Min(splitBlockSize, rawBlocks.Length - cursor);
            byte[] stored = CompressBlock(rawBlocks.AsSpan(cursor, chunkLen).ToArray(), blockCompression);
            compressedBlocksStream.Write(stored, 0, stored.Length);
            blockInfos.Add(((uint)chunkLen, (uint)stored.Length, (StorageBlockFlags)blockCompression));
            cursor += chunkLen;
            if (rawBlocks.Length == 0)
            {
                break;
            }
        }

        byte[] compressedBlocksData = compressedBlocksStream.ToArray();
        byte[] uncompressedBlocksInfo = BuildBlocksInfoBytes(blockInfos, dirEntries);
        byte[] compressedBlocksInfo = CompressBlock(uncompressedBlocksInfo, blocksInfoCompression);

        ArchiveFlags flags = (ArchiveFlags)blocksInfoCompression | ArchiveFlags.BlocksAndDirectoryInfoCombined;
        if (blocksInfoAtEnd)
        {
            flags |= ArchiveFlags.BlocksInfoAtTheEnd;
        }

        byte[] body = blocksInfoAtEnd
            ? ConcatBytes(compressedBlocksData, compressedBlocksInfo)
            : ConcatBytes(compressedBlocksInfo, compressedBlocksData);

        byte[] probe = BuildUnityFsV6RawHeader(0, (uint)compressedBlocksInfo.Length, (uint)uncompressedBlocksInfo.Length, flags, body);
        return BuildUnityFsV6RawHeader(probe.Length, (uint)compressedBlocksInfo.Length, (uint)uncompressedBlocksInfo.Length, flags, body);
    }

    private static byte[] CompressBlock(byte[] input, CompressionType compressionType)
    {
        if (compressionType == CompressionType.None || input.Length == 0)
        {
            return input;
        }

        LZ4Level level = compressionType == CompressionType.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
        byte[] dst = new byte[LZ4Codec.MaximumOutputSize(input.Length)];
        int encoded = LZ4Codec.Encode(input, 0, input.Length, dst, 0, dst.Length, level);
        Assert.True(encoded > 0);
        return dst.AsSpan(0, encoded).ToArray();
    }

    private static byte[] BuildBlocksInfoBytes(
        IReadOnlyList<(uint UncompressedSize, uint CompressedSize, StorageBlockFlags Flags)> blocks,
        IReadOnlyList<(long Offset, long Size, uint Flags, string Path)> nodes)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[16]);
        WriteInt32BE(ms, blocks.Count);
        foreach (var b in blocks)
        {
            WriteUInt32BE(ms, b.UncompressedSize);
            WriteUInt32BE(ms, b.CompressedSize);
            WriteUInt16BE(ms, (ushort)b.Flags);
        }

        WriteInt32BE(ms, nodes.Count);
        foreach (var n in nodes)
        {
            WriteInt64BE(ms, n.Offset);
            WriteInt64BE(ms, n.Size);
            WriteUInt32BE(ms, n.Flags);
            WriteNullTerminatedUtf8(ms, n.Path);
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
        WriteNullTerminatedUtf8(ms, "2021.3.16f1");
        WriteInt64BE(ms, declaredTotalSize);
        WriteUInt32BE(ms, compressedBlocksInfoSize);
        WriteUInt32BE(ms, uncompressedBlocksInfoSize);
        WriteUInt32BE(ms, (uint)flags);
        ms.Write(trailingBytes, 0, trailingBytes.Length);
        return ms.ToArray();
    }

    private static byte[] ReadAllFromStart(Stream stream)
    {
        stream.Position = 0;
        byte[] result = new byte[stream.Length];
        ReadExactlyFromStream(stream, result);
        return result;
    }

    private static void ReadExactlyFromStream(Stream stream, byte[] destination)
    {
        int offset = 0;
        while (offset < destination.Length)
        {
            int read = stream.Read(destination, offset, destination.Length - offset);
            Assert.True(read > 0, $"Unexpected EOF after {offset} of {destination.Length} bytes.");
            offset += read;
        }
    }

    private static byte[] CreateDeterministicPayload(int length, int seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 37 + seed * 13 + 7) & 0xFF);
        }
        return data;
    }

    private static byte[] CreateNonZeroMarkerPayload(int length, int seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(((i * 31 + seed * 17) % 255) + 1);
        }
        return data;
    }

    private static byte[] CreateCompressiblePayload(int length, int seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(((i / 16) * 19 + seed + (i % 4)) & 0xFF);
        }
        return data;
    }

    private static byte[] ConcatBytes(byte[] a, byte[] b)
    {
        byte[] combined = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, combined, 0, a.Length);
        Buffer.BlockCopy(b, 0, combined, a.Length, b.Length);
        return combined;
    }

    private static void WriteNullTerminatedUtf8(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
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
}
