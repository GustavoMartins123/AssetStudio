#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Editing;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests;

[CollectionDefinition("BundleDecompressionOptimization", DisableParallelization = true)]
public sealed class BundleDecompressionOptimizationCollection { }

[Collection("BundleDecompressionOptimization")]
public sealed class BundleDecompressionOptimizationTests
{
    private const long TwoGiB = 2L * 1024 * 1024 * 1024;
    private const long FourGiB = 4L * 1024 * 1024 * 1024;
    private const int CustomOodleCodecId = 6;
    private const int CustomGatedCodecId = 7;

    [Fact]
    public void BundleBlockIndex_UniformPowerOfTwo_CoversOverFourGiBAndBoundaries()
    {
        const uint blockSize = 128 * 1024;
        const int smallCount = 1024;
        const uint lastSmallSize = 50_000;

        var smallBlocks = new BundleFile.StorageBlock[smallCount + 1];
        var smallCompOffsets = new long[smallBlocks.Length];
        var smallUncompOffsets = new long[smallBlocks.Length];
        long cursor = 0;
        for (int i = 0; i < smallCount; i++)
        {
            smallBlocks[i] = MakeBlock(blockSize, blockSize, CompressionType.Lz4);
            smallCompOffsets[i] = i * 4096L;
            smallUncompOffsets[i] = cursor;
            cursor += blockSize;
        }
        smallBlocks[smallCount] = MakeBlock(lastSmallSize, lastSmallSize, CompressionType.Lz4);
        smallCompOffsets[smallCount] = smallCount * 4096L;
        smallUncompOffsets[smallCount] = cursor;
        long smallTotal = cursor + lastSmallSize;

        var smallIndex = new BundleBlockIndex(smallBlocks, smallCompOffsets, smallUncompOffsets, smallTotal);
        Assert.True(smallIndex.IsUniformBlockSize);
        Assert.Equal(blockSize, smallIndex.UniformBlockSize);
        Assert.Equal(-1, smallIndex.FindBlockIndex(-1));
        Assert.Equal(0, smallIndex.FindBlockIndex(0));
        Assert.Equal(0, smallIndex.FindBlockIndex(blockSize - 1));
        Assert.Equal(1, smallIndex.FindBlockIndex(blockSize));
        Assert.Equal(512, smallIndex.FindBlockIndex(512L * blockSize + 17));
        Assert.Equal(smallCount - 1, smallIndex.FindBlockIndex(cursor - 1));
        Assert.Equal(smallCount, smallIndex.FindBlockIndex(cursor));
        Assert.Equal(smallCount, smallIndex.FindBlockIndex(smallTotal - 1));
        Assert.Equal(-1, smallIndex.FindBlockIndex(smallTotal));

        const int hugeCount = 40_000;
        const uint trailingPartial = 32_768;
        var hugeBlocks = new BundleFile.StorageBlock[hugeCount + 2];
        var hugeCompOffsets = new long[hugeBlocks.Length];
        var hugeUncompOffsets = new long[hugeBlocks.Length];
        long hugeCursor = 0;
        for (int i = 0; i < hugeCount; i++)
        {
            hugeBlocks[i] = MakeBlock(blockSize, blockSize, CompressionType.Lz4);
            hugeCompOffsets[i] = (long)i * 65_536L;
            hugeUncompOffsets[i] = hugeCursor;
            hugeCursor += blockSize;
        }
        hugeBlocks[hugeCount] = MakeBlock(trailingPartial, trailingPartial, CompressionType.Lz4);
        hugeCompOffsets[hugeCount] = (long)hugeCount * 65_536L;
        hugeUncompOffsets[hugeCount] = hugeCursor;
        hugeCursor += trailingPartial;

        var hugeIndex = new BundleBlockIndex(
            hugeBlocks[..(hugeCount + 1)],
            hugeCompOffsets[..(hugeCount + 1)],
            hugeUncompOffsets[..(hugeCount + 1)],
            hugeCursor);
        Assert.True(hugeIndex.IsUniformBlockSize);
        Assert.Equal(blockSize, hugeIndex.UniformBlockSize);
        Assert.True(hugeCursor > FourGiB);

        Assert.Equal((int)((TwoGiB - 1) / blockSize), hugeIndex.FindBlockIndex(TwoGiB - 1));
        Assert.Equal((int)(TwoGiB / blockSize), hugeIndex.FindBlockIndex(TwoGiB));
        Assert.Equal((int)((FourGiB - 1) / blockSize), hugeIndex.FindBlockIndex(FourGiB - 1));
        Assert.Equal((int)(FourGiB / blockSize), hugeIndex.FindBlockIndex(FourGiB));
        Assert.Equal(hugeCount, hugeIndex.FindBlockIndex(hugeCursor - 1));
        Assert.Equal(-1, hugeIndex.FindBlockIndex(hugeCursor));

        var trailingZeroBlocks = new BundleFile.StorageBlock[4];
        var trailingZeroComp = new long[4];
        var trailingZeroUncomp = new long[4];
        for (int i = 0; i < 3; i++)
        {
            trailingZeroBlocks[i] = MakeBlock(blockSize, blockSize, CompressionType.Lz4);
            trailingZeroComp[i] = i * 100L;
            trailingZeroUncomp[i] = i * blockSize;
        }
        trailingZeroBlocks[3] = MakeBlock(0, 0, CompressionType.None);
        trailingZeroComp[3] = 300L;
        trailingZeroUncomp[3] = 3L * blockSize;

        var trailingZeroIndex = new BundleBlockIndex(trailingZeroBlocks, trailingZeroComp, trailingZeroUncomp, 3L * blockSize);
        Assert.True(trailingZeroIndex.IsUniformBlockSize);
        Assert.Equal(2, trailingZeroIndex.FindBlockIndex(3L * blockSize - 1));
        Assert.Equal(-1, trailingZeroIndex.FindBlockIndex(3L * blockSize));
    }

    [Fact]
    public void BundleBlockIndex_UniformNonPowerOfTwo_ResolvesExactBoundaries()
    {
        const uint blockSize = 100_000;
        const int fullCount = 1_005;
        const uint lastSize = 42_000;

        var blocks = new BundleFile.StorageBlock[fullCount + 1];
        var compOffsets = new long[blocks.Length];
        var uncompOffsets = new long[blocks.Length];
        long cursor = 0;
        for (int i = 0; i < fullCount; i++)
        {
            blocks[i] = MakeBlock(blockSize, blockSize, CompressionType.Lz4HC);
            compOffsets[i] = i * 1024L;
            uncompOffsets[i] = cursor;
            cursor += blockSize;
        }
        blocks[fullCount] = MakeBlock(lastSize, lastSize, CompressionType.Lz4HC);
        compOffsets[fullCount] = fullCount * 1024L;
        uncompOffsets[fullCount] = cursor;
        long total = cursor + lastSize;

        var index = new BundleBlockIndex(blocks, compOffsets, uncompOffsets, total);
        Assert.True(index.IsUniformBlockSize);
        Assert.Equal(blockSize, index.UniformBlockSize);
        Assert.Equal(0, index.FindBlockIndex(0));
        Assert.Equal(0, index.FindBlockIndex(99_999));
        Assert.Equal(1, index.FindBlockIndex(100_000));
        Assert.Equal(500, index.FindBlockIndex(500L * blockSize + 55_555));
        Assert.Equal(fullCount - 1, index.FindBlockIndex(cursor - 1));
        Assert.Equal(fullCount, index.FindBlockIndex(cursor));
        Assert.Equal(fullCount, index.FindBlockIndex(total - 1));
        Assert.Equal(-1, index.FindBlockIndex(total));
    }

