#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Editing;

namespace AssetStudio.Tests;

public sealed partial class PerformanceBaselineProfilingTests
{
    private static void MeasureBundleDecompressionBenchmarks(
        ComprehensivePerformanceBaselineReport report,
        string workRoot,
        BaselineRunConfig config)
    {
        const int blockSize = 128 * 1024;
        int mainPayloadBytes = config.IsFull ? 16 * 1024 * 1024 : 4 * 1024 * 1024;
        int blockCount = mainPayloadBytes / blockSize;
        int targetBlock = blockCount / 2;
        int singleReadOffset = targetBlock * blockSize + 1024;
        const int singleReadLength = 4096;

        string benchDir = Path.Combine(workRoot, "bundle_decomp_bench");
        Directory.CreateDirectory(benchDir);

        string lz4Path = Path.Combine(benchDir, "main_lz4.bundle");
        string zstdPath = Path.Combine(benchDir, "main_zstd.bundle");
        string lzmaPath = Path.Combine(benchDir, "main_lzma.bundle");
        string cacheDir = Path.Combine(benchDir, "decomp_cache");
        string sceneDir = Path.Combine(benchDir, "scene_streaming");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(sceneDir);

        long savedGlobalMaxBytes = UnityFsBlockStream.GlobalMaxCachedBytes;

        try
        {
            int lzmaPayloadBytes = config.IsFull ? 8 * 1024 * 1024 : 1 * 1024 * 1024;
            string lz4ExpectedSha = WriteSyntheticMultiBlockUnityFs(lz4Path, mainPayloadBytes, blockSize, UnityFsCompressionMode.Lz4, "CAB-bench-lz4");
            string zstdExpectedSha = WriteSyntheticMultiBlockUnityFs(zstdPath, mainPayloadBytes, blockSize, UnityFsCompressionMode.Zstd, "CAB-bench-zstd");
            string lzmaExpectedSha = WriteSyntheticMultiBlockUnityFs(lzmaPath, lzmaPayloadBytes, blockSize, UnityFsCompressionMode.Lzma, "CAB-bench-lzma");

            byte[] expectedSingleSlice = new byte[singleReadLength];
            using (var fr = new FileReader(lz4Path))
            using (var refBundle = new BundleFile(fr, null, allowParallelDecompression: true, lazyBlockDecompression: false))
            {
                var refStream = refBundle.fileList[0].stream;
                refStream.Position = singleReadOffset;
                refStream.ReadExactly(expectedSingleSlice);
            }

            UnityFsBlockStream.TrimGlobalCache(0);

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "bundle_single_object_read",
                category: "BundleDecompression",
                operation: "Single small object read inside multi-block UnityFS LZ4",
                codecOrFormat: "LZ4",
                mode: "LazyOnDemand",
                payloadBytes: singleReadLength,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    using var fr = new FileReader(lz4Path);
                    using var bundle = new BundleFile(fr, null, allowParallelDecompression: false, lazyBlockDecompression: true);
                    var lazyStream = bundle.BlocksStream as UnityFsBlockStream;
                    var entry = bundle.fileList[0].stream;
                    byte[] actual = new byte[singleReadLength];
                    entry.Position = singleReadOffset;
                    entry.ReadExactly(actual);
                    long reads = lazyStream?.DecompressedBlockReadCount ?? -1;
                    bool ok = bundle.UsedLazyBlockDecompression
                        && lazyStream != null
                        && reads <= 2
                        && actual.AsSpan().SequenceEqual(expectedSingleSlice);
                    return (ok, $"lazy={bundle.UsedLazyBlockDecompression}, blockReads={reads}, blocks={blockCount}");
                }));

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "bundle_adjacent_objects_read",
                category: "BundleDecompression",
                operation: "Sequential read of adjacent blocks with adaptive prefetch",
                codecOrFormat: "LZ4",
                mode: "AdaptivePrefetch",
                payloadBytes: mainPayloadBytes,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    UnityFsBlockStream.TrimGlobalCache(0);
                    using var fr = new FileReader(lz4Path);
                    using var bundle = new BundleFile(fr, null, allowParallelDecompression: false, lazyBlockDecompression: true);
                    var lazyStream = bundle.BlocksStream as UnityFsBlockStream;
                    var entry = bundle.fileList[0].stream;
                    byte[] buf = new byte[blockSize];
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    for (int b = 0; b < blockCount; b++)
                    {
                        entry.Position = (long)b * blockSize;
                        entry.ReadExactly(buf);
                        hasher.AppendData(buf);
                    }
                    string sha = Convert.ToHexStringLower(hasher.GetHashAndReset());
                    long prefetchScheduled = lazyStream?.PrefetchScheduledCount ?? 0;
                    long prefetchHits = lazyStream?.PrefetchHitCount ?? 0;
                    bool ok = lazyStream != null && sha == lz4ExpectedSha && prefetchScheduled > 0;
                    return (ok, $"prefetchScheduled={prefetchScheduled}, prefetchHits={prefetchHits}, blocks={blockCount}");
                }));

            int[] randomOrder = BuildNonContiguousBlockOrder(blockCount);
            byte[][] expectedRandomBlocks = new byte[blockCount][];
            using (var fr = new FileReader(lz4Path))
            using (var refBundle = new BundleFile(fr, null, allowParallelDecompression: true, lazyBlockDecompression: false))
            {
                var refStream = refBundle.fileList[0].stream;
                for (int b = 0; b < blockCount; b++)
                {
                    expectedRandomBlocks[b] = new byte[blockSize];
                    refStream.Position = (long)b * blockSize;
                    refStream.ReadExactly(expectedRandomBlocks[b]);
                }
            }

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "bundle_random_block_read",
                category: "BundleDecompression",
                operation: "Random non-contiguous block reads",
                codecOrFormat: "LZ4",
                mode: "RandomAccessNoPrefetch",
                payloadBytes: mainPayloadBytes,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    UnityFsBlockStream.TrimGlobalCache(0);
                    using var fr = new FileReader(lz4Path);
                    using var bundle = new BundleFile(fr, null, allowParallelDecompression: false, lazyBlockDecompression: true);
                    var lazyStream = bundle.BlocksStream as UnityFsBlockStream;
                    var entry = bundle.fileList[0].stream;
                    byte[] buf = new byte[blockSize];
                    bool bytesOk = true;
                    foreach (int b in randomOrder)
                    {
                        entry.Position = (long)b * blockSize;
                        entry.ReadExactly(buf);
                        if (!buf.AsSpan().SequenceEqual(expectedRandomBlocks[b]))
                        {
                            bytesOk = false;
                            break;
                        }
                    }
                    long prefetchScheduled = lazyStream?.PrefetchScheduledCount ?? -1;
                    bool ok = lazyStream != null && bytesOk && prefetchScheduled == 0;
                    return (ok, $"prefetchScheduled={prefetchScheduled}, blockReads={lazyStream?.DecompressedBlockReadCount ?? -1}");
                }));

            var fullReadSpecs = new (string Id, string Codec, string Path, long Bytes, string ExpectedSha)[]
            {
                ("bundle_full_read_lz4", "LZ4", lz4Path, mainPayloadBytes, lz4ExpectedSha),
                ("bundle_full_read_zstd", "Zstd", zstdPath, mainPayloadBytes, zstdExpectedSha),
                ("bundle_full_read_lzma", "LZMA", lzmaPath, lzmaPayloadBytes, lzmaExpectedSha)
            };

            foreach (var spec in fullReadSpecs)
            {
                report.Throughputs.Add(MeasureThroughput(
                    benchmarkId: spec.Id,
                    category: "BundleDecompression",
                    operation: "Full sequential multi-block bundle read",
                    codecOrFormat: spec.Codec,
                    mode: "FullLazyRead",
                    payloadBytes: spec.Bytes,
                    pixelCount: null,
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    run: () =>
                    {
                        UnityFsBlockStream.TrimGlobalCache(0);
                        using var fr = new FileReader(spec.Path);
                        using var bundle = new BundleFile(fr, null, allowParallelDecompression: false, lazyBlockDecompression: true);
                        string sha = ComputeSha256Hex(bundle.fileList[0].stream);
                        return (sha == spec.ExpectedSha && bundle.UsedLazyBlockDecompression, $"lazy={bundle.UsedLazyBlockDecompression}, blocks={bundle.StorageBlocks.Count}");
                    }));
            }

            const int oodleCodecId = 6;
            const int oodleKrakenCompressor = 8;
            if (!BundleDecompressionOptimizationTests.RequireNativeOodle)
            {
                if (OodleBlockCompressionProvider.TryProbeNativeLibrary(out var path, out var diagnostic)
                    || path != null || string.IsNullOrWhiteSpace(diagnostic))
                    throw new InvalidOperationException("Expected the native Oodle library to be unavailable.");

                // Only the Kraken header is needed. The bundle reader must reject the codec
                // before decompressing the directory or touching the data blocks.
                string rejectedPath = Path.Combine(benchDir, "unavailable_kraken.bundle");
                WriteSyntheticCustomCodecUnityFs(rejectedPath, blockSize, blockSize,
                    oodleCodecId, "CAB-unavailable-kraken", static _ => [0x8C, 0x06]);
                foreach (bool lazy in new[] { true, false })
                {
                    string mode = lazy ? "lazy" : "eager";
                    report.Scenarios.Add(MeasureScenario(
                        $"bundle_oodle_rejection_{mode}", "BundleDecompression",
                        "Reject unavailable Oodle Kraken", "UnityFS with Kraken directory",
                        mode, "ExpectedRejection", "Uncached", "Oodle unavailable",
                        config.Warmup, config.Iterations, _ =>
                        {
                            using var reader = new FileReader(rejectedPath);
                            try
                            {
                                using var bundle = new BundleFile(reader, null,
                                    allowParallelDecompression: !lazy, lazyBlockDecompression: lazy);
                                return (false, "Unexpectedly accepted an unavailable codec.", null);
                            }
                            catch (BlockCompressionUnavailableException error)
                            {
                                return (error.CodecName == "Oodle" && error.CodecId == oodleCodecId
                                    && error.DiagnosticDetail == diagnostic, error.Message, null);
                            }
                        }));
                }
            }
            else if (!OodleBlockCompressionProvider.TryProbeNativeLibrary(out string? oodleLibPath, out string? oodleDiag)
                || string.IsNullOrWhiteSpace(oodleLibPath))
            {
                string failNote = oodleDiag ?? "Native Oodle library was not found.";
                report.Throughputs.Add(new ThroughputBaselineRecord
                {
                    BenchmarkId = "bundle_oodle_kraken_native",
                    Category = "BundleDecompression",
                    Operation = "Full sequential multi-block bundle read (native Oodle Kraken)",
                    CodecOrFormat = "Oodle-Kraken",
                    Mode = "FullLazyRead",
                    PayloadBytes = mainPayloadBytes,
                    IntegrityPassed = false,
                    Notes = failNote
                });
                report.Throughputs.Add(new ThroughputBaselineRecord
                {
                    BenchmarkId = "bundle_oodle_kraken_native_eager",
                    Category = "BundleDecompression",
                    Operation = "Full multi-block bundle read (native Oodle Kraken eager parallel)",
                    CodecOrFormat = "Oodle-Kraken",
                    Mode = "EagerParallel",
                    PayloadBytes = mainPayloadBytes,
                    IntegrityPassed = false,
                    Notes = failNote
                });
            }
            else
            {
                using var oodleCompressor = NativeOodleCompressor.Load(oodleLibPath);
                string oodlePath = Path.Combine(benchDir, "main_oodle_kraken.bundle");
                string oodleExpectedSha = WriteSyntheticCustomCodecUnityFs(
                    oodlePath,
                    mainPayloadBytes,
                    blockSize,
                    oodleCodecId,
                    "CAB-bench-oodle-kraken",
                    raw => oodleCompressor.Compress(oodleKrakenCompressor, raw, level: 4));

                report.Throughputs.Add(MeasureThroughput(
                    benchmarkId: "bundle_oodle_kraken_native",
                    category: "BundleDecompression",
                    operation: "Full sequential multi-block bundle read (native Oodle Kraken)",
                    codecOrFormat: "Oodle-Kraken",
                    mode: "FullLazyRead",
                    payloadBytes: mainPayloadBytes,
                    pixelCount: null,
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    run: () =>
                    {
                        UnityFsBlockStream.TrimGlobalCache(0);
                        using var fr = new FileReader(oodlePath);
                        using var bundle = new BundleFile(fr, null, allowParallelDecompression: false, lazyBlockDecompression: true);
                        string sha = ComputeSha256Hex(bundle.fileList[0].stream);
                        bool ok = sha == oodleExpectedSha
                            && bundle.UsedLazyBlockDecompression
                            && bundle.BlocksStream is RegisteredCodecBlockStream;
                        return (ok, $"lazy={bundle.UsedLazyBlockDecompression}, blocks={bundle.StorageBlocks.Count}, lib={Path.GetFileName(oodleLibPath)}");
                    }));

                report.Throughputs.Add(MeasureThroughput(
                    benchmarkId: "bundle_oodle_kraken_native_eager",
                    category: "BundleDecompression",
                    operation: "Full multi-block bundle read (native Oodle Kraken eager parallel)",
                    codecOrFormat: "Oodle-Kraken",
                    mode: "EagerParallel",
                    payloadBytes: mainPayloadBytes,
                    pixelCount: null,
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    run: () =>
                    {
                        using var fr = new FileReader(oodlePath);
                        using var bundle = new BundleFile(fr, null, allowParallelDecompression: true, lazyBlockDecompression: false);
                        string sha = ComputeSha256Hex(bundle.fileList[0].stream);
                        bool ok = sha == oodleExpectedSha
                            && !bundle.UsedLazyBlockDecompression
                            && bundle.UsedParallelDecompression;
                        return (ok, $"parallel={bundle.UsedParallelDecompression}, blocks={bundle.DecompressedBlockCount}, lib={Path.GetFileName(oodleLibPath)}");
                    }));
            }

            const int concurrentThreads = 8;
            byte[] coalesceExpected = expectedRandomBlocks[targetBlock];
            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "bundle_concurrent_same_block_coalesce",
                category: "BundleDecompression",
                operation: "Concurrent same-block single-flight coalescing",
                codecOrFormat: "LZ4",
                mode: "SingleFlightCoalesce",
                payloadBytes: (long)concurrentThreads * blockSize,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    UnityFsBlockStream.TrimGlobalCache(0);
                    using var fr = new FileReader(lz4Path);
                    using var bundle = new BundleFile(fr, null, allowParallelDecompression: false, lazyBlockDecompression: true);
                    var lazyStream = bundle.BlocksStream as UnityFsBlockStream;
                    if (lazyStream == null)
                    {
                        return (false, "Expected UnityFsBlockStream.");
                    }

                    int targetOffset = targetBlock * blockSize;
                    int allMatch = 1;
                    using var barrier = new Barrier(concurrentThreads);
                    var tasks = Enumerable.Range(0, concurrentThreads).Select(_ => Task.Run(() =>
                    {
                        byte[] buf = new byte[blockSize];
                        barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                        int read = lazyStream.ReadAt(targetOffset, buf);
                        if (read != blockSize || !buf.AsSpan().SequenceEqual(coalesceExpected))
                        {
                            Volatile.Write(ref allMatch, 0);
                        }
                    })).ToArray();
                    Task.WaitAll(tasks);

                    long reads = lazyStream.DecompressedBlockReadCount;
                    long coalesced = lazyStream.CoalescedRequestCount;
                    long hits = lazyStream.CacheHitCount;
                    bool ok = Volatile.Read(ref allMatch) == 1 && reads < concurrentThreads;
                    return (ok, $"threads={concurrentThreads}, blockReads={reads}, coalesced={coalesced}, cacheHits={hits}");
                }));

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "bundle_concurrent_multi_block",
                category: "BundleDecompression",
                operation: "Concurrent distinct-block parallel reads",
                codecOrFormat: "LZ4",
                mode: "ParallelDistinctBlocks",
                payloadBytes: (long)concurrentThreads * blockSize,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    UnityFsBlockStream.TrimGlobalCache(0);
                    using var fr = new FileReader(lz4Path);
                    using var bundle = new BundleFile(fr, null, allowParallelDecompression: false, lazyBlockDecompression: true);
                    var lazyStream = bundle.BlocksStream as UnityFsBlockStream;
                    if (lazyStream == null)
                    {
                        return (false, "Expected UnityFsBlockStream.");
                    }

                    int allMatch = 1;
                    using var barrier = new Barrier(concurrentThreads);
                    var tasks = Enumerable.Range(0, concurrentThreads).Select(idx => Task.Run(() =>
                    {
                        int chosenBlock = (idx * 2) % blockCount;
                        long offset = (long)chosenBlock * blockSize;
                        using var sub = new SubStream(lazyStream, offset, blockSize, syncRoot: null, leaveOpen: true);
                        byte[] buf = new byte[blockSize];
                        barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                        sub.ReadExactly(buf);
                        if (!buf.AsSpan().SequenceEqual(expectedRandomBlocks[chosenBlock]))
                        {
                            Volatile.Write(ref allMatch, 0);
                        }
                    })).ToArray();
                    Task.WaitAll(tasks);

                    bool ok = Volatile.Read(ref allMatch) == 1 && lazyStream.DecompressedBlockReadCount >= concurrentThreads;
                    return (ok, $"threads={concurrentThreads}, blockReads={lazyStream.DecompressedBlockReadCount}");
                }));

            var decompCache = new DecompressedBundleCache(cacheDir, maxTotalBytes: 256L * 1024 * 1024);
            using (var warmFr = new FileReader(lz4Path))
            using (var warmBundle = new BundleFile(warmFr, decompCache, allowParallelDecompression: true, lazyBlockDecompression: false))
            {
                _ = ComputeSha256Hex(warmBundle.fileList[0].stream);
            }

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "bundle_reopen_cached",
                category: "BundleDecompression",
                operation: "Warm reopen via DecompressedBundleCache",
                codecOrFormat: "LZ4",
                mode: "PersistentCacheHit",
                payloadBytes: mainPayloadBytes,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    using var fr = new FileReader(lz4Path);
                    using var bundle = new BundleFile(fr, decompCache, allowParallelDecompression: true, lazyBlockDecompression: false);
                    string sha = ComputeSha256Hex(bundle.fileList[0].stream);
                    bool ok = bundle.LoadedFromDecompressionCache && sha == lz4ExpectedSha;
                    return (ok, $"fromCache={bundle.LoadedFromDecompressionCache}, hits={decompCache.CacheHits}, misses={decompCache.CacheMisses}");
                }));

            int sceneBundleCount = config.IsFull ? 6 : 3;
            int sceneAssetBytes = config.IsFull ? 512 * 1024 : 192 * 1024;
            int sharedResSBytes = config.IsFull ? 4 * 1024 * 1024 : 1 * 1024 * 1024;
            byte[] sharedResS = new byte[sharedResSBytes];
            FillCompressibleDeterministicBlock(sharedResS, seed: 53);
            string sharedResSPath = Path.Combine(sceneDir, "shared_scene.resS");
            File.WriteAllBytes(sharedResSPath, sharedResS);
            string sharedResSSha = Convert.ToHexStringLower(SHA256.HashData(sharedResS));

            var scenePaths = new string[sceneBundleCount];
            long sceneTotalPayload = sharedResSBytes;
            for (int i = 0; i < sceneBundleCount; i++)
            {
                byte[] sfBytes = FormatsAndCliTests.BuildSerializedFileWithObjects(
                    "2021.3.16f1",
                    [(100L + i, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary($"scene_{i:D2}", new string((char)('A' + (i % 26)), sceneAssetBytes)), true)]);
                string bPath = Path.Combine(sceneDir, $"scene_{i:D2}.bundle");
                WriteSyntheticUnityFsFromBytes(bPath, sfBytes, blockSize, UnityFsCompressionMode.Lz4, $"CAB-scene-{i:D2}");
                scenePaths[i] = bPath;
                sceneTotalPayload += sfBytes.Length;
            }

            string sceneCacheDir = Path.Combine(benchDir, "scene_cache");
            var sceneCache = new DecompressedBundleCache(sceneCacheDir, maxTotalBytes: 256L * 1024 * 1024);
            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "bundle_scene_streaming",
                category: "BundleDecompression",
                operation: $"Multi-bundle scene streaming ({sceneBundleCount} bundles + shared .resS)",
                codecOrFormat: "LZ4",
                mode: "SharedExternalResS",
                payloadBytes: sceneTotalPayload,
                pixelCount: null,
                warmup: 0,
                iterations: config.IsFull ? 2 : 1,
                run: () =>
                {
                    using var manager = new AssetsManager { DecompressionCache = sceneCache };
                    manager.LoadFiles(scenePaths);
                    var files = manager.SnapshotAssetsFiles().OrderBy(f => f.fileName, StringComparer.Ordinal).ToArray();
                    if (files.Length != sceneBundleCount)
                    {
                        return (false, $"Expected {sceneBundleCount} serialized files, loaded {files.Length}.");
                    }

                    bool resOk = true;
                    for (int i = 0; i < files.Length; i++)
                    {
                        using var pooled = new ResourceReader("shared_scene.resS", files[i], 0, sharedResSBytes).GetDataPooled();
                        string actualSha = Convert.ToHexStringLower(SHA256.HashData(pooled.Array.AsSpan(0, pooled.Length)));
                        if (actualSha != sharedResSSha)
                        {
                            resOk = false;
                            break;
                        }
                    }

                    bool sharedRegistered = manager.resourceFileReaders.ContainsKey("shared_scene.resS");
                    return (resOk && sharedRegistered && sceneCache.CacheMisses == sceneBundleCount, $"files={files.Length}, sharedRegistered={sharedRegistered}, cacheMisses={sceneCache.CacheMisses}, cacheHits={sceneCache.CacheHits}");
                }));

            const long pressureCacheLimit = 512L * 1024;
            int pressurePayloadBytes = config.IsFull ? 8 * 1024 * 1024 : 2 * 1024 * 1024;
            string pressurePath = Path.Combine(benchDir, "pressure_lz4.bundle");
            string pressureExpectedSha = WriteSyntheticMultiBlockUnityFs(pressurePath, pressurePayloadBytes, blockSize, UnityFsCompressionMode.Lz4, "CAB-pressure");

            report.Throughputs.Add(MeasureThroughput(
                benchmarkId: "bundle_low_memory_pressure",
                category: "BundleDecompression",
                operation: "Lazy decompression under constrained MemoryBudgetTracker / PreferDiskSpill",
                codecOrFormat: "LZ4",
                mode: "LowMemoryPressure",
                payloadBytes: pressurePayloadBytes,
                pixelCount: null,
                warmup: config.Warmup,
                iterations: config.Iterations,
                run: () =>
                {
                    UnityFsBlockStream.GlobalMaxCachedBytes = pressureCacheLimit;
                    UnityFsBlockStream.TrimGlobalCache(0);
                    try
                    {
                        using var budget = new MemoryBudgetTracker(new MemoryBudgetPolicy
                        {
                            MaxDecompressionMemoryBytes = pressureCacheLimit,
                            MaxTotalMemoryBytes = pressureCacheLimit * 2
                        });
                        budget.UpdateAdaptiveLimits(adaptiveMaxTotalBytes: pressureCacheLimit * 2, parallelismScale: 0.5, preferDiskSpill: true);

                        using var fr = new FileReader(pressurePath);
                        using var bundle = new BundleFile(
                            fr,
                            decompressionCache: null,
                            allowParallelDecompression: false,
                            lowMemoryThresholdOverride: null,
                            serializedFilesOnly: false,
                            lazyBlockDecompression: true,
                            limits: null,
                            memoryBudget: budget,
                            readLargeBundlesInPlace: true);

                        var lazyStream = bundle.BlocksStream as UnityFsBlockStream;
                        var entry = bundle.fileList[0].stream;
                        byte[] scratch = new byte[blockSize];
                        long peakGlobalCached = 0;
                        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        entry.Position = 0;
                        int read;
                        while ((read = entry.Read(scratch, 0, scratch.Length)) > 0)
                        {
                            hasher.AppendData(scratch, 0, read);
                            peakGlobalCached = Math.Max(peakGlobalCached, UnityFsBlockStream.GlobalCachedBytes);
                        }

                        string sha = Convert.ToHexStringLower(hasher.GetHashAndReset());
                        long prefetchScheduled = lazyStream?.PrefetchScheduledCount ?? -1;
                        bool ok = bundle.UsedLazyBlockDecompression
                            && lazyStream != null
                            && sha == pressureExpectedSha
                            && prefetchScheduled == 0
                            && peakGlobalCached <= pressureCacheLimit;
                        return (ok, $"peakGlobalCached={peakGlobalCached}, limit={pressureCacheLimit}, prefetchScheduled={prefetchScheduled}");
                    }
                    finally
                    {
                        UnityFsBlockStream.TrimGlobalCache(0);
                        UnityFsBlockStream.GlobalMaxCachedBytes = savedGlobalMaxBytes;
                    }
                }));
        }
        finally
        {
            UnityFsBlockStream.GlobalMaxCachedBytes = savedGlobalMaxBytes;
            UnityFsBlockStream.TrimGlobalCache(0);
            TryDeleteDirectory(benchDir);
        }
    }

    private static int[] BuildNonContiguousBlockOrder(int blockCount)
    {
        var order = new int[blockCount];
        int writeIdx = 0;
        for (int b = 0; b < blockCount; b += 2)
        {
            order[writeIdx++] = b;
        }
        for (int b = 1; b < blockCount; b += 2)
        {
            order[writeIdx++] = b;
        }
        return order;
    }

    private static void WriteSyntheticUnityFsFromBytes(
        string outputPath,
        byte[] payload,
        int blockSize,
        UnityFsCompressionMode mode,
        string entryName)
    {
        var blocks = new System.Collections.Generic.List<(uint Uncompressed, uint Compressed, ushort Flags)>();
        using var blocksStream = new MemoryStream();
        for (int offset = 0; offset < payload.Length; offset += blockSize)
        {
            int len = Math.Min(blockSize, payload.Length - offset);
            byte[] encoded = CompressBlockPayload(payload.AsSpan(offset, len), mode);
            blocksStream.Write(encoded, 0, encoded.Length);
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
        byte[] encodedInfo = compressInfo ? CompressBlockPayload(rawInfo, mode) : rawInfo;
        uint infoCodec = compressInfo ? (uint)mode : 0u;

        using var outFs = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 128 * 1024);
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
        blocksStream.Position = 0;
        blocksStream.CopyTo(outFs, 128 * 1024);
        long totalLen = outFs.Length;
        outFs.Position = sizePos;
        WriteInt64BE(outFs, totalLen);
    }

    private delegate byte[] BlockCompressor(ReadOnlySpan<byte> source);

    private static string WriteSyntheticCustomCodecUnityFs(
        string outputPath,
        int payloadSizeBytes,
        int blockSize,
        int codecId,
        string entryName,
        BlockCompressor compressBlock)
    {
        var blocks = new System.Collections.Generic.List<(uint Uncompressed, uint Compressed, ushort Flags)>();
        string tmpBlocks = outputPath + ".blocks.tmp";
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var rawBlock = new byte[blockSize];

        try
        {
            using (var blkFs = new FileStream(tmpBlocks, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024))
            {
                int remaining = payloadSizeBytes;
                int blockIdx = 0;
                while (remaining > 0)
                {
                    int len = Math.Min(blockSize, remaining);
                    FillCompressibleDeterministicBlock(rawBlock.AsSpan(0, len), blockIdx++);
                    hasher.AppendData(rawBlock, 0, len);

                    byte[] encoded = compressBlock(rawBlock.AsSpan(0, len));
                    blkFs.Write(encoded, 0, encoded.Length);
                    blocks.Add(((uint)len, checked((uint)encoded.Length), checked((ushort)codecId)));
                    remaining -= len;
                }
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
            WriteInt64BE(infoMs, payloadSizeBytes);
            WriteUInt32BE(infoMs, 4u);
            infoMs.Write(Encoding.UTF8.GetBytes(entryName));
            infoMs.WriteByte(0);

            byte[] rawInfo = infoMs.ToArray();
            byte[] encodedInfo = compressBlock(rawInfo);

            using (var outFs = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 128 * 1024))
            {
                outFs.Write("UnityFS\0"u8);
                WriteUInt32BE(outFs, 7u);
                outFs.Write("5.x.x\0"u8);
                outFs.Write("2022.3.20f1\0"u8);
                long sizePos = outFs.Position;
                WriteInt64BE(outFs, 0L);
                WriteUInt32BE(outFs, checked((uint)encodedInfo.Length));
                WriteUInt32BE(outFs, checked((uint)rawInfo.Length));
                uint flags = (uint)(codecId & 0x3F)
                    | (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined
                    | (uint)ArchiveFlags.BlockInfoNeedPaddingAtStart;
                WriteUInt32BE(outFs, flags);
                PadTo16(outFs);
                outFs.Write(encodedInfo, 0, encodedInfo.Length);
                PadTo16(outFs);
                using (var blkRead = new FileStream(tmpBlocks, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024))
                {
                    blkRead.CopyTo(outFs, 128 * 1024);
                }
                long totalLen = outFs.Length;
                outFs.Position = sizePos;
                WriteInt64BE(outFs, totalLen);
            }

            return Convert.ToHexStringLower(hasher.GetHashAndReset());
        }
        finally
        {
            TryDeleteFile(tmpBlocks);
        }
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

        public byte[] Compress(int compressorId, ReadOnlySpan<byte> source, int level)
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
                    throw new IOException($"OodleLZ_Compress failed for compressor {compressorId} (returned {written}).");
                }

                return outArray.AsSpan(0, checked((int)written)).ToArray();
            }
            finally
            {
                outPin.Free();
                srcPin.Free();
            }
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
}
