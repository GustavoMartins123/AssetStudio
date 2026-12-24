#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AssetStudio
{
    public sealed class CachedBundleNode
    {
        public string Path { get; set; } = string.Empty;
        public long Offset { get; set; }
        public long Size { get; set; }
        public uint Flags { get; set; }
    }

    public sealed class DecompressedBundleEntry
    {
        public DecompressedBundleEntry(
            string bundleDirectory,
            string blocksFilePath,
            string manifestFilePath,
            long uncompressedSize,
            bool fromCache,
            IReadOnlyList<CachedBundleNode> nodes)
        {
            BundleDirectory = bundleDirectory;
            BlocksFilePath = blocksFilePath;
            ManifestFilePath = manifestFilePath;
            UncompressedSize = uncompressedSize;
            FromCache = fromCache;
            Nodes = nodes;
        }

        public string BundleDirectory { get; }
        public string BlocksFilePath { get; }
        public string ManifestFilePath { get; }
        public long UncompressedSize { get; }
        public bool FromCache { get; }
        public IReadOnlyList<CachedBundleNode> Nodes { get; }

        public StreamFile[] CreateStreamFiles()
        {
            return DecompressedBundleCache.CreateStreamFiles(BlocksFilePath, UncompressedSize, Nodes);
        }
    }

    public sealed class DecompressedBundleCacheStats
    {
        public DecompressedBundleCacheStats(
            int entryCount,
            long totalBytes,
            long cacheHits,
            long cacheMisses,
            long evictionCount,
            long evictedBytes)
        {
            EntryCount = entryCount;
            TotalBytes = totalBytes;
            CacheHits = cacheHits;
            CacheMisses = cacheMisses;
            EvictionCount = evictionCount;
            EvictedBytes = evictedBytes;
        }

        public int EntryCount { get; }
        public long TotalBytes { get; }
        public long CacheHits { get; }
        public long CacheMisses { get; }
        public long EvictionCount { get; }
        public long EvictedBytes { get; }
    }

    public sealed class DecompressedBundleEvictionResult
    {
        public DecompressedBundleEvictionResult(
            int evictedBundleCount,
            long evictedBytes,
            int failedDeleteCount,
            int remainingBundleCount,
            long remainingBytes)
        {
            EvictedBundleCount = evictedBundleCount;
            EvictedBytes = evictedBytes;
            FailedDeleteCount = failedDeleteCount;
            RemainingBundleCount = remainingBundleCount;
            RemainingBytes = remainingBytes;
        }

        public int EvictedBundleCount { get; }
        public long EvictedBytes { get; }
        public int FailedDeleteCount { get; }
        public int RemainingBundleCount { get; }
        public long RemainingBytes { get; }
    }

    public sealed class DecompressedBundleCache
    {
        public const long DefaultMaxTotalBytes = 4L * 1024 * 1024 * 1024; // 4 GiB
        private const int ManifestVersion = 1;
        private const int StreamingBufferSize = 1024 * 1024; // 1 MiB
        private const int MaxValidatedManifestCacheEntries = 4096;
        private const string BlocksFileName = "blocks.bin";
        private const string ManifestFileName = "manifest.json";
        private const string ReadyMarkerFileName = ".ready";

        private static readonly Lazy<JsonSerializerOptions> ManifestJsonOptionsLazy = new(static () => new JsonSerializerOptions
        {
            WriteIndented = false
        });
        private static JsonSerializerOptions ManifestJsonOptions => ManifestJsonOptionsLazy.Value;

        private static long s_lastUtcTicks;

        private const int LockStripeCount = 64;
        private const long DiskTouchThrottleTicks = 60L * TimeSpan.TicksPerSecond;

        private static readonly StringComparer s_lockKeyComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        private static readonly Lazy<SemaphoreSlim[]> s_lockStripes = new(CreateLockStripes);
        private readonly object _evictionLock = new();
        private readonly object _manifestCacheTrimLock = new();
        private readonly ConcurrentDictionary<string, long> _lastAccessTicks = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, long> _lastDiskTouchTicks = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, ValidatedManifestCacheEntry> _validatedManifestCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CachedEntryState> _entries = new(StringComparer.OrdinalIgnoreCase);
        private bool _indexInitialized;
        private long _trackedTotalBytes;
        private long _diskEnumerations;

        private long _maxTotalBytes;
        private long _cacheHits;
        private long _cacheMisses;
        private long _evictionCount;
        private long _evictedBytes;

        public DecompressedBundleCache(
            string? cacheBaseDirectory = null,
            long maxTotalBytes = DefaultMaxTotalBytes,
            string? gameScopePath = null)
        {
            if (maxTotalBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxTotalBytes), "Max total bytes must be non-negative.");
            }

            CacheBaseDirectory = string.IsNullOrWhiteSpace(cacheBaseDirectory)
                ? GetDefaultCacheBaseDirectory()
                : Path.GetFullPath(cacheBaseDirectory);
            _maxTotalBytes = maxTotalBytes;
            GameScopePath = string.IsNullOrWhiteSpace(gameScopePath) ? null : NormalizePath(gameScopePath);
        }

        public string CacheBaseDirectory { get; }
        public string? GameScopePath { get; }

        public long MaxTotalBytes
        {
            get => Interlocked.Read(ref _maxTotalBytes);
            set
            {
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), "Max total bytes must be non-negative.");
                }

                Interlocked.Exchange(ref _maxTotalBytes, value);
            }
        }

        public long CacheHits => Interlocked.Read(ref _cacheHits);
        public long CacheMisses => Interlocked.Read(ref _cacheMisses);
        public long EvictionCount => Interlocked.Read(ref _evictionCount);
        public long EvictedBytes => Interlocked.Read(ref _evictedBytes);
        public long DiskEnumerationCount => Interlocked.Read(ref _diskEnumerations);

        public static DecompressedBundleCache CreateWithConfiguredBudget(
            string? cacheBaseDirectory = null,
            string? gameScopePath = null)
        {
            long configuredBudget = AssetStudio.Storage.TempStorageRouter.Default.GetCurrentOptions().DecompressedCacheBytes;
            long budget = configuredBudget > 0 ? configuredBudget : DefaultMaxTotalBytes;
            return new DecompressedBundleCache(cacheBaseDirectory, budget, gameScopePath);
        }

        public static string GetDefaultCacheBaseDirectory()
        {
            var primaryRoot = AssetStudio.Storage.TempStorageRouter.Default.GetCurrentOptions().PrimaryCacheRoot;
            if (!string.IsNullOrWhiteSpace(primaryRoot))
            {
                return AssetStudio.Storage.TempStorageRouter.Default.ResolveCacheRoot("DecompressedCache");
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, "AssetStudio", "DecompressedCache");
            }

            return Path.Combine(
                AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false),
                "DecompressedCache");
        }

        public string GetBundleCacheDirectory(string sourceBundlePath, string? gameScopePath = null)
        {
            if (string.IsNullOrWhiteSpace(sourceBundlePath))
            {
                throw new ArgumentException("Source bundle path must not be empty.", nameof(sourceBundlePath));
            }

            var normalizedBundlePath = NormalizePath(sourceBundlePath);
            var sourceInfo = new FileInfo(normalizedBundlePath);
            if (!sourceInfo.Exists)
            {
                throw new FileNotFoundException($"Bundle file not found: {sourceBundlePath}", sourceBundlePath);
            }

            return GetBundleCacheDirectory(
                normalizedBundlePath,
                sourceInfo.Length,
                sourceInfo.LastWriteTimeUtc.Ticks,
                gameScopePath);
        }

        public DecompressedBundleEntry GetOrExtractBlocks(
            string sourceBundlePath,
            long expectedUncompressedSize,
            Action<Stream> writeDecompressedBlocks,
            IReadOnlyList<CachedBundleNode>? directoryNodes = null,
            string? gameScopePath = null,
            string? decryptionFingerprint = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(sourceBundlePath))
            {
                throw new ArgumentException("Source bundle path must not be empty.", nameof(sourceBundlePath));
            }

            if (writeDecompressedBlocks == null)
            {
                throw new ArgumentNullException(nameof(writeDecompressedBlocks));
            }

            cancellationToken.ThrowIfCancellationRequested();

            var normalizedBundlePath = NormalizePath(sourceBundlePath);
            var sourceInfo = new FileInfo(normalizedBundlePath);
            if (!sourceInfo.Exists)
            {
                throw new FileNotFoundException($"Bundle file not found: {sourceBundlePath}", sourceBundlePath);
            }

            var sourceLength = sourceInfo.Length;
            var sourceLastWriteTicks = sourceInfo.LastWriteTimeUtc.Ticks;
            var bundleDir = GetBundleCacheDirectory(normalizedBundlePath, sourceLength, sourceLastWriteTicks, gameScopePath);
            var blocksPath = Path.Combine(bundleDir, BlocksFileName);
            var manifestPath = Path.Combine(bundleDir, ManifestFileName);
            var readyPath = Path.Combine(bundleDir, ReadyMarkerFileName);

            DecompressedBundleEntry result;
            var wroteNewEntry = false;
            long writtenEntryTotalBytes = 0;
            long writtenEntryTicks = 0;

            using (AcquireBundleLock(bundleDir, cancellationToken))
            {
                if (TryValidateExistingEntry(
                    bundleDir,
                    blocksPath,
                    manifestPath,
                    readyPath,
                    sourceLength,
                    sourceLastWriteTicks,
                    expectedUncompressedSize,
                    decryptionFingerprint,
                    out var existingNodes,
                    out var actualBlocksLength))
                {
                    Interlocked.Increment(ref _cacheHits);
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.DecompressedBundle);
                    TouchAccessTimestamp(bundleDir, readyPath);
                    var hitNodes = existingNodes ?? (directoryNodes != null ? (IReadOnlyList<CachedBundleNode>)new List<CachedBundleNode>(directoryNodes) : new List<CachedBundleNode>());
                    return new DecompressedBundleEntry(
                        bundleDir,
                        blocksPath,
                        manifestPath,
                        actualBlocksLength,
                        fromCache: true,
                        hitNodes);
                }

                Interlocked.Increment(ref _cacheMisses);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.DecompressedBundle);
                Directory.CreateDirectory(bundleDir);

                var uniqueSuffix = Guid.NewGuid().ToString("N");
                var tempBlocksPath = Path.Combine(bundleDir, $"{BlocksFileName}.{uniqueSuffix}.tmp");
                var tempManifestPath = Path.Combine(bundleDir, $"{ManifestFileName}.{uniqueSuffix}.tmp");
                var tempReadyPath = Path.Combine(bundleDir, $"{ReadyMarkerFileName}.{uniqueSuffix}.tmp");

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    long writtenLength;
                    using (var tempStream = new FileStream(
                        tempBlocksPath,
                        FileMode.CreateNew,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        StreamingBufferSize,
                        FileOptions.SequentialScan))
                    {
                        writeDecompressedBlocks(tempStream);
                        cancellationToken.ThrowIfCancellationRequested();
                        tempStream.Flush();
                        writtenLength = tempStream.Length;
                    }

                    if (expectedUncompressedSize >= 0 && writtenLength != expectedUncompressedSize)
                    {
                        throw new InvalidDataException(
                            $"Decompressed bundle length mismatch for '{sourceBundlePath}': expected {expectedUncompressedSize} bytes, wrote {writtenLength} bytes.");
                    }

                    var nowTicks = NextMonotonicUtcTicks();
                    var nodeList = directoryNodes != null
                        ? new List<CachedBundleNode>(directoryNodes)
                        : new List<CachedBundleNode>();
                    var manifest = new BundleCacheManifest
                    {
                        Version = ManifestVersion,
                        SourcePath = normalizedBundlePath,
                        SourceLength = sourceLength,
                        SourceLastWriteTimeUtcTicks = sourceLastWriteTicks,
                        DecryptionFingerprint = decryptionFingerprint,
                        UncompressedSize = writtenLength,
                        CreatedUtcTicks = nowTicks,
                        LastAccessedUtcTicks = nowTicks,
                        Nodes = nodeList
                    };

                    var manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, ManifestJsonOptions));
                    var readyBytes = Encoding.ASCII.GetBytes(nowTicks.ToString(CultureInfo.InvariantCulture));
                    File.WriteAllBytes(tempManifestPath, manifestBytes);
                    File.WriteAllBytes(tempReadyPath, readyBytes);

                    cancellationToken.ThrowIfCancellationRequested();

                    _validatedManifestCache.TryRemove(bundleDir, out _);
                    File.Move(tempBlocksPath, blocksPath, overwrite: true);
                    File.Move(tempManifestPath, manifestPath, overwrite: true);
                    File.Move(tempReadyPath, readyPath, overwrite: true);

                    TouchAccessTimestamp(bundleDir, readyPath, nowTicks);
                    wroteNewEntry = true;
                    writtenEntryTotalBytes = writtenLength + manifestBytes.Length + readyBytes.Length;
                    writtenEntryTicks = nowTicks;

                    result = new DecompressedBundleEntry(
                        bundleDir,
                        blocksPath,
                        manifestPath,
                        writtenLength,
                        fromCache: false,
                        nodeList);
                }
                catch
                {
                    TryDeleteFile(tempBlocksPath);
                    TryDeleteFile(tempManifestPath);
                    TryDeleteFile(tempReadyPath);

                    if (!File.Exists(readyPath))
                    {
                        TryDeleteFile(blocksPath);
                        TryDeleteFile(manifestPath);
                        TryDeleteEmptyDirectory(bundleDir);
                    }

                    throw;
                }
            }

            if (wroteNewEntry)
            {
                RecordWrittenEntryAndEvictIfNeeded(bundleDir, writtenEntryTotalBytes, writtenEntryTicks);
            }

            return result;
        }

        public bool TryOpenCachedStreamFiles(
            string sourceBundlePath,
            out StreamFile[] streamFiles,
            string? gameScopePath = null,
            string? decryptionFingerprint = null)
        {
            streamFiles = Array.Empty<StreamFile>();
            if (string.IsNullOrWhiteSpace(sourceBundlePath) || !File.Exists(sourceBundlePath))
            {
                return false;
            }

            var normalizedBundlePath = NormalizePath(sourceBundlePath);
            var sourceInfo = new FileInfo(normalizedBundlePath);
            var sourceLength = sourceInfo.Length;
            var sourceLastWriteTicks = sourceInfo.LastWriteTimeUtc.Ticks;
            var bundleDir = GetBundleCacheDirectory(normalizedBundlePath, sourceLength, sourceLastWriteTicks, gameScopePath);
            var blocksPath = Path.Combine(bundleDir, BlocksFileName);
            var manifestPath = Path.Combine(bundleDir, ManifestFileName);
            var readyPath = Path.Combine(bundleDir, ReadyMarkerFileName);

            using (AcquireBundleLock(bundleDir))
            {
                if (!TryValidateExistingEntry(
                    bundleDir,
                    blocksPath,
                    manifestPath,
                    readyPath,
                    sourceLength,
                    sourceLastWriteTicks,
                    expectedUncompressedSize: -1,
                    decryptionFingerprint,
                    out var existingNodes,
                    out var actualBlocksLength)
                    || existingNodes == null)
                {
                    return false;
                }

                Interlocked.Increment(ref _cacheHits);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.DecompressedBundle);
                TouchAccessTimestamp(bundleDir, readyPath);
                streamFiles = CreateStreamFiles(blocksPath, actualBlocksLength, existingNodes);
                return true;
            }
        }

        public static StreamFile[] CreateStreamFiles(
            string cachedBlocksPath,
            long blocksLength,
            IReadOnlyList<BundleFile.Node> nodes)
        {
            if (string.IsNullOrWhiteSpace(cachedBlocksPath))
            {
                throw new ArgumentException("Cached blocks path must not be empty.", nameof(cachedBlocksPath));
            }

            if (nodes == null)
            {
                throw new ArgumentNullException(nameof(nodes));
            }

            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node.offset < 0 || node.size < 0 || node.offset > blocksLength - node.size)
                {
                    throw new InvalidDataException(
                        $"Invalid bundle node '{node.path}' range (offset {node.offset}, size {node.size}, stream length {blocksLength}).");
                }
            }

            if (nodes.Count == 0)
            {
                return Array.Empty<StreamFile>();
            }

            var files = new StreamFile[nodes.Count];
            using var sharedHandleLease = SharedFileHandle.AcquireLease(cachedBlocksPath);
            var sharedHandle = sharedHandleLease.Handle;
            try
            {
                for (int i = 0; i < nodes.Count; i++)
                {
                    var node = nodes[i];
                    files[i] = new StreamFile
                    {
                        path = node.path,
                        fileName = Path.GetFileName(node.path.Replace('\\', '/')),
                        stream = new SubStream(sharedHandle, node.offset, node.size)
                    };
                }
            }
            catch
            {
                for (int i = 0; i < files.Length; i++)
                {
                    files[i]?.stream?.Dispose();
                }
                throw;
            }

            return files;
        }

        public static StreamFile[] CreateStreamFiles(
            string cachedBlocksPath,
            long blocksLength,
            IReadOnlyList<CachedBundleNode> nodes)
        {
            if (string.IsNullOrWhiteSpace(cachedBlocksPath))
            {
                throw new ArgumentException("Cached blocks path must not be empty.", nameof(cachedBlocksPath));
            }

            if (nodes == null)
            {
                throw new ArgumentNullException(nameof(nodes));
            }

            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node.Offset < 0 || node.Size < 0 || node.Offset > blocksLength - node.Size)
                {
                    throw new InvalidDataException(
                        $"Invalid bundle node '{node.Path}' range (offset {node.Offset}, size {node.Size}, stream length {blocksLength}).");
                }
            }

            if (nodes.Count == 0)
            {
                return Array.Empty<StreamFile>();
            }

            var files = new StreamFile[nodes.Count];
            using var sharedHandleLease = SharedFileHandle.AcquireLease(cachedBlocksPath);
            var sharedHandle = sharedHandleLease.Handle;
            try
            {
                for (int i = 0; i < nodes.Count; i++)
                {
                    var node = nodes[i];
                    files[i] = new StreamFile
                    {
                        path = node.Path,
                        fileName = Path.GetFileName(node.Path.Replace('\\', '/')),
                        stream = new SubStream(sharedHandle, node.Offset, node.Size)
                    };
                }
            }
            catch
            {
                for (int i = 0; i < files.Length; i++)
                {
                    files[i]?.stream?.Dispose();
                }
                throw;
            }

            return files;
        }

        public DecompressedBundleCacheStats GetStats()
        {
            var entries = EnumerateCachedBundles();
            long totalBytes = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                totalBytes += entries[i].TotalBytes;
            }

            return new DecompressedBundleCacheStats(
                entries.Count,
                totalBytes,
                CacheHits,
                CacheMisses,
                EvictionCount,
                EvictedBytes);
        }

        public DecompressedBundleEvictionResult EvictToBudget(long? maxTotalBytesOverride = null)
        {
            var budget = maxTotalBytesOverride ?? MaxTotalBytes;
            if (budget < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxTotalBytesOverride), "Max total bytes must be non-negative.");
            }

            return EvictInternal(budget, protectedBundleDirectory: null, refreshFromDisk: true);
        }

        public void Clear()
        {
            _validatedManifestCache.Clear();
            EvictInternal(0, protectedBundleDirectory: null, refreshFromDisk: true);
            _validatedManifestCache.Clear();
        }

        public bool TryEvictBundleDirectory(string bundleDirectory, out long reclaimedBytes)
        {
            reclaimedBytes = 0;
            if (string.IsNullOrWhiteSpace(bundleDirectory))
            {
                return false;
            }

            string normalizedTarget;
            try
            {
                normalizedTarget = AssetStudio.Storage.StoragePathProtection.NormalizeFullPath(bundleDirectory);
            }
            catch
            {
                return false;
            }

            if (!AssetStudio.Storage.StoragePathProtection.IsStrictlyInsideRoot(CacheBaseDirectory, normalizedTarget)
                || AssetStudio.Storage.StoragePathProtection.IsProtectedPath(normalizedTarget))
            {
                return false;
            }

            using var lease = TryAcquireBundleLockImmediate(normalizedTarget);
            if (lease == null)
            {
                return false;
            }

            long deletedBytes = 0;
            try
            {
                if (Directory.Exists(normalizedTarget))
                {
                    foreach (var file in Directory.EnumerateFiles(normalizedTarget, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            deletedBytes += new FileInfo(file).Length;
                        }
                        catch
                        {
                        }
                    }

                    Directory.Delete(normalizedTarget, recursive: true);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed lock-safe eviction of decompressed bundle directory '{normalizedTarget}': {ex.Message}");
                return false;
            }

            lock (_evictionLock)
            {
                if (_entries.Remove(normalizedTarget, out var existing))
                {
                    _trackedTotalBytes = Math.Max(0L, _trackedTotalBytes - existing.TotalBytes);
                    if (deletedBytes == 0)
                    {
                        deletedBytes = existing.TotalBytes;
                    }
                }
            }

            _lastAccessTicks.TryRemove(normalizedTarget, out _);
            _validatedManifestCache.TryRemove(normalizedTarget, out _);

            var parentDir = Path.GetDirectoryName(normalizedTarget);
            if (!string.IsNullOrEmpty(parentDir)
                && !string.Equals(parentDir, CacheBaseDirectory, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteEmptyDirectory(parentDir);
            }

            reclaimedBytes = deletedBytes;
            Interlocked.Increment(ref _evictionCount);
            if (deletedBytes > 0)
            {
                Interlocked.Add(ref _evictedBytes, deletedBytes);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordEviction(AssetStudio.Caching.CacheCategory.DecompressedBundle, null, deletedBytes);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(AssetStudio.Caching.CacheCategory.DecompressedBundle, null, -deletedBytes);
            }

            return true;
        }

        private void RecordWrittenEntryAndEvictIfNeeded(string bundleDir, long entryBytes, long accessTicks)
        {
            long persistedDelta = entryBytes;
            DecompressedBundleEvictionResult? evictionResult = null;
            var maxBytes = MaxTotalBytes;
            lock (_evictionLock)
            {
                EnsureIndexLoadedLocked();
                if (_entries.TryGetValue(bundleDir, out var existing))
                {
                    _trackedTotalBytes -= existing.TotalBytes;
                    persistedDelta = entryBytes - existing.TotalBytes;
                }

                _entries[bundleDir] = new CachedEntryState(entryBytes, accessTicks);
                _trackedTotalBytes += entryBytes;

                if (_trackedTotalBytes > maxBytes)
                {
                    evictionResult = EvictLocked(maxBytes, protectedBundleDirectory: bundleDir);
                }
            }

            if (persistedDelta != 0)
            {
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(
                    AssetStudio.Caching.CacheCategory.DecompressedBundle,
                    null,
                    persistedDelta);
            }

            if (evictionResult != null)
            {
                EmitEvictionTelemetry(evictionResult);
            }
        }

        private DecompressedBundleEvictionResult EvictInternal(long maxBytes, string? protectedBundleDirectory, bool refreshFromDisk)
        {
            DecompressedBundleEvictionResult result;
            lock (_evictionLock)
            {
                if (refreshFromDisk || !_indexInitialized)
                {
                    ReloadIndexFromDiskLocked();
                }

                result = EvictLocked(maxBytes, protectedBundleDirectory);
            }

            EmitEvictionTelemetry(result);
            return result;
        }

        private void EmitEvictionTelemetry(DecompressedBundleEvictionResult result)
        {
            if (result.EvictedBundleCount > 0)
            {
                Interlocked.Add(ref _evictionCount, result.EvictedBundleCount);
                Interlocked.Add(ref _evictedBytes, result.EvictedBytes);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordEviction(
                    AssetStudio.Caching.CacheCategory.DecompressedBundle,
                    null,
                    result.EvictedBytes);
                if (result.EvictedBytes > 0)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(
                        AssetStudio.Caching.CacheCategory.DecompressedBundle,
                        null,
                        -result.EvictedBytes);
                }
            }
        }

        private void EnsureIndexLoadedLocked()
        {
            if (!_indexInitialized)
            {
                ReloadIndexFromDiskLocked();
            }
        }

        private void ReloadIndexFromDiskLocked()
        {
            var diskEntries = EnumerateCachedBundles();
            _entries.Clear();
            long total = 0;
            for (int i = 0; i < diskEntries.Count; i++)
            {
                var entry = diskEntries[i];
                _entries[entry.DirectoryPath] = new CachedEntryState(entry.TotalBytes, entry.LastAccessTicks);
                total += entry.TotalBytes;
            }

            _trackedTotalBytes = total;
            _indexInitialized = true;
        }

        private DecompressedBundleEvictionResult EvictLocked(long maxBytes, string? protectedBundleDirectory)
        {
            if (_trackedTotalBytes <= maxBytes)
            {
                return new DecompressedBundleEvictionResult(
                    evictedBundleCount: 0,
                    evictedBytes: 0,
                    failedDeleteCount: 0,
                    remainingBundleCount: _entries.Count,
                    remainingBytes: Math.Max(0L, _trackedTotalBytes));
            }

            var entries = new List<CachedBundleDiskEntry>(_entries.Count);
            foreach (var kv in _entries)
            {
                var accessTicks = _lastAccessTicks.TryGetValue(kv.Key, out var memTicks)
                    ? Math.Max(kv.Value.LastAccessTicks, memTicks)
                    : kv.Value.LastAccessTicks;
                entries.Add(new CachedBundleDiskEntry(kv.Key, kv.Value.TotalBytes, accessTicks));
            }

            entries.Sort(static (a, b) =>
            {
                var cmp = a.LastAccessTicks.CompareTo(b.LastAccessTicks);
                return cmp != 0 ? cmp : string.Compare(a.DirectoryPath, b.DirectoryPath, StringComparison.OrdinalIgnoreCase);
            });

            var evictedCount = 0;
            long evictedBytes = 0;
            var failedDeletes = 0;
            var remainingCount = entries.Count;
            var remainingBytes = _trackedTotalBytes;

            for (int i = 0; i < entries.Count && remainingBytes > maxBytes; i++)
            {
                var candidate = entries[i];
                if (maxBytes > 0
                    && !string.IsNullOrEmpty(protectedBundleDirectory)
                    && string.Equals(candidate.DirectoryPath, protectedBundleDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using var lease = TryAcquireBundleLockImmediate(candidate.DirectoryPath);
                if (lease == null)
                {
                    continue;
                }

                try
                {
                    if (Directory.Exists(candidate.DirectoryPath))
                    {
                        Directory.Delete(candidate.DirectoryPath, recursive: true);
                    }

                    _entries.Remove(candidate.DirectoryPath);
                    _lastAccessTicks.TryRemove(candidate.DirectoryPath, out _);
                    _lastDiskTouchTicks.TryRemove(candidate.DirectoryPath, out _);
                    _validatedManifestCache.TryRemove(candidate.DirectoryPath, out _);
                    evictedCount++;
                    evictedBytes += candidate.TotalBytes;
                    remainingCount--;
                    remainingBytes -= candidate.TotalBytes;
                    _trackedTotalBytes = Math.Max(0L, _trackedTotalBytes - candidate.TotalBytes);

                    var parentDir = Path.GetDirectoryName(candidate.DirectoryPath);
                    if (!string.IsNullOrEmpty(parentDir)
                        && !string.Equals(parentDir, CacheBaseDirectory, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteEmptyDirectory(parentDir);
                    }
                }
                catch (Exception ex)
                {
                    failedDeletes++;
                    Logger.Warning($"Failed to evict cached bundle directory '{candidate.DirectoryPath}': {ex.Message}");
                }
            }

            return new DecompressedBundleEvictionResult(
                evictedCount,
                evictedBytes,
                failedDeletes,
                Math.Max(0, remainingCount),
                Math.Max(0L, remainingBytes));
        }

        private List<CachedBundleDiskEntry> EnumerateCachedBundles()
        {
            Interlocked.Increment(ref _diskEnumerations);
            var result = new List<CachedBundleDiskEntry>();
            if (!Directory.Exists(CacheBaseDirectory))
            {
                return result;
            }

            string[] gameDirs;
            try
            {
                gameDirs = Directory.GetDirectories(CacheBaseDirectory);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: CacheBaseDirectory);
                Logger.Warning(
                    $"[{classified.Code}] Failed to enumerate decompressed cache root '{CacheBaseDirectory}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                return result;
            }

            foreach (var gameDir in gameDirs)
            {
                string[] bundleDirs;
                try
                {
                    bundleDirs = Directory.GetDirectories(gameDir);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: gameDir);
                    Logger.Warning(
                        $"[{classified.Code}] Failed to enumerate decompressed cache game directory '{gameDir}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    continue;
                }

                foreach (var bundleDir in bundleDirs)
                {
                    try
                    {
                        var readyPath = Path.Combine(bundleDir, ReadyMarkerFileName);
                        if (!File.Exists(readyPath))
                        {
                            continue;
                        }

                        long bytes = 0;
                        foreach (var file in Directory.EnumerateFiles(bundleDir))
                        {
                            try
                            {
                                bytes += new FileInfo(file).Length;
                            }
                            catch
                            {
                                // Ignore racing/transient file
                            }
                        }

                        var diskTicks = ReadAccessTicksFromDisk(readyPath, bundleDir);
                        var accessTicks = _lastAccessTicks.TryGetValue(bundleDir, out var memTicks)
                            ? Math.Max(memTicks, diskTicks)
                            : diskTicks;

                        result.Add(new CachedBundleDiskEntry(bundleDir, bytes, accessTicks));
                    }
                    catch
                    {
                        // Ignore disappearing directory
                    }
                }
            }

            return result;
        }

        private static long ReadAccessTicksFromDisk(string readyPath, string bundleDir)
        {
            long ticks = 0;
            try
            {
                if (File.Exists(readyPath))
                {
                    ticks = File.GetLastWriteTimeUtc(readyPath).Ticks;
                }
            }
            catch
            {
                // Ignore
            }

            if (ticks == 0)
            {
                try
                {
                    ticks = Directory.GetLastWriteTimeUtc(bundleDir).Ticks;
                }
                catch
                {
                    // Ignore
                }
            }

            return ticks;
        }

        private bool TryValidateExistingEntry(
            string bundleDir,
            string blocksPath,
            string manifestPath,
            string readyPath,
            long expectedSourceLength,
            long expectedSourceLastWriteTicks,
            long expectedUncompressedSize,
            string? expectedDecryptionFingerprint,
            out IReadOnlyList<CachedBundleNode>? nodes,
            out long actualBlocksLength)
        {
            nodes = null;
            actualBlocksLength = 0;

            if (!File.Exists(readyPath))
            {
                _validatedManifestCache.TryRemove(bundleDir, out _);
                return false;
            }

            try
            {
                var blocksInfo = new FileInfo(blocksPath);
                if (!blocksInfo.Exists)
                {
                    _validatedManifestCache.TryRemove(bundleDir, out _);
                    return false;
                }

                actualBlocksLength = blocksInfo.Length;
                if (expectedUncompressedSize >= 0 && actualBlocksLength != expectedUncompressedSize)
                {
                    _validatedManifestCache.TryRemove(bundleDir, out _);
                    return false;
                }

                var manifestInfo = new FileInfo(manifestPath);
                if (!manifestInfo.Exists)
                {
                    _validatedManifestCache.TryRemove(bundleDir, out _);
                    return false;
                }

                long manifestLastWriteTicks = manifestInfo.LastWriteTimeUtc.Ticks;
                long manifestLength = manifestInfo.Length;
                if (_validatedManifestCache.TryGetValue(bundleDir, out var cached)
                    && cached.ManifestLastWriteTicks == manifestLastWriteTicks
                    && cached.ManifestLength == manifestLength
                    && cached.UncompressedSize == actualBlocksLength
                    && cached.SourceLength == expectedSourceLength
                    && cached.SourceLastWriteTimeUtcTicks == expectedSourceLastWriteTicks
                    && string.Equals(cached.DecryptionFingerprint, expectedDecryptionFingerprint, StringComparison.Ordinal))
                {
                    cached.MarkAccessed(NextMonotonicUtcTicks());
                    nodes = cached.Nodes;
                    return true;
                }

                var manifestText = File.ReadAllText(manifestPath, Encoding.UTF8);
                var manifest = JsonSerializer.Deserialize<BundleCacheManifest>(manifestText, ManifestJsonOptions);
                if (manifest == null || manifest.Version != ManifestVersion)
                {
                    _validatedManifestCache.TryRemove(bundleDir, out _);
                    return false;
                }

                if (manifest.SourceLength != expectedSourceLength
                    || manifest.SourceLastWriteTimeUtcTicks != expectedSourceLastWriteTicks
                    || manifest.UncompressedSize != actualBlocksLength
                    || !string.Equals(manifest.DecryptionFingerprint, expectedDecryptionFingerprint, StringComparison.Ordinal))
                {
                    _validatedManifestCache.TryRemove(bundleDir, out _);
                    return false;
                }

                CacheValidatedManifest(
                    bundleDir,
                    new ValidatedManifestCacheEntry(
                        manifest.SourceLength,
                        manifest.SourceLastWriteTimeUtcTicks,
                        manifest.UncompressedSize,
                        manifest.DecryptionFingerprint,
                        manifest.Nodes,
                        manifestLastWriteTicks,
                        manifestLength,
                        NextMonotonicUtcTicks()));

                nodes = manifest.Nodes;
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _validatedManifestCache.TryRemove(bundleDir, out _);
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: manifestPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to validate decompressed cache entry '{manifestPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                nodes = null;
                actualBlocksLength = 0;
                return false;
            }
        }

        private void CacheValidatedManifest(string bundleDir, ValidatedManifestCacheEntry entry)
        {
            if (!_validatedManifestCache.ContainsKey(bundleDir) && _validatedManifestCache.Count >= MaxValidatedManifestCacheEntries)
            {
                lock (_manifestCacheTrimLock)
                {
                    if (_validatedManifestCache.Count >= MaxValidatedManifestCacheEntries)
                    {
                        int targetCount = MaxValidatedManifestCacheEntries - (MaxValidatedManifestCacheEntries / 4);
                        var snapshot = new List<KeyValuePair<string, long>>(_validatedManifestCache.Count);
                        foreach (var kv in _validatedManifestCache)
                        {
                            snapshot.Add(new KeyValuePair<string, long>(kv.Key, kv.Value.LastAccessTicks));
                        }

                        snapshot.Sort(static (a, b) => a.Value.CompareTo(b.Value));
                        int removeCount = snapshot.Count - targetCount;
                        for (int i = 0; i < removeCount; i++)
                        {
                            _validatedManifestCache.TryRemove(snapshot[i].Key, out _);
                        }
                    }
                }
            }

            _validatedManifestCache[bundleDir] = entry;
        }

        private void TouchAccessTimestamp(string bundleDir, string readyPath, long? explicitTicks = null)
        {
            var ticks = explicitTicks ?? NextMonotonicUtcTicks();
            _lastAccessTicks.AddOrUpdate(
                bundleDir,
                ticks,
                (_, current) => ticks > current ? ticks : current);

            if (explicitTicks == null
                && _lastDiskTouchTicks.TryGetValue(bundleDir, out long lastDiskTicks)
                && ticks - lastDiskTicks < DiskTouchThrottleTicks)
            {
                return;
            }

            try
            {
                if (File.Exists(readyPath))
                {
                    File.SetLastWriteTimeUtc(readyPath, new DateTime(ticks, DateTimeKind.Utc));
                    _lastDiskTouchTicks[bundleDir] = ticks;
                }
            }
            catch
            {
                // Best-effort touch; ignore contention/read-only filesystem errors
            }
        }

        private string GetBundleCacheDirectory(
            string normalizedBundlePath,
            long sourceLength,
            long sourceLastWriteTicks,
            string? gameScopePath)
        {
            var effectiveScope = !string.IsNullOrWhiteSpace(gameScopePath)
                ? NormalizePath(gameScopePath)
                : !string.IsNullOrWhiteSpace(GameScopePath)
                    ? GameScopePath!
                    : Path.GetDirectoryName(normalizedBundlePath) ?? normalizedBundlePath;

            var gameHash = ComputeShortSha256Hex(NormalizeKeyPath(effectiveScope), 16);
            var keyMaterial = string.Concat(
                NormalizeKeyPath(normalizedBundlePath),
                "|",
                sourceLength.ToString(CultureInfo.InvariantCulture),
                "|",
                sourceLastWriteTicks.ToString(CultureInfo.InvariantCulture));
            var bundleKey = ComputeShortSha256Hex(keyMaterial, 32);

            return Path.Combine(CacheBaseDirectory, gameHash, bundleKey);
        }

        private static string ComputeShortSha256Hex(string value, int hexChars)
        {
            var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            var hex = Convert.ToHexString(hashBytes).ToLowerInvariant();
            return hexChars < hex.Length ? hex.Substring(0, hexChars) : hex;
        }

        private static string NormalizePath(string path)
        {
            try
            {
                return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        private static string NormalizeKeyPath(string normalizedPath)
        {
            return OperatingSystem.IsWindows()
                ? normalizedPath.ToLowerInvariant()
                : normalizedPath;
        }

        private static long NextMonotonicUtcTicks()
        {
            while (true)
            {
                var last = Interlocked.Read(ref s_lastUtcTicks);
                var now = DateTime.UtcNow.Ticks;
                var next = now > last ? now : last + 1;
                if (Interlocked.CompareExchange(ref s_lastUtcTicks, next, last) == last)
                {
                    return next;
                }
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Ignore cleanup failure
            }
        }

        private static void TryDeleteEmptyDirectory(string dirPath)
        {
            try
            {
                if (Directory.Exists(dirPath) && !Directory.EnumerateFileSystemEntries(dirPath).Any())
                {
                    Directory.Delete(dirPath, recursive: false);
                }
            }
            catch
            {
                // Ignore cleanup failure
            }
        }

        internal void ReleaseInMemoryState()
        {
            _validatedManifestCache.Clear();
            _lastAccessTicks.Clear();
            _lastDiskTouchTicks.Clear();
            lock (_evictionLock)
            {
                _entries.Clear();
                _trackedTotalBytes = 0;
                _indexInitialized = false;
            }
        }

        private static SemaphoreSlim[] CreateLockStripes()
        {
            var stripes = new SemaphoreSlim[LockStripeCount];
            for (int i = 0; i < stripes.Length; i++)
            {
                stripes[i] = new SemaphoreSlim(1, 1);
            }

            return stripes;
        }

        private static IDisposable AcquireBundleLock(string lockKey, CancellationToken cancellationToken = default)
        {
            var semaphore = s_lockStripes.Value[s_lockKeyComparer.GetHashCode(lockKey) & (LockStripeCount - 1)];
            semaphore.Wait(cancellationToken);
            return new BundleLockLease(semaphore);
        }

        private static IDisposable? TryAcquireBundleLockImmediate(string lockKey)
        {
            var semaphore = s_lockStripes.Value[s_lockKeyComparer.GetHashCode(lockKey) & (LockStripeCount - 1)];
            return semaphore.Wait(0) ? new BundleLockLease(semaphore) : null;
        }

        private sealed class BundleLockLease : IDisposable
        {
            private SemaphoreSlim? _semaphore;

            public BundleLockLease(SemaphoreSlim semaphore)
            {
                _semaphore = semaphore;
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref _semaphore, null)?.Release();
            }
        }

        private sealed class ValidatedManifestCacheEntry
        {
            private long _lastAccessTicks;

            public ValidatedManifestCacheEntry(
                long sourceLength,
                long sourceLastWriteTimeUtcTicks,
                long uncompressedSize,
                string? decryptionFingerprint,
                IReadOnlyList<CachedBundleNode> nodes,
                long manifestLastWriteTicks,
                long manifestLength,
                long lastAccessTicks)
            {
                SourceLength = sourceLength;
                SourceLastWriteTimeUtcTicks = sourceLastWriteTimeUtcTicks;
                UncompressedSize = uncompressedSize;
                DecryptionFingerprint = decryptionFingerprint;
                Nodes = nodes;
                ManifestLastWriteTicks = manifestLastWriteTicks;
                ManifestLength = manifestLength;
                _lastAccessTicks = lastAccessTicks;
            }

            public long SourceLength { get; }
            public long SourceLastWriteTimeUtcTicks { get; }
            public long UncompressedSize { get; }
            public string? DecryptionFingerprint { get; }
            public IReadOnlyList<CachedBundleNode> Nodes { get; }
            public long ManifestLastWriteTicks { get; }
            public long ManifestLength { get; }
            public long LastAccessTicks => Volatile.Read(ref _lastAccessTicks);

            public void MarkAccessed(long ticks) => Volatile.Write(ref _lastAccessTicks, ticks);
        }

        private sealed class BundleCacheManifest
        {
            public int Version { get; set; }
            public string SourcePath { get; set; } = string.Empty;
            public long SourceLength { get; set; }
            public long SourceLastWriteTimeUtcTicks { get; set; }
            public string? DecryptionFingerprint { get; set; }
            public long UncompressedSize { get; set; }
            public long CreatedUtcTicks { get; set; }
            public long LastAccessedUtcTicks { get; set; }
            public List<CachedBundleNode> Nodes { get; set; } = new();
        }

        private readonly struct CachedEntryState
        {
            public CachedEntryState(long totalBytes, long lastAccessTicks)
            {
                TotalBytes = totalBytes;
                LastAccessTicks = lastAccessTicks;
            }

            public long TotalBytes { get; }
            public long LastAccessTicks { get; }
        }

        private readonly struct CachedBundleDiskEntry
        {
            public CachedBundleDiskEntry(string directoryPath, long totalBytes, long lastAccessTicks)
            {
                DirectoryPath = directoryPath;
                TotalBytes = totalBytes;
                LastAccessTicks = lastAccessTicks;
            }

            public string DirectoryPath { get; }
            public long TotalBytes { get; }
            public long LastAccessTicks { get; }
        }
    }
}