    [Fact]
    public void BundleBlockIndex_VariableSizes_SkipsZeroLengthAndTracksResidencyTransitions()
    {
        uint[] sizes = [0, 100, 4096, 0, 0, 17, 65_536, 13, 200_000, 0];
        var blocks = new BundleFile.StorageBlock[sizes.Length];
        var compOffsets = new long[sizes.Length];
        var uncompOffsets = new long[sizes.Length];
        long cursor = 0;
        for (int i = 0; i < sizes.Length; i++)
        {
            blocks[i] = MakeBlock(sizes[i], sizes[i], CompressionType.Lz4);
            compOffsets[i] = i * 128L;
            uncompOffsets[i] = cursor;
            cursor += sizes[i];
        }

        var index = new BundleBlockIndex(blocks, compOffsets, uncompOffsets, cursor);
        Assert.False(index.IsUniformBlockSize);
        Assert.Equal(1, index.FindBlockIndex(0));
        Assert.Equal(1, index.FindBlockIndex(99));
        Assert.Equal(2, index.FindBlockIndex(100));
        Assert.Equal(2, index.FindBlockIndex(4195));
        Assert.Equal(5, index.FindBlockIndex(4196));
        Assert.Equal(6, index.FindBlockIndex(4213));
        Assert.Equal(7, index.FindBlockIndex(4213 + 65_536));
        Assert.Equal(8, index.FindBlockIndex(4213 + 65_536 + 13));
        Assert.Equal(8, index.FindBlockIndex(cursor - 1));
        Assert.Equal(-1, index.FindBlockIndex(cursor));

        Assert.Equal(2, index.FindBlockIndex(150));
        Assert.Equal(1, index.FindBlockIndex(50));
        Assert.Equal(5, index.FindBlockIndex(4200));

        for (int i = 0; i < index.Count; i++)
        {
            Assert.Equal(BundleBlockResidencyState.NotLoaded, index.GetResidencyState(i));
        }

        index.SetResidencyState(6, BundleBlockResidencyState.Loading);
        Assert.Equal(BundleBlockResidencyState.Loading, index.GetResidencyState(6));
        index.SetResidencyState(6, BundleBlockResidencyState.Resident);
        Assert.Equal(BundleBlockResidencyState.Resident, index.GetResidencyState(6));
        index.SetResidencyState(6, BundleBlockResidencyState.Evicted);
        Assert.Equal(BundleBlockResidencyState.Evicted, index.GetResidencyState(6));

        Assert.Throws<ArgumentOutOfRangeException>(() => index.GetResidencyState(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.GetResidencyState(index.Count));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.SetResidencyState(-1, BundleBlockResidencyState.Resident));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.SetResidencyState(index.Count, BundleBlockResidencyState.Resident));
    }

    [Theory]
    [InlineData(UnityFsCompressionMode.None)]
    [InlineData(UnityFsCompressionMode.Lz4)]
    [InlineData(UnityFsCompressionMode.Lz4HC)]
    [InlineData(UnityFsCompressionMode.Lzma)]
    [InlineData(UnityFsCompressionMode.Zstd)]
    [InlineData((UnityFsCompressionMode)CustomOodleCodecId)]
    public void SingleObjectOnDemandRead_DecompressesOnlyTargetBlock(UnityFsCompressionMode mode)
    {
        const int blockCount = 32;
        using var workDir = new TempScope("single-obj");
        string bundlePath = Path.Combine(workDir.Root, $"single_{(int)mode}.bundle");
        (_, int directThreshold) = UnityFsBlockStream.ResolveIoThresholds(
            bundlePath,
            new[] { new BundleFile.StorageBlock { flags = 0 } });
        int blockSize = mode == UnityFsCompressionMode.None
            ? Math.Max(128 * 1024, directThreshold)
            : 128 * 1024;
        int totalSize = blockCount * blockSize;
        const int targetBlock = 20;
        int readOffset = targetBlock * blockSize + 1024;
        const int readLength = 4096;
        int customDecodeCalls = 0;
        IDisposable? registration = null;

        try
        {
            if ((int)mode == CustomOodleCodecId)
            {
                var oodleProvider = OodleBlockCompressionProvider.CreateWithCustomDecoder(
                    (compressed, destination, codecId) =>
                    {
                        Interlocked.Increment(ref customDecodeCalls);
                        return DecodeXorCodec(compressed, destination, codecId);
                    },
                    explicitCodecId: CustomOodleCodecId);
                registration = BlockCompressionRegistry.Register(CustomOodleCodecId, oodleProvider);
            }

            byte[] golden = WriteUnityFsBundle(bundlePath, totalSize, blockSize, mode, "CAB-single");

            using var reader = new FileReader(bundlePath);
            using var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true);

            Assert.True(bundle.UsedLazyBlockDecompression);
            Assert.Equal(0, bundle.DecompressedBlockCount);

            var entryStream = Assert.Single(bundle.fileList).stream;
            byte[] actual = new byte[readLength];
            entryStream.Position = readOffset;
            entryStream.ReadExactly(actual);

            Assert.Equal(golden.AsSpan(readOffset, readLength).ToArray(), actual);

            long blockReads = bundle.BlocksStream switch
            {
                UnityFsBlockStream unityStream => unityStream.DecompressedBlockReadCount,
                RegisteredCodecBlockStream regStream => regStream.DecompressedBlockReadCount,
                _ => throw new InvalidOperationException($"Unexpected BlocksStream type: {bundle.BlocksStream?.GetType().Name}")
            };

            Assert.Equal(1, blockReads);
            if ((int)mode == CustomOodleCodecId)
            {
                Assert.Equal(1, Volatile.Read(ref customDecodeCalls));
            }
            else if (mode == UnityFsCompressionMode.None && bundle.BlocksStream is UnityFsBlockStream plainStream)
            {
                byte[] largeSlice = new byte[directThreshold];
                entryStream.Position = 5L * blockSize;
                entryStream.ReadExactly(largeSlice);
                Assert.Equal(golden.AsSpan(5 * blockSize, largeSlice.Length).ToArray(), largeSlice);
                Assert.True(plainStream.DirectZeroCopyReadBytes >= largeSlice.Length);
                Assert.Equal(1, plainStream.DecompressedBlockReadCount);
            }
        }
        finally
        {
            registration?.Dispose();
        }
    }

    [Fact]
    public async Task ConcurrentSameBlockRead_ColdUnityFsBlockStream_DecompressesOnceAndCoalesces()
    {
        const int threadCount = 12;
        const int lz4BlockSize = 128 * 1024;
        const int lz4BlockCount = 16;
        const int lzmaBlockSize = 512 * 1024;
        const int lzmaBlockCount = 4;

        using var workDir = new TempScope("coalesce-unityfs");
        string lz4Path = Path.Combine(workDir.Root, "coalesce_lz4.bundle");
        string lzmaPath = Path.Combine(workDir.Root, "coalesce_lzma.bundle");
        byte[] lz4Golden = WriteUnityFsBundle(lz4Path, lz4BlockCount * lz4BlockSize, lz4BlockSize, UnityFsCompressionMode.Lz4, "CAB-c-lz4");
        byte[] lzmaGolden = WriteUnityFsBundle(lzmaPath, lzmaBlockCount * lzmaBlockSize, lzmaBlockSize, UnityFsCompressionMode.Lzma, "CAB-c-lzma");

        using (var reader = new FileReader(lz4Path))
        using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true))
        {
            var stream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
            int targetOffset = 7 * lz4BlockSize;
            byte[] expected = lz4Golden.AsSpan(targetOffset, lz4BlockSize).ToArray();
            using var barrier = new Barrier(threadCount);
            var tasks = Enumerable.Range(0, threadCount).Select(_ => Task.Run(() =>
            {
                byte[] buf = new byte[lz4BlockSize];
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                int read = stream.ReadAt(targetOffset, buf);
                Assert.Equal(lz4BlockSize, read);
                Assert.Equal(expected, buf);
            })).ToArray();
            await Task.WhenAll(tasks);

            Assert.Equal(1, stream.DecompressedBlockReadCount);
            Assert.Equal(threadCount - 1, stream.CoalescedRequestCount + stream.CacheHitCount);
        }

        using (var reader = new FileReader(lzmaPath))
        using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true))
        {
            var stream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
            int targetOffset = 2 * lzmaBlockSize;
            byte[] expected = lzmaGolden.AsSpan(targetOffset, lzmaBlockSize).ToArray();
            using var barrier = new Barrier(threadCount);
            var tasks = Enumerable.Range(0, threadCount).Select(_ => Task.Run(() =>
            {
                byte[] buf = new byte[lzmaBlockSize];
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                int read = stream.ReadAt(targetOffset, buf);
                Assert.Equal(lzmaBlockSize, read);
                Assert.Equal(expected, buf);
            })).ToArray();
            await Task.WhenAll(tasks);

            Assert.Equal(1, stream.DecompressedBlockReadCount);
            Assert.Equal(threadCount - 1, stream.CoalescedRequestCount + stream.CacheHitCount);
        }
    }

    [Fact]
    public async Task ConcurrentSameBlockRead_RegisteredCodecWithGate_CoalescesAllWaiters()
    {
        const int threadCount = 12;
        const int blockCount = 8;
        const int blockSize = 64 * 1024;
        const int targetBlock = 3;

        using var workDir = new TempScope("coalesce-reg");
        string bundlePath = Path.Combine(workDir.Root, "coalesce_reg.bundle");
        byte[] golden = WriteUnityFsBundle(bundlePath, blockCount * blockSize, blockSize, (UnityFsCompressionMode)CustomGatedCodecId, "CAB-reg");

        using var leaderEntered = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);
        var provider = new ControlledCodecProvider(CustomGatedCodecId, (compressed, destination, codecId) =>
        {
            leaderEntered.Set();
            Assert.True(releaseGate.Wait(TimeSpan.FromSeconds(10)), "Timed out waiting to release codec gate.");
            return DecodeXorCodec(compressed, destination, codecId);
        });

        using var stream = OpenRegisteredCodecStream(bundlePath, provider);
        int targetOffset = targetBlock * blockSize;
        byte[] expected = golden.AsSpan(targetOffset, blockSize).ToArray();

        var tasks = Enumerable.Range(0, threadCount).Select(_ => Task.Run(() =>
        {
            byte[] buf = new byte[blockSize];
            int read = stream.ReadAt(targetOffset, buf);
            Assert.Equal(blockSize, read);
            Assert.Equal(expected, buf);
        })).ToArray();

        Assert.True(leaderEntered.Wait(TimeSpan.FromSeconds(10)), "Leader never entered custom codec.");
        Assert.True(
            SpinWait.SpinUntil(() => stream.CoalescedRequestCount == threadCount - 1, TimeSpan.FromSeconds(10)),
            $"Expected {threadCount - 1} coalesced waiters, saw {stream.CoalescedRequestCount}.");

        releaseGate.Set();
        await Task.WhenAll(tasks);

        Assert.Equal(1, provider.CallCount);
        Assert.Equal(1, stream.DecompressedBlockReadCount);
        Assert.Equal(threadCount - 1, stream.CoalescedRequestCount);
    }

    [Fact]
    public async Task CoalescedErrorPropagation_DoesNotPoisonSubsequentRead()
    {
        const int totalCallers = 5;
        const int blockCount = 6;
        const int blockSize = 64 * 1024;
        const int targetBlock = 2;

        using var workDir = new TempScope("coalesce-err");
        string bundlePath = Path.Combine(workDir.Root, "coalesce_err.bundle");
        byte[] golden = WriteUnityFsBundle(bundlePath, blockCount * blockSize, blockSize, (UnityFsCompressionMode)CustomGatedCodecId, "CAB-err");

        using var leaderEntered = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);
        int shouldFail = 1;
        var provider = new ControlledCodecProvider(CustomGatedCodecId, (compressed, destination, codecId) =>
        {
            if (Volatile.Read(ref shouldFail) != 0)
            {
                leaderEntered.Set();
                Assert.True(releaseGate.Wait(TimeSpan.FromSeconds(10)));
                throw new InvalidDataException("simulated transient codec failure");
            }

            return DecodeXorCodec(compressed, destination, codecId);
        });

        using var stream = OpenRegisteredCodecStream(bundlePath, provider);
        int targetOffset = targetBlock * blockSize;

        var failingTasks = Enumerable.Range(0, totalCallers).Select(_ => Task.Run(async () =>
        {
            byte[] buf = new byte[blockSize];
            return await Record.ExceptionAsync(async () => await stream.ReadAtAsync(targetOffset, buf));
        })).ToArray();

        Assert.True(leaderEntered.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(SpinWait.SpinUntil(() => stream.CoalescedRequestCount == totalCallers - 1, TimeSpan.FromSeconds(10)));

        releaseGate.Set();
        var exceptions = await Task.WhenAll(failingTasks);
        Assert.All(exceptions, ex =>
        {
            var dataEx = Assert.IsType<InvalidDataException>(ex);
            Assert.Contains("simulated transient codec failure", dataEx.Message, StringComparison.Ordinal);
        });
        Assert.Equal(BundleBlockResidencyState.NotLoaded, stream.BlockIndex.GetResidencyState(targetBlock));

        Volatile.Write(ref shouldFail, 0);
        byte[] retryBuffer = new byte[blockSize];
        int read = stream.ReadAt(targetOffset, retryBuffer);
        Assert.Equal(blockSize, read);
        Assert.Equal(golden.AsSpan(targetOffset, blockSize).ToArray(), retryBuffer);
        Assert.Equal(BundleBlockResidencyState.Resident, stream.BlockIndex.GetResidencyState(targetBlock));
        Assert.Equal(1, stream.DecompressedBlockReadCount);
    }

    [Fact]
    public async Task CoalescedCancellationSafety_LeaderOrWaiterCancels_SurvivingWaiterSucceeds()
    {
        const int blockCount = 6;
        const int blockSize = 64 * 1024;
        const int targetBlock = 1;

        using var workDir = new TempScope("coalesce-cancel");
        string bundlePath = Path.Combine(workDir.Root, "coalesce_cancel.bundle");
        byte[] golden = WriteUnityFsBundle(bundlePath, blockCount * blockSize, blockSize, (UnityFsCompressionMode)CustomGatedCodecId, "CAB-cancel");
        int targetOffset = targetBlock * blockSize;
        byte[] expected = golden.AsSpan(targetOffset, blockSize).ToArray();

        using (var leaderEntered = new ManualResetEventSlim(false))
        using (var releaseGate = new ManualResetEventSlim(false))
        using (var leaderCts = new CancellationTokenSource())
        {
            int attempt = 0;
            var provider = new ControlledCodecProvider(CustomGatedCodecId, (compressed, destination, codecId) =>
            {
                if (Interlocked.Increment(ref attempt) == 1)
                {
                    leaderEntered.Set();
                    Assert.True(releaseGate.Wait(TimeSpan.FromSeconds(10)));
                    leaderCts.Token.ThrowIfCancellationRequested();
                }

                return DecodeXorCodec(compressed, destination, codecId);
            });

            using var stream = OpenRegisteredCodecStream(bundlePath, provider);
            var leaderTask = Task.Run(async () =>
            {
                byte[] buf = new byte[blockSize];
                return await stream.ReadAtAsync(targetOffset, buf, leaderCts.Token);
            });

            Assert.True(leaderEntered.Wait(TimeSpan.FromSeconds(10)));

            var survivorBuf = new byte[blockSize];
            var survivorTask = Task.Run(async () => await stream.ReadAtAsync(targetOffset, survivorBuf, CancellationToken.None));

            Assert.True(SpinWait.SpinUntil(() => stream.CoalescedRequestCount == 1, TimeSpan.FromSeconds(10)));
            leaderCts.Cancel();
            releaseGate.Set();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await leaderTask);
            int survivorRead = await survivorTask;
            Assert.Equal(blockSize, survivorRead);
            Assert.Equal(expected, survivorBuf);
            Assert.Equal(1, stream.DecompressedBlockReadCount);
        }

        using (var leaderEntered = new ManualResetEventSlim(false))
        using (var releaseGate = new ManualResetEventSlim(false))
        using (var waiterCts = new CancellationTokenSource())
        {
            var provider = new ControlledCodecProvider(CustomGatedCodecId, (compressed, destination, codecId) =>
            {
                leaderEntered.Set();
                Assert.True(releaseGate.Wait(TimeSpan.FromSeconds(10)));
                return DecodeXorCodec(compressed, destination, codecId);
            });

            using var stream = OpenRegisteredCodecStream(bundlePath, provider);
            var leaderBuf = new byte[blockSize];
            var leaderTask = Task.Run(async () => await stream.ReadAtAsync(targetOffset, leaderBuf, CancellationToken.None));
            Assert.True(leaderEntered.Wait(TimeSpan.FromSeconds(10)));

            var cancelledWaiterTask = Task.Run(async () =>
            {
                byte[] buf = new byte[blockSize];
                return await stream.ReadAtAsync(targetOffset, buf, waiterCts.Token);
            });
            var survivingWaiterBuf = new byte[blockSize];
            var survivingWaiterTask = Task.Run(async () => await stream.ReadAtAsync(targetOffset, survivingWaiterBuf, CancellationToken.None));

            Assert.True(SpinWait.SpinUntil(() => stream.CoalescedRequestCount == 2, TimeSpan.FromSeconds(10)));
            waiterCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelledWaiterTask);

            releaseGate.Set();
            Assert.Equal(blockSize, await leaderTask);
            Assert.Equal(blockSize, await survivingWaiterTask);
            Assert.Equal(expected, leaderBuf);
            Assert.Equal(expected, survivingWaiterBuf);
            Assert.Equal(1, stream.DecompressedBlockReadCount);
        }
    }

    [Fact]
    public async Task ConcurrentDistinctBlocks_ClonedSubStreams_MatchExpectedBytes()
    {
        const int threadCount = 8;
        const int blockCount = 16;
        const int blockSize = 128 * 1024;

        using var workDir = new TempScope("parallel-blocks");
        string bundlePath = Path.Combine(workDir.Root, "parallel.bundle");
        byte[] golden = WriteUnityFsBundle(bundlePath, blockCount * blockSize, blockSize, UnityFsCompressionMode.Lz4, "CAB-par");

        using var reader = new FileReader(bundlePath);
        using var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true);
        var lazyStream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);

        using var barrier = new Barrier(threadCount);
        var tasks = Enumerable.Range(0, threadCount).Select(i => Task.Run(() =>
        {
            int blockIdx = i * 2;
            long offset = (long)blockIdx * blockSize;
            using var sub = new SubStream(lazyStream, offset, blockSize, syncRoot: null, leaveOpen: true);
            byte[] actual = new byte[blockSize];
            barrier.SignalAndWait(TimeSpan.FromSeconds(10));
            sub.ReadExactly(actual);
            Assert.Equal(golden.AsSpan((int)offset, blockSize).ToArray(), actual);
        })).ToArray();

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task ConcurrentReadsUnderAggressiveEviction_StayConsistentAndReleaseGlobalBytes()
    {
        const int blockCount = 24;
        const int blockSize = 128 * 1024;
        const int readerCount = 6;
        const int readsPerReader = 150;

        using var workDir = new TempScope("evict-race");
        string bundlePath = Path.Combine(workDir.Root, "evict_race.bundle");
        byte[] golden = WriteUnityFsBundle(bundlePath, blockCount * blockSize, blockSize, UnityFsCompressionMode.Lz4, "CAB-evict");

        UnityFsBlockStream.TrimGlobalCache(0);
        Assert.Equal(0, UnityFsBlockStream.GlobalCachedBytes);

        using (var reader = new FileReader(bundlePath))
        using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true))
        {
            var lazyStream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
            int done = 0;

            var evictors = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                while (Volatile.Read(ref done) == 0)
                {
                    UnityFsBlockStream.TrimGlobalCache(0);
                    lazyStream.EvictCachedBlocks();
                    Thread.Yield();
                }
            })).ToArray();

            var readers = Enumerable.Range(0, readerCount).Select(workerId => Task.Run(() =>
            {
                var rng = new Random(1000 + workerId);
                byte[] buf = new byte[blockSize];
                for (int iter = 0; iter < readsPerReader; iter++)
                {
                    int blockIdx = rng.Next(blockCount);
                    int offset = blockIdx * blockSize;
                    int read = lazyStream.ReadAt(offset, buf);
                    Assert.Equal(blockSize, read);
                    Assert.True(buf.AsSpan().SequenceEqual(golden.AsSpan(offset, blockSize)), $"Corrupted read at block {blockIdx} on iteration {iter}.");
                }
            })).ToArray();

            await Task.WhenAll(readers);
            Volatile.Write(ref done, 1);
            await Task.WhenAll(evictors);
        }

        Assert.Equal(0, UnityFsBlockStream.GlobalCachedBytes);
        AssertCanOpenExclusivelyAndDelete(bundlePath);
    }

    [Fact]
    public void AdaptivePrefetch_SequentialRandomPressureAndLzmaBehaveCorrectly()
    {
        const int blockCount = 16;
        const int blockSize = 128 * 1024;
        const int totalSize = blockCount * blockSize;

        using var workDir = new TempScope("prefetch");
        string lz4Path = Path.Combine(workDir.Root, "prefetch_lz4.bundle");
        string lzmaPath = Path.Combine(workDir.Root, "prefetch_lzma.bundle");
        byte[] lz4Golden = WriteUnityFsBundle(lz4Path, totalSize, blockSize, UnityFsCompressionMode.Lz4, "CAB-pf-lz4");
        byte[] lzmaGolden = WriteUnityFsBundle(lzmaPath, totalSize, blockSize, UnityFsCompressionMode.Lzma, "CAB-pf-lzma");

        UnityFsBlockStream.TrimGlobalCache(0);

        using (var reader = new FileReader(lz4Path))
        using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true))
        {
            var stream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
            byte[] buf = new byte[blockSize];
            for (int b = 0; b <= 12; b++)
            {
                int offset = b * blockSize;
                Assert.Equal(blockSize, stream.ReadAt(offset, buf));
                Assert.True(buf.AsSpan().SequenceEqual(lz4Golden.AsSpan(offset, blockSize)));
            }
            Assert.True(stream.PrefetchScheduledCount > 0, "Sequential LZ4 reads should schedule adjacent prefetch.");
        }

        UnityFsBlockStream.TrimGlobalCache(0);

        using (var reader = new FileReader(lz4Path))
        using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true))
        {
            var stream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
            int[] randomOrder = [0, 8, 2, 11, 4, 14, 1, 9, 6, 13, 3, 10, 5, 15, 7, 12];
            byte[] buf = new byte[blockSize];
            foreach (int b in randomOrder)
            {
                int offset = b * blockSize;
                Assert.Equal(blockSize, stream.ReadAt(offset, buf));
                Assert.True(buf.AsSpan().SequenceEqual(lz4Golden.AsSpan(offset, blockSize)));
            }
            Assert.Equal(0, stream.PrefetchScheduledCount);
        }

        UnityFsBlockStream.TrimGlobalCache(0);

        using (var spillTracker = new MemoryBudgetTracker(new MemoryBudgetPolicy
        {
            MaxDecompressionMemoryBytes = 1024 * 1024,
            MaxTotalMemoryBytes = 2 * 1024 * 1024
        }))
        {
            spillTracker.UpdateAdaptiveLimits(adaptiveMaxTotalBytes: 1024 * 1024, parallelismScale: 0.5, preferDiskSpill: true);
            Assert.True(spillTracker.PreferDiskSpill);

            using var reader = new FileReader(lz4Path);
            using var bundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: null,
                serializedFilesOnly: false,
                lazyBlockDecompression: true,
                limits: null,
                memoryBudget: spillTracker);
            var stream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
            byte[] buf = new byte[blockSize];
            for (int b = 0; b <= 12; b++)
            {
                int offset = b * blockSize;
                Assert.Equal(blockSize, stream.ReadAt(offset, buf));
                Assert.True(buf.AsSpan().SequenceEqual(lz4Golden.AsSpan(offset, blockSize)));
            }
            Assert.Equal(0, stream.PrefetchScheduledCount);
        }

        UnityFsBlockStream.TrimGlobalCache(0);

        using (var highUtilTracker = new MemoryBudgetTracker(new MemoryBudgetPolicy
        {
            MaxDecompressionMemoryBytes = 1024 * 1024,
            MaxTotalMemoryBytes = 2 * 1024 * 1024
        }))
        using (highUtilTracker.Acquire(900 * 1024, MemoryBudgetCategory.Decompression))
        using (var reader = new FileReader(lz4Path))
        using (var bundle = new BundleFile(
            reader,
            decompressionCache: null,
            allowParallelDecompression: false,
            lowMemoryThresholdOverride: null,
            serializedFilesOnly: false,
            lazyBlockDecompression: true,
            limits: null,
            memoryBudget: highUtilTracker))
        {
            var stream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
            byte[] buf = new byte[blockSize];
            for (int b = 0; b <= 12; b++)
            {
                int offset = b * blockSize;
                Assert.Equal(blockSize, stream.ReadAt(offset, buf));
                Assert.True(buf.AsSpan().SequenceEqual(lz4Golden.AsSpan(offset, blockSize)));
            }
            Assert.Equal(0, stream.PrefetchScheduledCount);
        }

        UnityFsBlockStream.TrimGlobalCache(0);

        using (var reader = new FileReader(lzmaPath))
        using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true))
        {
            var stream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
            byte[] buf = new byte[blockSize];
            for (int b = 0; b <= 12; b++)
            {
                int offset = b * blockSize;
                Assert.Equal(blockSize, stream.ReadAt(offset, buf));
                Assert.True(buf.AsSpan().SequenceEqual(lzmaGolden.AsSpan(offset, blockSize)));
            }
            Assert.Equal(0, stream.PrefetchScheduledCount);
        }
    }

    [Fact]
    public void SevenZipHelper_PooledMethodsAndTrim_VerifyParityAndRejectCorruptStreams()
    {
        byte[] payload = new byte[256 * 1024];
        FillDeterministicPattern(payload, seed: 42);

        using var rawStream = new MemoryStream(payload, writable: false);
        using var lzmaBlockMs = new MemoryStream();
        SevenZipHelper.StreamCompress(rawStream, lzmaBlockMs, payload.Length, dictionarySize: 1 << 16);
        byte[] lzmaBlock = lzmaBlockMs.ToArray();

        rawStream.Position = 0;
        using var lzmaAloneMs = new MemoryStream();
        SevenZipHelper.StreamCompressAlone(rawStream, lzmaAloneMs, payload.Length, dictionarySize: 1 << 16);
        byte[] lzmaAlone = lzmaAloneMs.ToArray();

        byte[] blockDst = new byte[payload.Length];
        SevenZipHelper.DecompressBlock(lzmaBlock, 0, lzmaBlock.Length, blockDst, 0, payload.Length);
        Assert.Equal(payload, blockDst);

        using (var input = new MemoryStream(lzmaBlock, writable: false))
        using (var output = new MemoryStream())
        {
            SevenZipHelper.StreamDecompress(input, output, lzmaBlock.Length, payload.Length);
            Assert.Equal(payload, output.ToArray());
        }

        using (var aloneInput = new MemoryStream(lzmaAlone, writable: false))
        using (var aloneOutput = SevenZipHelper.StreamDecompress(aloneInput))
        {
            Assert.Equal(payload, aloneOutput.ToArray());
        }

        using (var aloneInput = new MemoryStream(lzmaAlone, writable: false))
        using (var aloneOutput = new MemoryStream())
        {
            long written = SevenZipHelper.StreamDecompressAlone(aloneInput, aloneOutput, lzmaAlone.Length, payload.Length, payload.Length);
            Assert.Equal(payload.Length, written);
            Assert.Equal(payload, aloneOutput.ToArray());
        }

        SevenZipHelper.TrimDecoderPool();

        byte[] postTrimDst = new byte[payload.Length];
        SevenZipHelper.DecompressBlock(lzmaBlock, 0, lzmaBlock.Length, postTrimDst, 0, payload.Length);
        Assert.Equal(payload, postTrimDst);

        Assert.ThrowsAny<Exception>(() => SevenZipHelper.DecompressBlock(lzmaBlock[..4], 0, 4, new byte[16], 0, 16));
        Assert.Throws<EndOfStreamException>(() => SevenZipHelper.DecompressBlock(lzmaBlock[..(lzmaBlock.Length / 2)], 0, lzmaBlock.Length / 2, new byte[payload.Length], 0, payload.Length));

        byte[] corruptProps = lzmaBlock.ToArray();
        corruptProps[0] = 0xFF;
        Assert.Throws<InvalidDataException>(() => SevenZipHelper.DecompressBlock(corruptProps, 0, corruptProps.Length, new byte[payload.Length], 0, payload.Length));

        using (var truncStream = new MemoryStream(lzmaBlock[..3], writable: false))
        using (var sink = new MemoryStream())
        {
            Assert.Throws<InvalidDataException>(() => SevenZipHelper.StreamDecompress(truncStream, sink, 3, payload.Length));
        }

        using (var truncAlone = new MemoryStream(lzmaAlone[..8], writable: false))
        {
            Assert.Throws<EndOfStreamException>(() => SevenZipHelper.StreamDecompress(truncAlone));
        }

        using (var truncAloneStream = new MemoryStream(lzmaAlone[..(lzmaAlone.Length / 2)], writable: false))
        using (var sink = new MemoryStream())
        {
            Assert.Throws<EndOfStreamException>(() => SevenZipHelper.StreamDecompressAlone(truncAloneStream, sink, lzmaAlone.Length / 2, payload.Length, payload.Length));
        }
    }

    [Fact]
    public void SevenZipHelper_LazyMultiBlockLzma_MaintainsLowSteadyStateAllocations()
    {
        const int blockCount = 32;
        const int blockSize = 128 * 1024;
        const int totalSize = blockCount * blockSize;

        using var workDir = new TempScope("lzma-alloc");
        string lzmaPath = Path.Combine(workDir.Root, "multi_lzma.bundle");
        byte[] golden = WriteUnityFsBundle(lzmaPath, totalSize, blockSize, UnityFsCompressionMode.Lzma, "CAB-lzma-pool");

        byte[] scratch = new byte[blockSize];

        using (var warmReader = new FileReader(lzmaPath))
        using (var warmBundle = new BundleFile(warmReader, null, allowParallelDecompression: false, lazyBlockDecompression: true))
        {
            var warmStream = Assert.IsType<UnityFsBlockStream>(warmBundle.BlocksStream);
            Assert.Equal(blockSize, warmStream.ReadAt(0, scratch));
        }

        using (var reader = new FileReader(lzmaPath))
        using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true))
        {
            var stream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int b = 0; b < blockCount; b++)
            {
                int offset = b * blockSize;
                Assert.Equal(blockSize, stream.ReadAt(offset, scratch));
                Assert.True(scratch.AsSpan().SequenceEqual(golden.AsSpan(offset, blockSize)));
            }
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            long allocatedBytes = allocAfter - allocBefore;

            Assert.Equal(blockCount, stream.DecompressedBlockReadCount);
            Assert.True(
                allocatedBytes < 1024 * 1024,
                $"Expected pooled lazy LZMA reads of {totalSize} bytes to allocate under 1 MiB, allocated {allocatedBytes} bytes.");
        }
    }

    [Fact]
    public void SevenZipHelper_MaliciousHugeDictionaryHeader_DoesNotAllocateUpfront()
    {
        byte[] fakeAlone = new byte[5 + 8 + 2];
        fakeAlone[0] = 0x5D;
        BinaryPrimitives.WriteUInt32LittleEndian(fakeAlone.AsSpan(1, 4), 0x7FFF_FFFFu);
        BinaryPrimitives.WriteInt64LittleEndian(fakeAlone.AsSpan(5, 8), 1024L * 1024 * 1024);
        fakeAlone[13] = 0x00;
        fakeAlone[14] = 0x01;

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        using (var ms = new MemoryStream(fakeAlone, writable: false))
        {
            Assert.ThrowsAny<IOException>(() => SevenZipHelper.StreamDecompress(ms));
        }

        using (var ms = new MemoryStream(fakeAlone, writable: false))
        using (var sink = new MemoryStream())
        {
            Assert.ThrowsAny<IOException>(() => SevenZipHelper.StreamDecompressAlone(ms, sink, fakeAlone.Length, 2L * 1024 * 1024 * 1024));
        }

        byte[] fakeBlock = new byte[5 + 2];
        fakeBlock[0] = 0x5D;
        BinaryPrimitives.WriteUInt32LittleEndian(fakeBlock.AsSpan(1, 4), 0x7FFF_FFFFu);
        Assert.ThrowsAny<IOException>(() => SevenZipHelper.DecompressBlock(fakeBlock, 0, fakeBlock.Length, new byte[64], 0, 64));

        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.True(allocated < 2 * 1024 * 1024, $"Huge dictionary header allocated {allocated} bytes.");
    }

    [Fact]
    public void SegmentedBufferStream_SparseGrowShrinkZeroFillCloneAndSpillWorkCorrectly()
    {
        using (var sparse = new SegmentedBufferStream())
        {
            sparse.SetLength(1_000_000);
            Assert.Equal(0, sparse.SegmentCount);
            sparse.SetLength(500_000);
            Assert.Equal(500_000, sparse.Length);
            Assert.Equal(0, sparse.SegmentCount);

            byte[] check = new byte[500_000];
            sparse.Position = 0;
            sparse.ReadExactly(check);
            Assert.All(check, b => Assert.Equal(0, b));
        }

        using (var stream = new SegmentedBufferStream())
        {
            byte[] head = Enumerable.Range(1, 16).Select(static i => (byte)i).ToArray();
            byte[] tail = Enumerable.Range(100, 32).Select(static i => (byte)i).ToArray();
            stream.Write(head);
            stream.Position = 200_000;
            stream.Write(tail);
            stream.SetLength(262_144);

            byte[] snapshot = stream.ToArray();
            Assert.Equal(262_144, snapshot.Length);
            Assert.Equal(head, snapshot[..16]);
            Assert.All(snapshot[16..200_000], b => Assert.Equal(0, b));
            Assert.Equal(tail, snapshot[200_000..200_032]);
            Assert.All(snapshot[200_032..], b => Assert.Equal(0, b));

            stream.SetLength(100_000);
            stream.SetLength(262_144);
            byte[] regrown = stream.ToArray();
            Assert.All(regrown[100_000..], b => Assert.Equal(0, b));
        }

        byte[] golden = new byte[300_000];
        FillDeterministicPattern(golden, seed: 99);
        Stream clone;
        using (var parent = new SegmentedBufferStream())
        {
            parent.Write(golden);
            Assert.True(parent.SegmentCount > 0);
            clone = parent.CloneWithIndependentPosition();
            Assert.Throws<InvalidOperationException>(() => parent.SpillToStream(new MemoryStream()));
        }

        using (clone)
        {
            Assert.False(clone.CanWrite);
            Assert.Throws<NotSupportedException>(() => clone.WriteByte(1));
            var randomAccess = (IRandomAccessBlockReader)clone;
            Parallel.For(0, 8, worker =>
            {
                int offset = worker * 35_000;
                int len = Math.Min(50_000, golden.Length - offset);
                byte[] buf = new byte[len];
                Assert.Equal(len, randomAccess.ReadAt(offset, buf));
                Assert.True(buf.AsSpan().SequenceEqual(golden.AsSpan(offset, len)));
            });
        }

        using (var spillSrc = new SegmentedBufferStream())
        using (var spillDst = new MemoryStream())
        {
            spillSrc.Write(golden);
            Assert.True(spillSrc.SegmentCount > 0);
            spillSrc.SpillToStream(spillDst);
            Assert.Equal(0, spillSrc.SegmentCount);
            Assert.Equal(0, spillSrc.Length);
            Assert.Equal(golden, spillDst.ToArray());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContainerStreamExtraction_GZipAndBrotli_UsesSegmentedBufferAndSpillsTempFile(bool isBrotli)
    {
        byte[] smallPayload = new byte[16 * 1024];
        FillDeterministicPattern(smallPayload, seed: 7);
        byte[] largePayload = new byte[256 * 1024];
        FillDeterministicPattern(largePayload, seed: 13);

        byte[] smallCompressed = CompressGZipOrBrotli(smallPayload, isBrotli);
        byte[] largeCompressed = CompressGZipOrBrotli(largePayload, isBrotli);
        string ext = isBrotli ? ".br" : ".gz";

        using (var compressedReader = AssetInputReader.OpenOwned($"small.bin{ext}", new MemoryStream(smallCompressed, writable: false)))
        using (var result = ContainerStreamExtraction.DecompressContainerStream(
            compressedReader,
            isBrotli,
            extractionBudget: null,
            inMemoryLimit: 128 * 1024))
        {
            Assert.IsType<SegmentedBufferStream>(result.BaseStream);
            Assert.Equal(smallPayload, result.ReadBytes(smallPayload.Length));
        }

        string tempFilePath;
        using (var compressedReader = AssetInputReader.OpenOwned($"large.bin{ext}", new MemoryStream(largeCompressed, writable: false)))
        using (var result = ContainerStreamExtraction.DecompressContainerStream(
            compressedReader,
            isBrotli,
            extractionBudget: null,
            inMemoryLimit: 64 * 1024))
        {
            var fs = Assert.IsType<FileStream>(result.BaseStream);
            tempFilePath = fs.Name;
            Assert.Equal(largePayload, result.ReadBytes(largePayload.Length));
        }

        Assert.False(File.Exists(tempFilePath), "Spilled temp file should be deleted on dispose.");
    }

    [Fact]
    public void ContainerStreamExtraction_CorruptBrotli_ThrowsInvalidDataException()
    {
        byte[] corrupt = [0xFF, 0xFE, 0xFD, 0xFC, 0xFB, 0xFA, 0x11, 0x22, 0x33, 0x44];
        using var reader = AssetInputReader.OpenOwned("corrupt.br", new MemoryStream(corrupt, writable: false));
        Assert.Throws<InvalidDataException>(() =>
            ContainerStreamExtraction.DecompressContainerStream(
                reader,
                isBrotli: true,
                extractionBudget: null,
                inMemoryLimit: 64 * 1024));
    }

    [Fact]
    public void ArchiveContainerReader_DeflateEntry_UsesSegmentedBufferAndSpillsAboveThreshold()
    {
        byte[] smallData = new byte[12 * 1024];
        FillDeterministicPattern(smallData, seed: 21);
        byte[] largeData = new byte[192 * 1024];
        FillDeterministicPattern(largeData, seed: 29);

        using var workDir = new TempScope("zip-deflate");
        string zipPath = Path.Combine(workDir.Root, "deflate.zip");
        using (var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            WriteZipEntry(archive, "small.bin", smallData, CompressionLevel.Optimal);
            WriteZipEntry(archive, "large.bin", largeData, CompressionLevel.Optimal);
        }

        using var container = ArchiveContainerReader.Open(zipPath);
        Assert.True(container.TryGetEntry("small.bin", out var smallEntry));
        Assert.True(container.TryGetEntry("large.bin", out var largeEntry));

        using (var smallStream = container.OpenEntryStream(smallEntry, inMemoryThresholdBytes: 32 * 1024))
        {
            Assert.IsType<SegmentedBufferStream>(smallStream);
            byte[] actual = new byte[smallData.Length];
            smallStream.ReadExactly(actual);
            Assert.Equal(smallData, actual);
        }

        string spilledPath;
        using (var largeStream = container.OpenEntryStream(largeEntry, inMemoryThresholdBytes: 32 * 1024))
        {
            var fs = Assert.IsType<FileStream>(largeStream);
            spilledPath = fs.Name;
            byte[] actual = new byte[largeData.Length];
            largeStream.ReadExactly(actual);
            Assert.Equal(largeData, actual);
        }

        Assert.False(File.Exists(spilledPath));
    }

    [Fact]
    public void LegacyUnityRaw_ZeroCopyLazyLoad_SurvivesParentReaderDisposal()
    {
        byte[] nodeA = new byte[64 * 1024];
        byte[] nodeB = new byte[96 * 1024];
        FillDeterministicPattern(nodeA, seed: 5);
        FillDeterministicPattern(nodeB, seed: 19);

        using var workDir = new TempScope("legacy-raw");
        string bundlePath = Path.Combine(workDir.Root, "legacy.raw.unity3d");
        WriteLegacyBundle(bundlePath, "UnityRaw", [("CAB-raw-a", nodeA), ("CAB-raw-b", nodeB)]);

        using var cacheScope = BundleFile.PushCacheDirectoryScope(null);
        BundleFile bundle;
        using (var reader = new FileReader(bundlePath))
        {
            bundle = new BundleFile(reader);
        }

        using (bundle)
        {
            Assert.True(bundle.UsedLazyBlockDecompression);
            Assert.Equal(0, bundle.DecompressedBlockCount);
            Assert.Equal(2, bundle.fileList.Length);

            byte[] readA = new byte[nodeA.Length];
            bundle.fileList[0].stream.Position = 0;
            bundle.fileList[0].stream.ReadExactly(readA);
            Assert.Equal(nodeA, readA);

            byte[] readB = new byte[nodeB.Length];
            bundle.fileList[1].stream.Position = 0;
            bundle.fileList[1].stream.ReadExactly(readB);
            Assert.Equal(nodeB, readB);
        }

        AssertCanOpenExclusivelyAndDelete(bundlePath);
    }

    [Fact]
    public void LegacyUnityWeb_StreamingLzmaLoad_UsesTempFileWithoutIntermediateMemoryStream()
    {
        byte[] nodeA = new byte[128 * 1024];
        byte[] nodeB = new byte[160 * 1024];
        FillDeterministicPattern(nodeA, seed: 31);
        FillDeterministicPattern(nodeB, seed: 37);

        using var workDir = new TempScope("legacy-web");
        string bundlePath = Path.Combine(workDir.Root, "legacy.web.unity3d");
        WriteLegacyBundle(bundlePath, "UnityWeb", [("CAB-web-a", nodeA), ("CAB-web-b", nodeB)]);

        using var cacheScope = BundleFile.PushCacheDirectoryScope(null);
        using (var reader = new FileReader(bundlePath))
        using (var bundle = new BundleFile(reader, decompressionCache: null, allowParallelDecompression: false, lowMemoryThresholdOverride: 0L))
        {
            Assert.IsType<FileStream>(bundle.BlocksStream);
            Assert.Equal(2, bundle.fileList.Length);

            byte[] readA = new byte[nodeA.Length];
            bundle.fileList[0].stream.Position = 0;
            bundle.fileList[0].stream.ReadExactly(readA);
            Assert.Equal(nodeA, readA);

            byte[] readB = new byte[nodeB.Length];
            bundle.fileList[1].stream.Position = 0;
            bundle.fileList[1].stream.ReadExactly(readB);
            Assert.Equal(nodeB, readB);
        }

        AssertCanOpenExclusivelyAndDelete(bundlePath);
    }

    [Fact]
    public void ZipContainerLoader_StoredSplitEntries_UsesCompositeSplitStreamAndReleasesOnClear()
    {
        const int partSize = 40_000;
        const int partCount = 4;
        byte[] payload = new byte[partSize * partCount];
        FillDeterministicPattern(payload, seed: 63);

        using var workDir = new TempScope("zip-split");
        string apkPath = Path.Combine(workDir.Root, "split_game.apk");
        using (var fs = new FileStream(apkPath, FileMode.Create, FileAccess.Write))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            WriteZipEntry(archive, "assets/bin/Data/marker.txt", "unity"u8.ToArray(), CompressionLevel.NoCompression);
            for (int p = 0; p < partCount; p++)
            {
                WriteZipEntry(
                    archive,
                    $"assets/bin/Data/shared.resS.split{p}",
                    payload.AsSpan(p * partSize, partSize),
                    CompressionLevel.NoCompression);
            }
        }

        using var manager = new AssetsManager();
        var context = new LoadContext(1, sessionGeneration: manager.SessionGeneration);
        AssetContainerLoader.LoadFile(manager, apkPath, context);
        Assert.Empty(context.Diagnostics);

        Assert.True(manager.TryGetBundleScopedResourceReader(
            apkPath + "!assets/bin/Data",
            "shared.resS",
            "shared.resS",
            out var resReader));

        var composite = Assert.IsType<CompositeSplitStream>(resReader.BaseStream);
        Assert.Equal(payload.Length, composite.Length);

        byte[] seq = new byte[payload.Length];
        composite.Position = 0;
        composite.ReadExactly(seq);
        Assert.Equal(payload, seq);

        for (int boundary = 1; boundary < partCount; boundary++)
        {
            int start = boundary * partSize - 128;
            int len = 256;
            byte[] slice = new byte[len];
            Assert.Equal(len, composite.ReadAt(start, slice));
            Assert.Equal(payload.AsSpan(start, len).ToArray(), slice);
        }

        using (var cloned = composite.CloneWithIndependentPosition())
        {
            byte[] cross = new byte[512];
            cloned.Position = partSize - 256;
            cloned.ReadExactly(cross);
            Assert.Equal(payload.AsSpan(partSize - 256, 512).ToArray(), cross);
        }

        manager.Clear();
        Assert.False(composite.CanRead);
        AssertCanOpenExclusivelyAndDelete(apkPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WebFile_WrappedInCompressedContainer_SurvivesParentDisposalWithZeroCopyViews(bool isBrotli)
    {
        byte[] entryOne = new byte[72 * 1024];
        byte[] entryTwo = new byte[84 * 1024];
        FillDeterministicPattern(entryOne, seed: 71);
        FillDeterministicPattern(entryTwo, seed: 79);

        byte[] webBytes = BuildWebFile([("data.unity3d", entryOne), ("side.resS", entryTwo)]);
        byte[] compressed = CompressGZipOrBrotli(webBytes, isBrotli);

        WebFile webFile;
        FileReader clonedReader;
        using (var compressedReader = AssetInputReader.OpenOwned(isBrotli ? "web.data.br" : "web.data.gz", new MemoryStream(compressed, writable: false)))
        using (var decompressedReader = ContainerStreamExtraction.DecompressContainerStream(
            compressedReader,
            isBrotli,
            extractionBudget: null,
            inMemoryLimit: 4 * 1024 * 1024))
        {
            Assert.IsType<SegmentedBufferStream>(decompressedReader.BaseStream);
            webFile = new WebFile(decompressedReader);
            clonedReader = decompressedReader.Clone();
        }

        using (clonedReader)
        {
            Assert.Equal(2, webFile.fileList.Length);
            using (var s0 = webFile.fileList[0].stream)
            using (var s1 = webFile.fileList[1].stream)
            {
                var sub0 = Assert.IsType<SubStream>(s0);
                Assert.IsType<SegmentedBufferStream>(sub0.BaseStream);

                byte[] actual0 = new byte[entryOne.Length];
                s0.Position = 0;
                s0.ReadExactly(actual0);
                Assert.Equal(entryOne, actual0);

                byte[] actual1 = new byte[entryTwo.Length];
                s1.Position = 0;
                s1.ReadExactly(actual1);
                Assert.Equal(entryTwo, actual1);
            }

            clonedReader.Position = 0;
            Assert.Equal(webBytes, clonedReader.ReadBytes(webBytes.Length));
        }
    }

    [Fact]
    public void DecompressedBundleCache_WarmReopenHitsAndInvalidatesOnMutations()
    {
        const int blockCount = 8;
        const int blockSize = 128 * 1024;
        using var workDir = new TempScope("decomp-cache");
        string bundlePath = Path.Combine(workDir.Root, "cached.bundle");
        string cacheDir = Path.Combine(workDir.Root, "cache");
        byte[] golden = WriteUnityFsBundle(bundlePath, blockCount * blockSize, blockSize, UnityFsCompressionMode.Lz4, "CAB-cache");

        var cache = new DecompressedBundleCache(cacheDir, maxTotalBytes: 64L * 1024 * 1024);

        string blocksPath;
        string manifestPath;
        using (var reader = new FileReader(bundlePath))
        using (var bundle = new BundleFile(reader, cache, allowParallelDecompression: false, lazyBlockDecompression: false))
        {
            Assert.False(bundle.LoadedFromDecompressionCache);
            Assert.Equal(1, cache.CacheMisses);
            Assert.Equal(0, cache.CacheHits);
            blocksPath = bundle.CachedBlocksPath!;
            manifestPath = Path.Combine(Path.GetDirectoryName(blocksPath)!, "manifest.json");
            Assert.Equal(golden, ReadAllBytes(bundle.fileList[0].stream));
        }

        using (var reader = new FileReader(bundlePath))
        using (var bundle = new BundleFile(reader, cache, allowParallelDecompression: false, lazyBlockDecompression: false))
        {
            Assert.True(bundle.LoadedFromDecompressionCache);
            Assert.Equal(1, cache.CacheMisses);
            Assert.Equal(1, cache.CacheHits);
            Assert.Equal(golden, ReadAllBytes(bundle.fileList[0].stream));
        }

        File.WriteAllText(manifestPath, "{corrupt-json", Encoding.UTF8);
        using (var reader = new FileReader(bundlePath))
        using (var bundle = new BundleFile(reader, cache, allowParallelDecompression: false, lazyBlockDecompression: false))
        {
            Assert.False(bundle.LoadedFromDecompressionCache);
            Assert.Equal(2, cache.CacheMisses);
            Assert.Equal(golden, ReadAllBytes(bundle.fileList[0].stream));
        }

        using (var fs = new FileStream(blocksPath, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            fs.SetLength(fs.Length - 64);
        }
        using (var reader = new FileReader(bundlePath))
        using (var bundle = new BundleFile(reader, cache, allowParallelDecompression: false, lazyBlockDecompression: false))
        {
            Assert.False(bundle.LoadedFromDecompressionCache);
            Assert.Equal(3, cache.CacheMisses);
            Assert.Equal(golden, ReadAllBytes(bundle.fileList[0].stream));
        }

        var originalWriteUtc = File.GetLastWriteTimeUtc(bundlePath);
        File.SetLastWriteTimeUtc(bundlePath, originalWriteUtc.AddSeconds(5));
        using (var reader = new FileReader(bundlePath))
        using (var bundle = new BundleFile(reader, cache, allowParallelDecompression: false, lazyBlockDecompression: false))
        {
            Assert.False(bundle.LoadedFromDecompressionCache);
            Assert.Equal(4, cache.CacheMisses);
            Assert.Equal(golden, ReadAllBytes(bundle.fileList[0].stream));
        }

        var fpMissA = cache.GetOrExtractBlocks(bundlePath, golden.Length, s => s.Write(golden), decryptionFingerprint: "fp-a");
        Assert.False(fpMissA.FromCache);
        var fpHitA = cache.GetOrExtractBlocks(bundlePath, golden.Length, s => s.Write(golden), decryptionFingerprint: "fp-a");
        Assert.True(fpHitA.FromCache);
        var fpMissB = cache.GetOrExtractBlocks(bundlePath, golden.Length, s => s.Write(golden), decryptionFingerprint: "fp-b");
        Assert.False(fpMissB.FromCache);

        using (var fs = new FileStream(bundlePath, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            fs.Write(new byte[16]);
        }
        using (var reader = new FileReader(bundlePath))
        using (var bundle = new BundleFile(reader, cache, allowParallelDecompression: false, lazyBlockDecompression: false))
        {
            Assert.False(bundle.LoadedFromDecompressionCache);
            Assert.Equal(golden, ReadAllBytes(bundle.fileList[0].stream));
        }
    }

    [Fact]
    public void MultiBundleLoading_SharesExternalResSWithoutRedundantDecompression()
    {
        using var workDir = new TempScope("multi-bundle-ress");
        string dataDir = Path.Combine(workDir.Root, "data");
        string cacheDir = Path.Combine(workDir.Root, "cache");
        Directory.CreateDirectory(dataDir);

        byte[] sharedResS = new byte[512 * 1024];
        FillDeterministicPattern(sharedResS, seed: 88);
        string resSPath = Path.Combine(dataDir, "shared_scene.resS");
        File.WriteAllBytes(resSPath, sharedResS);

        byte[] sfBytesA = BuildMultiBlockSerializedFile("sceneA_text", 300 * 1024, 'A');
        byte[] sfBytesB = BuildMultiBlockSerializedFile("sceneB_text", 300 * 1024, 'B');
        string bundleAPath = Path.Combine(dataDir, "bundle_a.bundle");
        string bundleBPath = Path.Combine(dataDir, "bundle_b.bundle");
        WriteUnityFsBundleFromPayload(bundleAPath, sfBytesA, 128 * 1024, UnityFsCompressionMode.Lz4, "CAB-scene-a");
        WriteUnityFsBundleFromPayload(bundleBPath, sfBytesB, 128 * 1024, UnityFsCompressionMode.Lz4, "CAB-scene-b");

        var cache = new DecompressedBundleCache(cacheDir, maxTotalBytes: 64L * 1024 * 1024);

        using (var manager = new AssetsManager { DecompressionCache = cache })
        {
            manager.LoadFiles([bundleAPath, bundleBPath]);
            var files = manager.SnapshotAssetsFiles().OrderBy(f => f.fileName, StringComparer.Ordinal).ToArray();
            Assert.Equal(2, files.Length);
            Assert.Equal(2, cache.CacheMisses);
            Assert.Equal(0, cache.CacheHits);

            byte[] resA = new ResourceReader("shared_scene.resS", files[0], 0, sharedResS.Length).GetData();
            byte[] resB = new ResourceReader("shared_scene.resS", files[1], 0, sharedResS.Length).GetData();
            Assert.Equal(sharedResS, resA);
            Assert.Equal(sharedResS, resB);
            Assert.True(manager.resourceFileReaders.ContainsKey("shared_scene.resS"));
        }

        using (var manager = new AssetsManager { DecompressionCache = cache })
        {
            manager.LoadFiles([bundleAPath, bundleBPath]);
            var files = manager.SnapshotAssetsFiles().OrderBy(f => f.fileName, StringComparer.Ordinal).ToArray();
            Assert.Equal(2, files.Length);
            Assert.Equal(2, cache.CacheMisses);
            Assert.Equal(2, cache.CacheHits);

            byte[] resA = new ResourceReader("shared_scene.resS", files[0], 0, sharedResS.Length).GetData();
            Assert.Equal(sharedResS, resA);
        }
    }

    [Fact]
    public void OodleBlockCompressionProvider_IsOodleFrame_ValidatesHeadersAndFlags()
    {
        byte[] validFirstBytes = [0x8C, 0xCC];
        byte[] validAlgos = [0x05, 0x06, 0x0A, 0x0B, 0x0C];
        byte[] checksumFlags = [0x00, 0x80];

        foreach (byte b0 in validFirstBytes)
        {
            foreach (byte algo in validAlgos)
            {
                foreach (byte flag in checksumFlags)
                {
                    byte b1 = (byte)(algo | flag);
                    Assert.True(OodleBlockCompressionProvider.IsOodleFrame([b0, b1]), $"Expected valid header 0x{b0:X2} 0x{b1:X2}.");
                    Assert.True(OodleBlockCompressionProvider.IsOodleFrame([b0, b1, 0xAA, 0xBB]), $"Expected valid longer header 0x{b0:X2} 0x{b1:X2}.");
                }
            }
        }

        Assert.False(OodleBlockCompressionProvider.IsOodleFrame(ReadOnlySpan<byte>.Empty));
        Assert.False(OodleBlockCompressionProvider.IsOodleFrame([0x8C]));
        Assert.False(OodleBlockCompressionProvider.IsOodleFrame([0xCC]));

        byte[][] invalidHeaders =
        [
            [0x00, 0x06],
            [0x8D, 0x06],
            [0xCB, 0x06],
            [0xFF, 0x06],
            [0x8C, 0x00],
            [0x8C, 0x04],
            [0x8C, 0x07],
            [0x8C, 0x08],
            [0x8C, 0x09],
            [0x8C, 0x0D],
            [0xCC, 0x0D],
            [0xCC, 0x8D],
            [0x8C, 0x0E],
            [0x8C, 0x0F],
            [0x8C, 0x15],
            [0x8C, 0x16],
            [0x8C, 0x26],
            [0x8C, 0x46],
            [0x8C, 0x76],
            [0xCC, 0x96],
            [0x8C, 0x3A]
        ];

        foreach (byte[] header in invalidHeaders)
        {
            Assert.False(OodleBlockCompressionProvider.IsOodleFrame(header), $"Expected invalid header 0x{header[0]:X2} 0x{header[1]:X2}.");
        }
    }

    internal static bool RequireNativeOodle =>
        Environment.GetEnvironmentVariable("ASSETSTUDIO_TEST_OODLE") switch
        {
            null or "" => true,
            "unavailable" => false,
            _ => throw new InvalidOperationException("Unknown Oodle test profile.")
        };

    public static TheoryData<bool> NativeOodleRequirements => new() { RequireNativeOodle };

    [Theory]
    [MemberData(nameof(NativeOodleRequirements))]
    public async Task NativeOodle_RealLibrary_MultiCodecUnityFsRoundTripOrExplicitRejection(bool requireNative)
    {
        if (requireNative)
        {
            await VerifyNativeOodleRoundTrip();
        }
        else
        {
            Assert.False(OodleBlockCompressionProvider.TryProbeNativeLibrary(out var path, out var diagnostic));
            Assert.Null(path);
            Assert.False(string.IsNullOrWhiteSpace(diagnostic));
            Assert.False(BlockCompressionRegistry.HasExplicitCodecRegistration(CustomOodleCodecId));
            var provider = OodleBlockCompressionProvider.Instance;
            Assert.False(provider.IsAvailable);
            byte[] destination = [0x42, 0x73];
            var error = Assert.Throws<BlockCompressionUnavailableException>(() =>
                provider.Decompress([0x8C, 0x06], destination, CustomOodleCodecId));
            Assert.Equal("Oodle", error.CodecName);
            Assert.Equal(CustomOodleCodecId, error.CodecId);
            Assert.Equal(diagnostic, error.DiagnosticDetail);
            Assert.Equal(new byte[] { 0x42, 0x73 }, destination);
        }
    }

    private static async Task VerifyNativeOodleRoundTrip()
    {
        bool probed = OodleBlockCompressionProvider.TryProbeNativeLibrary(out string? libPath, out string? diag);
        Assert.True(probed && !string.IsNullOrWhiteSpace(libPath), diag ?? "Expected native Oodle library to be discoverable.");
        Assert.True(OodleBlockCompressionProvider.Instance.IsAvailable);
        Assert.False(BlockCompressionRegistry.HasExplicitCodecRegistration(CustomOodleCodecId));

        using var compressor = NativeOodleCompressor.Load(libPath!);
        using var workDir = new TempScope("oodle-native");

        const int blockCount = 12;
        const int blockSize = 128 * 1024;
        const int totalSize = blockCount * blockSize;
        const int threadCount = 12;

        (string Name, int CompressorId, bool Required)[] codecs =
        [
            ("Kraken", 8, true),
            ("Mermaid", 9, true),
            ("Selkie", 11, true),
            ("Leviathan", 13, true),
            ("LZNA", 7, false),
            ("BitKnit", 10, false)
        ];

        try
        {
            foreach (var codec in codecs)
            {
                byte[] payload = new byte[totalSize];
                for (int b = 0; b < blockCount; b++)
                {
                    Span<byte> block = payload.AsSpan(b * blockSize, blockSize);
                    if ((b & 1) == 0)
                    {
                        FillDeterministicPattern(block, seed: codec.CompressorId * 17 + b + 1);
                    }
                    else
                    {
                        new Random(5000 + codec.CompressorId * 31 + b).NextBytes(block);
                    }
                }

                if (!codec.Required && !compressor.TryCompress(codec.CompressorId, payload.AsSpan(0, blockSize), level: 4, out _))
                {
                    continue;
                }

                string expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));
                string bundlePath = Path.Combine(workDir.Root, $"oodle_{codec.Name.ToLowerInvariant()}.bundle");
                bool sawCompressedFrame = false;
                bool sawRawOodleFrame = false;

                WriteCustomOodleUnityFsBundle(
                    bundlePath,
                    payload,
                    blockSize,
                    "CAB-oodle-native",
                    raw =>
                    {
                        byte[] encoded = compressor.Compress(codec.CompressorId, raw, level: 4);
                        Assert.True(OodleBlockCompressionProvider.IsOodleFrame(encoded), $"Native {codec.Name} emitted unrecognized header 0x{encoded[0]:X2} 0x{encoded[1]:X2}.");
                        if (encoded[0] == 0x8C)
                        {
                            sawCompressedFrame = true;
                        }
                        else if (encoded[0] == 0xCC)
                        {
                            sawRawOodleFrame = true;
                        }
                        return encoded;
                    });

                Assert.True(sawCompressedFrame, $"Expected native {codec.Name} to produce at least one 0x8C frame header.");
                Assert.True(sawRawOodleFrame, $"Expected native {codec.Name} to produce at least one 0xCC frame header for random blocks.");

                using (var reader = new FileReader(bundlePath))
                using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: false))
                {
                    Assert.False(bundle.UsedLazyBlockDecompression);
                    Assert.False(bundle.UsedParallelDecompression);
                    Assert.Equal(blockCount, bundle.DecompressedBlockCount);
                    byte[] actual = ReadAllBytes(Assert.Single(bundle.fileList).stream);
                    Assert.Equal(expectedSha, Convert.ToHexStringLower(SHA256.HashData(actual)));
                    Assert.Equal(payload, actual);
                }

                using (var reader = new FileReader(bundlePath))
                using (var bundle = new BundleFile(reader, null, allowParallelDecompression: true, lazyBlockDecompression: false))
                {
                    Assert.False(bundle.UsedLazyBlockDecompression);
                    Assert.True(bundle.UsedParallelDecompression);
                    Assert.Equal(blockCount, bundle.DecompressedBlockCount);
                    byte[] actual = ReadAllBytes(Assert.Single(bundle.fileList).stream);
                    Assert.Equal(expectedSha, Convert.ToHexStringLower(SHA256.HashData(actual)));
                    Assert.Equal(payload, actual);
                }

                UnityFsBlockStream.TrimGlobalCache(0);
                using (var reader = new FileReader(bundlePath))
                using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true))
                {
                    Assert.True(bundle.UsedLazyBlockDecompression);
                    Assert.Equal(0, bundle.DecompressedBlockCount);
                    var regStream = Assert.IsType<RegisteredCodecBlockStream>(bundle.BlocksStream);

                    const int targetBlock = 6;
                    int readOffset = targetBlock * blockSize + 1024;
                    const int readLength = 4096;
                    var entryStream = Assert.Single(bundle.fileList).stream;
                    byte[] slice = new byte[readLength];
                    entryStream.Position = readOffset;
                    entryStream.ReadExactly(slice);

                    Assert.Equal(payload.AsSpan(readOffset, readLength).ToArray(), slice);
                    Assert.Equal(1, regStream.DecompressedBlockReadCount);
                }

                UnityFsBlockStream.TrimGlobalCache(0);
                using (var reader = new FileReader(bundlePath))
                using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true))
                {
                    var regStream = Assert.IsType<RegisteredCodecBlockStream>(bundle.BlocksStream);
                    var entryStream = Assert.Single(bundle.fileList).stream;
                    byte[] scratch = new byte[blockSize];
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    for (int b = 0; b < blockCount; b++)
                    {
                        entryStream.Position = (long)b * blockSize;
                        entryStream.ReadExactly(scratch);
                        hasher.AppendData(scratch);
                    }

                    Assert.Equal(expectedSha, Convert.ToHexStringLower(hasher.GetHashAndReset()));
                    Assert.True(regStream.PrefetchScheduledCount > 0, $"Expected adaptive prefetch for sequential native {codec.Name} reads.");
                }

                UnityFsBlockStream.TrimGlobalCache(0);
                using (var reader = new FileReader(bundlePath))
                using (var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lazyBlockDecompression: true))
                {
                    var regStream = Assert.IsType<RegisteredCodecBlockStream>(bundle.BlocksStream);
                    int targetOffset = 4 * blockSize;
                    byte[] expectedBlock = payload.AsSpan(targetOffset, blockSize).ToArray();
                    using var barrier = new Barrier(threadCount);
                    var tasks = Enumerable.Range(0, threadCount).Select(_ => Task.Run(() =>
                    {
                        byte[] buf = new byte[blockSize];
                        barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                        int read = regStream.ReadAt(targetOffset, buf);
                        Assert.Equal(blockSize, read);
                        Assert.Equal(expectedBlock, buf);
                    })).ToArray();
                    await Task.WhenAll(tasks);

                    Assert.Equal(1, regStream.DecompressedBlockReadCount);
                    Assert.Equal(threadCount - 1, regStream.CoalescedRequestCount + regStream.CacheHitCount);
                }

                byte[] randomBytes = new byte[192 * 1024];
                new Random(9000 + codec.CompressorId).NextBytes(randomBytes);
                (long PathId, string Name, string Text)[] textAssets =
                [
                    (101L, $"oodle_{codec.Name}_comp_a", new string('A', 180 * 1024)),
                    (102L, $"oodle_{codec.Name}_rand_b", Convert.ToBase64String(randomBytes)),
                    (103L, $"oodle_{codec.Name}_comp_c", new string('C', 180 * 1024)),
                    (104L, $"oodle_{codec.Name}_mixed_d", $"{codec.Name}:{new string('D', 140 * 1024)}")
                ];

                byte[] sfBytes = FormatsAndCliTests.BuildSerializedFileWithObjects(
                    "2021.3.16f1",
                    textAssets.Select(a => (a.PathId, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary(a.Name, a.Text), true)).ToArray());
                string assetsBundlePath = Path.Combine(workDir.Root, $"oodle_{codec.Name.ToLowerInvariant()}_assets.bundle");
                WriteCustomOodleUnityFsBundle(
                    assetsBundlePath,
                    sfBytes,
                    blockSize,
                    $"CAB-oodle-{codec.Name.ToLowerInvariant()}",
                    raw => compressor.Compress(codec.CompressorId, raw, level: 4));

                foreach (bool lazyLoading in new[] { false, true })
                {
                    UnityFsBlockStream.TrimGlobalCache(0);
                    using var manager = new AssetsManager { LazyLoading = lazyLoading };
                    manager.LoadFiles(assetsBundlePath);
                    Assert.DoesNotContain(manager.Diagnostics, d => d.Severity == AssetDiagnosticSeverity.Error);
                    var sf = Assert.Single(manager.assetsFileList);
                    var loaded = lazyLoading
                        ? manager.ProjectIndex.GetHandlesForFile(sf.fileName)
                            .Select(h => manager.ResolveHandle(h))
                            .OfType<TextAsset>()
                            .ToDictionary(t => t.m_PathID)
                        : sf.Objects.OfType<TextAsset>().ToDictionary(t => t.m_PathID);
                    Assert.Equal(textAssets.Length, loaded.Count);
                    foreach (var expected in textAssets)
                    {
                        var actual = loaded[expected.PathId];
                        Assert.Equal(expected.Name, actual.m_Name);
                        Assert.Equal(Encoding.UTF8.GetBytes(expected.Text), actual.m_Script);
                    }
                }
            }
        }
        finally
        {
            UnityFsBlockStream.TrimGlobalCache(0);
        }
    }

    private static RegisteredCodecBlockStream OpenRegisteredCodecStream(string bundlePath, IBlockCompressionProvider provider)
    {
        using var reader = new FileReader(bundlePath);
        Assert.Equal("UnityFS", reader.ReadStringToNull());
        uint version = reader.ReadUInt32();
        _ = reader.ReadStringToNull();
        _ = reader.ReadStringToNull();
        _ = reader.ReadInt64();
        uint compInfoSize = reader.ReadUInt32();
        _ = reader.ReadUInt32();
        var flags = (ArchiveFlags)reader.ReadUInt32();
        if (version >= 7)
        {
            reader.AlignStream(16);
        }

        byte[] infoBytes = reader.ReadBytes(checked((int)compInfoSize));
        if ((flags & ArchiveFlags.BlockInfoNeedPaddingAtStart) != 0)
        {
            reader.AlignStream(16);
        }

        long payloadStart = reader.Position;
        using var infoReader = new EndianBinaryReader(new MemoryStream(infoBytes, writable: false));
        _ = infoReader.ReadBytes(16);
        int blockCount = infoReader.ReadInt32();
        var blocks = new BundleFile.StorageBlock[blockCount];
        var compOffsets = new long[blockCount];
        var uncompOffsets = new long[blockCount];
        long compCursor = 0;
        long uncompCursor = 0;
        for (int i = 0; i < blockCount; i++)
        {
            uint u = infoReader.ReadUInt32();
            uint c = infoReader.ReadUInt32();
            var f = (StorageBlockFlags)infoReader.ReadUInt16();
            blocks[i] = new BundleFile.StorageBlock { uncompressedSize = u, compressedSize = c, flags = f };
            compOffsets[i] = compCursor;
            uncompOffsets[i] = uncompCursor;
            compCursor += c;
            uncompCursor += u;
        }

        var handle = SharedFileHandle.Acquire(bundlePath);
        try
        {
            return new RegisteredCodecBlockStream(
                handle,
                payloadStart,
                blocks,
                compOffsets,
                uncompOffsets,
                uncompCursor,
                codecProviderOverride: provider);
        }
        catch
        {
            handle.Release();
            throw;
        }
    }

    private static BundleFile.StorageBlock MakeBlock(uint compressed, uint uncompressed, CompressionType compression) =>
        new()
        {
            compressedSize = compressed,
            uncompressedSize = uncompressed,
            flags = (StorageBlockFlags)compression
        };

    private static byte[] WriteUnityFsBundle(string outputPath, int totalBytes, int blockSize, UnityFsCompressionMode mode, string entryName)
    {
        byte[] payload = new byte[totalBytes];
        for (int offset = 0, blockIdx = 0; offset < totalBytes; offset += blockSize, blockIdx++)
        {
            int len = Math.Min(blockSize, totalBytes - offset);
            FillDeterministicPattern(payload.AsSpan(offset, len), seed: blockIdx + 1);
        }

        WriteUnityFsBundleFromPayload(outputPath, payload, blockSize, mode, entryName);
        return payload;
    }

    private static void WriteUnityFsBundleFromPayload(string outputPath, byte[] payload, int blockSize, UnityFsCompressionMode mode, string entryName)
    {
        var blocks = new List<(uint Uncompressed, uint Compressed, ushort Flags)>();
        using var blocksData = new MemoryStream();
        for (int offset = 0; offset < payload.Length; offset += blockSize)
        {
            int len = Math.Min(blockSize, payload.Length - offset);
            byte[] encoded = EncodeBlock(payload.AsSpan(offset, len), mode);
            blocksData.Write(encoded, 0, encoded.Length);
            blocks.Add(((uint)len, (uint)encoded.Length, (ushort)mode));
        }

        using var infoMs = new MemoryStream();
        infoMs.Write(new byte[16]);
        WriteInt32BE(infoMs, blocks.Count);
        foreach (var (u, c, f) in blocks)
        {
            WriteUInt32BE(infoMs, u);
            WriteUInt32BE(infoMs, c);
            WriteUInt16BE(infoMs, f);
        }
        WriteInt32BE(infoMs, 1);
        WriteInt64BE(infoMs, 0L);
        WriteInt64BE(infoMs, payload.Length);
        WriteUInt32BE(infoMs, 4u);
        infoMs.Write(Encoding.UTF8.GetBytes(entryName));
        infoMs.WriteByte(0);

        byte[] rawInfo = infoMs.ToArray();
        bool compressInfo = mode is UnityFsCompressionMode.Lz4 or UnityFsCompressionMode.Lz4HC;
        byte[] encodedInfo = compressInfo ? EncodeBlock(rawInfo, mode) : rawInfo;
        uint infoCodec = compressInfo ? (uint)mode : 0u;

        using var outFs = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        outFs.Write("UnityFS\0"u8);
        WriteUInt32BE(outFs, 7u);
        outFs.Write("5.x.x\0"u8);
        outFs.Write("2022.3.20f1\0"u8);
        long sizePos = outFs.Position;
        WriteInt64BE(outFs, 0L);
        WriteUInt32BE(outFs, checked((uint)encodedInfo.Length));
        WriteUInt32BE(outFs, checked((uint)rawInfo.Length));
        uint flags = (infoCodec & 0x3Fu)
            | (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined
            | (uint)ArchiveFlags.BlockInfoNeedPaddingAtStart;
        WriteUInt32BE(outFs, flags);
        PadTo16(outFs);
        outFs.Write(encodedInfo, 0, encodedInfo.Length);
        PadTo16(outFs);
        blocksData.Position = 0;
        blocksData.CopyTo(outFs);
        long totalLen = outFs.Length;
        outFs.Position = sizePos;
        WriteInt64BE(outFs, totalLen);
    }

    private static byte[] EncodeBlock(ReadOnlySpan<byte> source, UnityFsCompressionMode mode)
    {
        if ((int)mode is CustomOodleCodecId or CustomGatedCodecId)
        {
            byte key = (byte)(0x5A ^ ((int)mode * 13));
            byte[] encoded = new byte[source.Length];
            for (int i = 0; i < source.Length; i++)
            {
                encoded[i] = (byte)(source[i] ^ key);
            }
            return encoded;
        }

        switch (mode)
        {
            case UnityFsCompressionMode.None:
                return source.ToArray();
            case UnityFsCompressionMode.Lz4:
            case UnityFsCompressionMode.Lz4HC:
            {
                var level = mode == UnityFsCompressionMode.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
                byte[] dst = new byte[LZ4Codec.MaximumOutputSize(source.Length)];
                int written = LZ4Codec.Encode(source, dst, level);
                if (written <= 0)
                {
                    throw new InvalidDataException($"LZ4 encode failed for {mode}.");
                }
                return dst[..written];
            }
            case UnityFsCompressionMode.Zstd:
            {
                byte[] dst = new byte[checked((int)ZstandardEncoder.GetMaxCompressedLength(source.Length))];
                if (!ZstandardEncoder.TryCompress(source, dst, out int written, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2) || written <= 0)
                {
                    throw new InvalidDataException("Zstd encode failed.");
                }
                return dst[..written];
            }
            case UnityFsCompressionMode.Lzma:
            {
                using var src = new MemoryStream(source.ToArray(), writable: false);
                using var dst = new MemoryStream();
                SevenZipHelper.StreamCompress(src, dst, source.Length, dictionarySize: 1 << 16);
                return dst.ToArray();
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        }
    }

    private static int DecodeXorCodec(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId)
    {
        if (compressed.Length != destination.Length)
        {
            throw new InvalidDataException($"Unexpected encoded length {compressed.Length} for {destination.Length}.");
        }

        byte key = (byte)(0x5A ^ (codecId * 13));
        for (int i = 0; i < compressed.Length; i++)
        {
            destination[i] = (byte)(compressed[i] ^ key);
        }
        return compressed.Length;
    }

    private static void WriteLegacyBundle(string outputPath, string signature, (string Name, byte[] Data)[] entries)
    {
        using var dirTable = new MemoryStream();
        WriteInt32BE(dirTable, entries.Length);
        var names = entries.Select(e => Encoding.UTF8.GetBytes(e.Name)).ToArray();
        int dataStart = 4;
        foreach (var n in names)
        {
            dataStart += n.Length + 1 + 8;
        }

        uint offsetCursor = checked((uint)dataStart);
        for (int i = 0; i < entries.Length; i++)
        {
            dirTable.Write(names[i]);
            dirTable.WriteByte(0);
            WriteUInt32BE(dirTable, offsetCursor);
            WriteUInt32BE(dirTable, checked((uint)entries[i].Data.Length));
            offsetCursor = checked(offsetCursor + (uint)entries[i].Data.Length);
        }

        using var rawPayload = new MemoryStream();
        dirTable.Position = 0;
        dirTable.CopyTo(rawPayload);
        foreach (var (_, data) in entries)
        {
            rawPayload.Write(data);
        }
        byte[] rawBytes = rawPayload.ToArray();

        byte[] storedPayload;
        if (signature == "UnityWeb")
        {
            using var rawIn = new MemoryStream(rawBytes, writable: false);
            using var compressed = new MemoryStream();
            SevenZipHelper.StreamCompressAlone(rawIn, compressed, rawBytes.Length, dictionarySize: 1 << 16);
            storedPayload = compressed.ToArray();
        }
        else
        {
            storedPayload = rawBytes;
        }

        using var header = new MemoryStream();
        header.Write(Encoding.ASCII.GetBytes(signature));
        header.WriteByte(0);
        WriteUInt32BE(header, 3u);
        header.Write("5.x.x\0"u8);
        header.Write("5.3.4f1\0"u8);
        WriteUInt32BE(header, checked((uint)storedPayload.Length));
        long headerSizePos = header.Position;
        WriteUInt32BE(header, 0u);
        WriteUInt32BE(header, 1u);
        WriteInt32BE(header, 1);
        WriteUInt32BE(header, checked((uint)storedPayload.Length));
        WriteUInt32BE(header, checked((uint)rawBytes.Length));
        long completeSizePos = header.Position;
        WriteUInt32BE(header, 0u);
        WriteUInt32BE(header, checked((uint)dirTable.Length));

        uint headerSize = checked((uint)header.Length);
        uint completeSize = checked(headerSize + (uint)storedPayload.Length);
        header.Position = headerSizePos;
        WriteUInt32BE(header, headerSize);
        header.Position = completeSizePos;
        WriteUInt32BE(header, completeSize);

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
        header.Position = 0;
        header.CopyTo(fs);
        fs.Write(storedPayload);
    }

    private static byte[] BuildWebFile((string Path, byte[] Data)[] entries)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write("UnityWebData1.0\0"u8);

        var nameBytes = entries.Select(e => Encoding.UTF8.GetBytes(e.Path)).ToArray();
        int headLength = checked((int)ms.Position + sizeof(int));
        foreach (var n in nameBytes)
        {
            headLength = checked(headLength + 12 + n.Length);
        }

        writer.Write(headLength);
        int dataCursor = headLength;
        for (int i = 0; i < entries.Length; i++)
        {
            writer.Write(dataCursor);
            writer.Write(entries[i].Data.Length);
            writer.Write(nameBytes[i].Length);
            writer.Write(nameBytes[i]);
            dataCursor = checked(dataCursor + entries[i].Data.Length);
        }

        foreach (var (_, data) in entries)
        {
            writer.Write(data);
        }

        return ms.ToArray();
    }

    private static byte[] BuildMultiBlockSerializedFile(string name, int textLength, char fillChar)
    {
        string text = new(fillChar, textLength);
        return FormatsAndCliTests.BuildSerializedFileWithObjects(
            "2021.3.16f1",
            [(10L, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary(name, text), true)]);
    }

    private static byte[] CompressGZipOrBrotli(byte[] input, bool isBrotli)
    {
        using var output = new MemoryStream();
        using (Stream codec = isBrotli
            ? new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true)
            : new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            codec.Write(input);
        }
        return output.ToArray();
    }

    private static void WriteZipEntry(ZipArchive archive, string entryPath, ReadOnlySpan<byte> payload, CompressionLevel level)
    {
        var entry = archive.CreateEntry(entryPath, level);
        using var entryStream = entry.Open();
        entryStream.Write(payload);
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        stream.Position = 0;
        byte[] buffer = new byte[checked((int)stream.Length)];
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static void FillDeterministicPattern(Span<byte> destination, int seed)
    {
        byte s0 = (byte)(seed & 0xFF);
        byte s1 = (byte)((seed * 37 + 11) & 0xFF);
        for (int i = 0; i < destination.Length; i++)
        {
            int lane = i & 63;
            destination[i] = lane < 48
                ? (byte)((lane * 3 + s0) & 0xFF)
                : (byte)(((i >> 6) + s1 + lane) & 0xFF);
        }
    }

    private static void AssertCanOpenExclusivelyAndDelete(string path)
    {
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }
        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    private static void WriteInt32BE(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt32BE(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt16BE(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteInt64BE(Stream s, long v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, v);
        s.Write(b);
    }

    private static void PadTo16(Stream s)
    {
        long rem = s.Position & 15;
        if (rem == 0)
        {
            return;
        }
        int pad = (int)(16 - rem);
        Span<byte> zeros = stackalloc byte[16];
        s.Write(zeros[..pad]);
    }

    private delegate byte[] BlockCompressor(ReadOnlySpan<byte> source);

    private static void WriteCustomOodleUnityFsBundle(
        string outputPath,
        byte[] payload,
        int blockSize,
        string entryName,
        BlockCompressor compressBlock)
    {
        var blocks = new List<(uint Uncompressed, uint Compressed, ushort Flags)>();
        using var blocksData = new MemoryStream();
        for (int offset = 0; offset < payload.Length; offset += blockSize)
        {
            int len = Math.Min(blockSize, payload.Length - offset);
            byte[] encoded = compressBlock(payload.AsSpan(offset, len));
            blocksData.Write(encoded, 0, encoded.Length);
            blocks.Add(((uint)len, checked((uint)encoded.Length), CustomOodleCodecId));
        }

        using var infoMs = new MemoryStream();
        infoMs.Write(new byte[16]);
        WriteInt32BE(infoMs, blocks.Count);
        foreach (var (u, c, f) in blocks)
        {
            WriteUInt32BE(infoMs, u);
            WriteUInt32BE(infoMs, c);
            WriteUInt16BE(infoMs, f);
        }
        WriteInt32BE(infoMs, 1);
        WriteInt64BE(infoMs, 0L);
        WriteInt64BE(infoMs, payload.Length);
        WriteUInt32BE(infoMs, 4u);
        infoMs.Write(Encoding.UTF8.GetBytes(entryName));
        infoMs.WriteByte(0);

        byte[] rawInfo = infoMs.ToArray();
        byte[] encodedInfo = compressBlock(rawInfo);

        using var outFs = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        outFs.Write("UnityFS\0"u8);
        WriteUInt32BE(outFs, 7u);
        outFs.Write("5.x.x\0"u8);
        outFs.Write("2022.3.20f1\0"u8);
        long sizePos = outFs.Position;
        WriteInt64BE(outFs, 0L);
        WriteUInt32BE(outFs, checked((uint)encodedInfo.Length));
        WriteUInt32BE(outFs, checked((uint)rawInfo.Length));
        uint flags = (CustomOodleCodecId & 0x3Fu)
            | (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined
            | (uint)ArchiveFlags.BlockInfoNeedPaddingAtStart;
        WriteUInt32BE(outFs, flags);
        PadTo16(outFs);
        outFs.Write(encodedInfo, 0, encodedInfo.Length);
        PadTo16(outFs);
        blocksData.Position = 0;
        blocksData.CopyTo(outFs);
        long totalLen = outFs.Length;
        outFs.Position = sizePos;
        WriteInt64BE(outFs, totalLen);
    }

    private sealed class NativeOodleCompressor : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint OodleLZCompressDelegate(
            int compressor,
            IntPtr rawBuf,
            nint rawLen,
            IntPtr compBuf,
            int level,
            IntPtr pOptions,
            IntPtr dictionaryBase,
            IntPtr lrm,
            IntPtr scratchMem,
            nint scratchSize);

        private IntPtr _libraryHandle;
        private readonly OodleLZCompressDelegate _compress;

        private NativeOodleCompressor(IntPtr libraryHandle, OodleLZCompressDelegate compress)
        {
            _libraryHandle = libraryHandle;
            _compress = compress;
        }

        public static NativeOodleCompressor Load(string libraryPath)
        {
            IntPtr handle = NativeLibrary.Load(libraryPath);
            try
            {
                IntPtr export = NativeLibrary.GetExport(handle, "OodleLZ_Compress");
                var compress = Marshal.GetDelegateForFunctionPointer<OodleLZCompressDelegate>(export);
                return new NativeOodleCompressor(handle, compress);
            }
            catch
            {
                NativeLibrary.Free(handle);
                throw;
            }
        }

        public bool TryCompress(int compressorId, ReadOnlySpan<byte> source, int level, out byte[] encoded)
        {
            byte[] srcArray = source.ToArray();
            int maxOut = srcArray.Length + 274 * ((srcArray.Length + 0x3FFFF) / 0x40000) + 65536;
            byte[] outArray = new byte[maxOut];
            var srcPin = GCHandle.Alloc(srcArray, GCHandleType.Pinned);
            var outPin = GCHandle.Alloc(outArray, GCHandleType.Pinned);
            try
            {
                nint written = _compress(
                    compressorId,
                    srcPin.AddrOfPinnedObject(),
                    srcArray.Length,
                    outPin.AddrOfPinnedObject(),
                    level,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    0);
                if (written <= 0 || written > outArray.Length)
                {
                    encoded = Array.Empty<byte>();
                    return false;
                }

                encoded = outArray.AsSpan(0, checked((int)written)).ToArray();
                return true;
            }
            finally
            {
                outPin.Free();
                srcPin.Free();
            }
        }

        public byte[] Compress(int compressorId, ReadOnlySpan<byte> source, int level)
        {
            if (!TryCompress(compressorId, source, level, out byte[] encoded))
            {
                throw new IOException($"OodleLZ_Compress failed for compressor {compressorId}.");
            }

            return encoded;
        }

        public void Dispose()
        {
            IntPtr handle = Interlocked.Exchange(ref _libraryHandle, IntPtr.Zero);
            if (handle != IntPtr.Zero)
            {
                NativeLibrary.Free(handle);
            }
        }
    }

    private sealed class ControlledCodecProvider : IBlockCompressionProvider
    {
        private readonly int _codecId;
        private readonly Func<ReadOnlySpan<byte>, Span<byte>, int, int> _decode;
        private int _callCount;

        public ControlledCodecProvider(int codecId, Func<ReadOnlySpan<byte>, Span<byte>, int, int> decode)
        {
            _codecId = codecId;
            _decode = decode;
        }

        public string Name => "ControlledTestCodec";
        public bool IsAvailable => true;
        public string? UnavailableDiagnostic => null;
        public int CallCount => Volatile.Read(ref _callCount);

        public bool CanHandle(int codecId, ReadOnlySpan<byte> compressedHeader) => codecId == _codecId;

        public int Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId)
        {
            Interlocked.Increment(ref _callCount);
            return _decode(compressed, destination, codecId);
        }
    }

    private sealed class TempScope : IDisposable
    {
        public string Root { get; }

        public TempScope(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
