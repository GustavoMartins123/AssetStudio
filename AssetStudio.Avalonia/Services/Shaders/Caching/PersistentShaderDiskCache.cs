using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AssetStudio.Caching;
using AssetStudio.Storage;

namespace AssetStudio.Avalonia.Services.Shaders.Caching;

internal enum ShaderDiskArtifactKind : uint
{
    SpirVTranslation = 1,
    GlslGraphicsTranslation = 2,
    GlslComputeTranslation = 3,
    VulkanPipelineCache = 4,
    OpenGlProgramBinary = 5,
    ReflectionMetadata = 6
}

internal sealed record ShaderDiskCacheOptions(
    string? CacheDirectory = null,
    bool Enabled = true,
    string? CodeFingerprintOverride = null,
    long MaxCacheBytes = 0,
    double HighWaterRatio = 0.0,
    double LowWaterRatio = 0.0,
    bool EnableCleanup = true);

/// <summary>
/// Checksummed, invalidation-stamped, atomically written persistent disk cache for translated
/// shaders, reflection blobs, pipeline caches, and program binaries.
/// </summary>
internal sealed class PersistentShaderDiskCache : IDisposable
{
    private const uint EnvelopeMagic = 0x43535341u;
    private const uint EnvelopeSchemaVersion = 1u;
    private const int EnvelopePrefixBytes = 4 + 4 + 4 + ShaderContentDigest.ByteSize + ShaderContentDigest.ByteSize + 8;
    private const int EnvelopeHeaderBytes = EnvelopePrefixBytes + ShaderContentDigest.ByteSize;
    private const int WriteLockStripes = 16;

    private readonly string _rootDirectory;
    private readonly bool _enabled;
    private readonly long _configuredMaxBytes;
    private readonly double _configuredHighWaterRatio;
    private readonly double _configuredLowWaterRatio;
    private readonly bool _enableCleanup;
    private readonly Action? _onInvalidation;
    private readonly Action? _onCorruption;
    private readonly object[] _writeLocks;
    private readonly long[] _writeVersions;
    private readonly object _pendingSeqLock = new();
    private readonly object _persistedReportLock = new();
    private readonly Dictionary<ArtifactKey, PendingKeyState> _pendingWrites = new();
    private readonly ConcurrentDictionary<string, byte> _activeTempPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<WriteCommand>? _writeChannel;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task? _writerTask;
    private readonly Task? _maintenanceTask;

    private long _writeSequence;
    private int _disposed;
    private int _pruning;
    private long _persistedBytes;
    private long _reportedPersistedBytes;
    private long _diskHits;
    private long _diskMisses;
    private long _diskWrites;
    private long _diskEvictions;
    private long _reclaimedBytes;
    private long _diskInvalidations;
    private long _diskCorruptions;
    private long _diskWriteErrors;

    internal PersistentShaderDiskCache(
        ShaderDiskCacheOptions? options = null,
        Action? onInvalidation = null,
        Action? onCorruption = null)
    {
        var resolved = options ?? new ShaderDiskCacheOptions();
        _rootDirectory = ResolveCacheDirectory(resolved.CacheDirectory);
        _enabled = resolved.Enabled && !string.IsNullOrWhiteSpace(_rootDirectory);
        _configuredMaxBytes = resolved.MaxCacheBytes > 0L ? resolved.MaxCacheBytes : 0L;
        _configuredHighWaterRatio = resolved.HighWaterRatio;
        _configuredLowWaterRatio = resolved.LowWaterRatio;
        _enableCleanup = resolved.EnableCleanup;
        _onInvalidation = onInvalidation;
        _onCorruption = onCorruption;

        _writeLocks = new object[WriteLockStripes];
        _writeVersions = new long[WriteLockStripes];
        for (int i = 0; i < _writeLocks.Length; i++)
        {
            _writeLocks[i] = new object();
        }

        if (_enabled)
        {
            _writeChannel = Channel.CreateUnbounded<WriteCommand>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });
            _writerTask = Task.Run(ProcessWriteQueueAsync);
            _maintenanceTask = Task.Run(RunStartupMaintenance);
        }
    }

    internal string RootDirectory => _rootDirectory;
    internal bool Enabled => _enabled;

    internal long PersistedBytes => Math.Max(0L, Interlocked.Read(ref _persistedBytes));
    internal long DiskHits => Interlocked.Read(ref _diskHits);
    internal long DiskMisses => Interlocked.Read(ref _diskMisses);
    internal long DiskWrites => Interlocked.Read(ref _diskWrites);
    internal long DiskEvictions => Interlocked.Read(ref _diskEvictions);
    internal long ReclaimedBytes => Interlocked.Read(ref _reclaimedBytes);
    internal long DiskInvalidations => Interlocked.Read(ref _diskInvalidations);
    internal long DiskCorruptions => Interlocked.Read(ref _diskCorruptions);
    internal long DiskWriteErrors => Interlocked.Read(ref _diskWriteErrors);

    internal static string ResolveCacheDirectory(string? configuredDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredDirectory))
        {
            return configuredDirectory;
        }

        string? envDir = Environment.GetEnvironmentVariable("ASSETSTUDIO_SHADER_CACHE_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return envDir;
        }

        string? primaryCacheRoot = TempStorageRouter.Default.GetCurrentOptions().PrimaryCacheRoot;
        if (!string.IsNullOrWhiteSpace(primaryCacheRoot))
        {
            return Path.Combine(primaryCacheRoot, "ShaderCache");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AssetStudio",
            "ShaderCache");
    }

    internal static ShaderContentDigest ComputeNamedBlobKey(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return ShaderContentDigest.ComputeUtf8($"named:{name}");
    }

    internal string GetArtifactPath(ShaderDiskArtifactKind kind, ShaderContentDigest keyDigest)
    {
        string keyHex = keyDigest.ToHexString();
        return Path.Combine(
            _rootDirectory,
            kind.ToString(),
            keyHex.Substring(0, 2),
            keyHex.Substring(2, 2),
            keyHex + ".ascache");
    }

    internal bool TryRead(
        ShaderDiskArtifactKind kind,
        ShaderContentDigest keyDigest,
        ShaderContentDigest invalidationStampDigest,
        out byte[] payload)
    {
        payload = Array.Empty<byte>();
        if (!_enabled || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        int stripe = GetStripeIndex(keyDigest);
        long observedVersion = Interlocked.Read(ref _writeVersions[stripe]);
        string path = GetArtifactPath(kind, keyDigest);
        ReadFailureKind failure = ReadFailureKind.None;

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete);

            long fileLength = stream.Length;
            if (fileLength < EnvelopeHeaderBytes)
            {
                failure = ReadFailureKind.Corruption;
            }
            else
            {
                byte[] header = new byte[EnvelopeHeaderBytes];
                stream.ReadExactly(header);

                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
                uint schemaVersion = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
                if (magic != EnvelopeMagic)
                {
                    failure = ReadFailureKind.Corruption;
                }
                else if (schemaVersion != EnvelopeSchemaVersion)
                {
                    failure = ReadFailureKind.Invalidation;
                }
                else
                {
                    var storedKind = (ShaderDiskArtifactKind)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
                    var storedStamp = ShaderContentDigest.ReadFrom(header.AsSpan(12, ShaderContentDigest.ByteSize));
                    var storedKey = ShaderContentDigest.ReadFrom(header.AsSpan(44, ShaderContentDigest.ByteSize));
                    ulong declaredPayloadLength = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(76, 8));
                    var storedChecksum = ShaderContentDigest.ReadFrom(header.AsSpan(84, ShaderContentDigest.ByteSize));
                    ulong actualPayloadLength = (ulong)(fileLength - EnvelopeHeaderBytes);

                    if (storedKind != kind
                        || storedKey != keyDigest
                        || declaredPayloadLength != actualPayloadLength
                        || declaredPayloadLength > (ulong)Array.MaxLength)
                    {
                        failure = ReadFailureKind.Corruption;
                    }
                    else
                    {
                        byte[] data = declaredPayloadLength == 0UL
                            ? Array.Empty<byte>()
                            : new byte[(int)declaredPayloadLength];

                        if (data.Length > 0)
                        {
                            stream.ReadExactly(data);
                        }

                        ShaderContentDigest computedChecksum = ComputeEnvelopeChecksum(header.AsSpan(0, EnvelopePrefixBytes), data);
                        if (computedChecksum != storedChecksum)
                        {
                            failure = ReadFailureKind.Corruption;
                        }
                        else if (storedStamp != invalidationStampDigest)
                        {
                            failure = ReadFailureKind.Invalidation;
                        }
                        else
                        {
                            Interlocked.Increment(ref _diskHits);
                            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Shader);
                            TryTouchAccessTimeQuietly(path);
                            payload = data;
                            return true;
                        }
                    }
                }
            }
        }
        catch (FileNotFoundException)
        {
            Interlocked.Increment(ref _diskMisses);
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Shader);
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            Interlocked.Increment(ref _diskMisses);
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Shader);
            return false;
        }
        catch (EndOfStreamException)
        {
            failure = ReadFailureKind.Corruption;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning($"Shader disk cache read temporarily unavailable for '{path}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            Interlocked.Increment(ref _diskMisses);
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Shader);
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Shader disk cache read failed for '{path}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            failure = ReadFailureKind.Corruption;
        }

        if (failure == ReadFailureKind.Invalidation)
        {
            RecordInvalidationAndDelete(stripe, observedVersion, path);
        }
        else if (failure == ReadFailureKind.Corruption)
        {
            RecordCorruptionAndDelete(stripe, observedVersion, path);
        }
        return false;
    }

    internal void QueueWrite(
        ShaderDiskArtifactKind kind,
        ShaderContentDigest keyDigest,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlyMemory<byte> payload)
    {
        if (!_enabled || _writeChannel == null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        byte[] detached = payload.IsEmpty ? Array.Empty<byte>() : payload.ToArray();
        var artifactKey = new ArtifactKey(kind, keyDigest);
        lock (_pendingSeqLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            long seq = ++_writeSequence;
            if (_writeChannel.Writer.TryWrite(WriteCommand.ForArtifact(kind, keyDigest, invalidationStampDigest, detached, seq)))
            {
                if (_pendingWrites.TryGetValue(artifactKey, out var state))
                {
                    state.LatestSequence = seq;
                    state.QueuedCount++;
                }
                else
                {
                    state = new PendingKeyState(seq, 1);
                }
                _pendingWrites[artifactKey] = state;
            }
        }
    }

    internal bool WriteSynchronous(
        ShaderDiskArtifactKind kind,
        ShaderContentDigest keyDigest,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlySpan<byte> payload)
    {
        if (!_enabled || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        int stripe = GetStripeIndex(keyDigest);
        var artifactKey = new ArtifactKey(kind, keyDigest);
        lock (_writeLocks[stripe])
        {
            lock (_pendingSeqLock)
            {
                long seq = ++_writeSequence;
                if (_pendingWrites.TryGetValue(artifactKey, out var state))
                {
                    state.LatestSequence = seq;
                    _pendingWrites[artifactKey] = state;
                }
            }
            return WriteFileAtomicallyUnderLock(stripe, kind, keyDigest, invalidationStampDigest, payload);
        }
    }

    internal bool TryReadNamedBlob(
        string name,
        ShaderContentDigest invalidationStampDigest,
        out byte[] payload,
        ShaderDiskArtifactKind kind = ShaderDiskArtifactKind.VulkanPipelineCache) =>
        TryRead(kind, ComputeNamedBlobKey(name), invalidationStampDigest, out payload);

    internal void QueueWriteNamedBlob(
        string name,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlyMemory<byte> payload,
        ShaderDiskArtifactKind kind = ShaderDiskArtifactKind.VulkanPipelineCache) =>
        QueueWrite(kind, ComputeNamedBlobKey(name), invalidationStampDigest, payload);

    internal bool WriteNamedBlobSynchronous(
        string name,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlySpan<byte> payload,
        ShaderDiskArtifactKind kind = ShaderDiskArtifactKind.VulkanPipelineCache) =>
        WriteSynchronous(kind, ComputeNamedBlobKey(name), invalidationStampDigest, payload);

    internal bool TryDelete(ShaderDiskArtifactKind kind, ShaderContentDigest keyDigest)
    {
        if (!_enabled || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        string path = GetArtifactPath(kind, keyDigest);
        lock (_writeLocks[GetStripeIndex(keyDigest)])
        {
            long existingSize = GetFileLengthSafe(path);
            if (TryDeleteFile(path))
            {
                if (existingSize > 0L)
                {
                    AdjustPersistedBytes(-existingSize);
                    Interlocked.Add(ref _reclaimedBytes, existingSize);
                    CacheCoordinatorRegistry.Default.RecordReclaimedBytes(CacheCategory.Shader, bytes: existingSize);
                }
                return true;
            }
            return false;
        }
    }

    internal void Flush()
    {
        if (!_enabled || _writeChannel == null || _writerTask == null)
        {
            return;
        }

        FlushAsync().GetAwaiter().GetResult();
    }

    internal Task FlushAsync()
    {
        if (!_enabled || _writeChannel == null || _writerTask == null)
        {
            return Task.CompletedTask;
        }

        if (_writerTask.IsCompleted)
        {
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _writeChannel.Writer.TryWrite(WriteCommand.ForFlush(tcs))
            ? tcs.Task
            : _writerTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_writeChannel != null)
        {
            lock (_pendingSeqLock)
            {
                _writeChannel.Writer.TryComplete();
            }
        }

        if (_writerTask != null)
        {
            try
            {
                _writerTask.GetAwaiter().GetResult();
            }
            catch (AggregateException agg)
            {
                Logger.Warning($"Shader disk cache background writer exited with error: {DiagnosticExceptionClassifier.FormatCompactSummary(agg.Flatten().InnerException ?? agg)}");
            }
            catch (Exception ex)
            {
                Logger.Warning($"Shader disk cache background writer exited with error: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (_maintenanceTask != null)
        {
            try
            {
                _maintenanceTask.GetAwaiter().GetResult();
            }
            catch (AggregateException agg) when (agg.Flatten().InnerExceptions.Count > 0 && agg.Flatten().InnerExceptions[0] is OperationCanceledException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Shader disk cache maintenance task exited with error: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        long reported;
        lock (_persistedReportLock)
        {
            reported = _reportedPersistedBytes;
            _reportedPersistedBytes = 0L;
        }
        if (reported != 0L)
        {
            CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(CacheCategory.Shader, deltaBytes: -reported);
        }

        _disposeCts.Dispose();
    }

    private async Task ProcessWriteQueueAsync()
    {
        if (_writeChannel == null)
        {
            return;
        }

        await foreach (var cmd in _writeChannel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (cmd.FlushSignal != null)
            {
                cmd.FlushSignal.TrySetResult();
                continue;
            }

            int stripe = GetStripeIndex(cmd.KeyDigest);
            var artifactKey = new ArtifactKey(cmd.Kind, cmd.KeyDigest);
            lock (_writeLocks[stripe])
            {
                bool skip;
                lock (_pendingSeqLock)
                {
                    skip = _pendingWrites.TryGetValue(artifactKey, out var state) && cmd.Sequence < state.LatestSequence;
                }
                if (!skip)
                {
                    WriteFileAtomicallyUnderLock(stripe, cmd.Kind, cmd.KeyDigest, cmd.InvalidationStampDigest, cmd.Payload);
                }
                lock (_pendingSeqLock)
                {
                    if (_pendingWrites.TryGetValue(artifactKey, out var state))
                    {
                        state.QueuedCount--;
                        if (state.QueuedCount <= 0)
                        {
                            _pendingWrites.Remove(artifactKey);
                        }
                        else
                        {
                            _pendingWrites[artifactKey] = state;
                        }
                    }
                }
            }
        }
    }

    private bool WriteFileAtomicallyUnderLock(
        int stripe,
        ShaderDiskArtifactKind kind,
        ShaderContentDigest keyDigest,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlySpan<byte> payload)
    {
        string targetPath = GetArtifactPath(kind, keyDigest);
        string? tempPath = null;

        try
        {
            Span<byte> header = stackalloc byte[EnvelopeHeaderBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(0, 4), EnvelopeMagic);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), EnvelopeSchemaVersion);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8, 4), (uint)kind);
            invalidationStampDigest.WriteTo(header.Slice(12, ShaderContentDigest.ByteSize));
            keyDigest.WriteTo(header.Slice(44, ShaderContentDigest.ByteSize));
            BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(76, 8), (ulong)payload.Length);
            ShaderContentDigest checksum = ComputeEnvelopeChecksum(header.Slice(0, EnvelopePrefixBytes), payload);
            checksum.WriteTo(header.Slice(84, ShaderContentDigest.ByteSize));

            string? directory = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            long previousBytes = GetFileLengthSafe(targetPath);
            tempPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            _activeTempPaths[tempPath] = 1;
            long writtenBytes = EnvelopeHeaderBytes + payload.Length;
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(header);
                if (!payload.IsEmpty)
                {
                    stream.Write(payload);
                }
                stream.Flush(flushToDisk: false);
            }

            File.Move(tempPath, targetPath, overwrite: true);
            string completedTemp = tempPath;
            tempPath = null;
            _activeTempPaths.TryRemove(completedTemp, out _);
            AdjustPersistedBytes(writtenBytes - previousBytes);
            Interlocked.Increment(ref _writeVersions[stripe]);
            Interlocked.Increment(ref _diskWrites);
            PruneToBudgetIfNeeded();
            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _diskWriteErrors);
            Logger.Warning($"Failed to write shader disk cache entry '{targetPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            if (!string.IsNullOrEmpty(tempPath))
            {
                _activeTempPaths.TryRemove(tempPath, out _);
                TryDeleteFile(tempPath);
            }
            return false;
        }
    }

    internal void PruneToBudgetIfNeeded()
    {
        if (!_enabled || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var (highWater, lowWater) = ResolveBudgetWatermarks();
        if (highWater <= 0L || Interlocked.Read(ref _persistedBytes) <= highWater)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _pruning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            PruneOldestEntriesToTarget(lowWater);
        }
        finally
        {
            Interlocked.Exchange(ref _pruning, 0);
        }
    }

    // Directory entries already carry the byte length. Classify published artifacts
    // during that walk, without resolving ancestors or opening each file again.
    internal static (long Bytes, bool NeedsCleanup) ScanPublishedArtifacts(string root, CancellationToken token)
    {
        var files = EnumerateArtifacts<(long Size, bool Unknown)>(root, token,
            static (ref FileSystemEntry entry) =>
            {
                ReadOnlySpan<char> name = entry.FileName;
                if (name.Equals(StoragePathProtection.OwnerMarkerFileName, StringComparison.OrdinalIgnoreCase))
                    return (0L, false);
                const string suffix = ".ascache";
                if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return (0L, true);
                return (entry.Length, !ShaderContentDigest.TryParseHex(name[..^suffix.Length], out _));
            });
        long bytes = 0;
        bool needsCleanup = false;
        token.ThrowIfCancellationRequested();
        foreach (var (length, unknown) in files)
        {
            token.ThrowIfCancellationRequested();
            bytes = checked(bytes + length);
            needsCleanup |= unknown;
        }
        return (bytes, needsCleanup);
    }

    // Recursive enumeration on Windows queues open directory handles. A populated
    // cache can have thousands of sibling shards. Queue only their paths and close
    // the current enumerator before opening the next directory.
    private static IEnumerable<T> EnumerateArtifacts<T>(string root, CancellationToken token,
        FileSystemEnumerable<T>.FindTransform transform)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        bool Visit(ref FileSystemEntry entry)
        {
            token.ThrowIfCancellationRequested();
            if (!entry.IsDirectory) return true;
            pending.Push(entry.ToFullPath());
            return false;
        }

        FileSystemEnumerable<T>.FindPredicate visit = Visit;
        while (pending.TryPop(out string? directory))
        {
            token.ThrowIfCancellationRequested();
            // A shard can disappear or become a link after its parent was visited.
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            var files = new FileSystemEnumerable<T>(directory, transform, options) { ShouldIncludePredicate = visit };
            foreach (var file in files) yield return file;
        }
    }

    private void RunStartupMaintenance()
    {
        if (!_enabled || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            TryWriteOwnershipMarkerSafe();

            if (!Directory.Exists(_rootDirectory) || Volatile.Read(ref _disposed) != 0 ||
                StoragePathProtection.HasReparsePointInChain(_rootDirectory, _rootDirectory))
                return;

            var (scannedBytes, needsCleanup) = ScanPublishedArtifacts(_rootDirectory, _disposeCts.Token);
            // Any unrecognized name still goes through the ownership, age,
            // active-writer and protected-path checks of the storage service.
            if (_enableCleanup && needsCleanup && Volatile.Read(ref _disposed) == 0)
            {
                StorageBudgetOptions storageOptions = TempStorageRouter.Default.GetCurrentOptions();
                var policy = new StorageCleanupPolicy
                {
                    CleanOrphanTempFiles = true,
                    CleanAbandonedWorkspaces = false,
                    CleanExpiredCheckpoints = false,
                    CleanCorruptSidecars = false,
                    StaleTempMinAge = storageOptions.StaleTempMinAge
                };

                StorageCleanupReport report = SafeStorageCleaner.CleanOwnedDirectory(
                    _rootDirectory,
                    policy,
                    additionalProtectedRoots: TempStorageRouter.Default.GetProtectedRoots(),
                    isPathActive: path => _activeTempPaths.ContainsKey(path),
                    onReclaimedAndInvalid: (reclaimed, invalid) =>
                    {
                        if (reclaimed > 0L)
                        {
                            Interlocked.Add(ref _reclaimedBytes, reclaimed);
                            CacheCoordinatorRegistry.Default.RecordReclaimedBytes(CacheCategory.Shader, bytes: reclaimed);
                        }
                        if (invalid > 0L)
                        {
                            CacheCoordinatorRegistry.Default.RecordInvalidEntry(CacheCategory.Shader, count: invalid);
                        }
                    },
                    ct: _disposeCts.Token);

                if (report.DeletedFiles > 0)
                {
                    Logger.Debug($"Shader disk cache cleaned {report.DeletedFiles} stale temp file(s) ({report.ReclaimedBytes} bytes) from '{_rootDirectory}'.");
                }
            }

            if (Volatile.Read(ref _disposed) != 0 || !Directory.Exists(_rootDirectory))
            {
                return;
            }

            if (Volatile.Read(ref _disposed) == 0)
            {
                long current = Interlocked.Read(ref _persistedBytes);
                if (scannedBytes > current)
                {
                    AdjustPersistedBytes(scannedBytes - current);
                }

                PruneToBudgetIfNeeded();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Logger.Warning($"Shader disk cache maintenance failed for '{_rootDirectory}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private void PruneOldestEntriesToTarget(long targetBytes)
    {
        if (!Directory.Exists(_rootDirectory))
        {
            return;
        }

        var entries = new List<(string Path, long Length, DateTime LastUsedUtc)>();
        long totalBytes = 0L;
        try
        {
            foreach (string? file in EnumerateArtifacts<string?>(_rootDirectory, _disposeCts.Token,
                static (ref FileSystemEntry entry) => entry.FileName.EndsWith(".ascache", StringComparison.OrdinalIgnoreCase)
                    ? entry.ToFullPath() : null))
            {
                if (file == null) continue;
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists)
                    {
                        continue;
                    }

                    DateTime lastUsed = info.LastAccessTimeUtc >= info.LastWriteTimeUtc
                        ? info.LastAccessTimeUtc
                        : info.LastWriteTimeUtc;
                    entries.Add((info.FullName, info.Length, lastUsed));
                    totalBytes += info.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return;
        }

        if (totalBytes <= targetBytes)
        {
            long delta = totalBytes - Interlocked.Read(ref _persistedBytes);
            if (delta != 0L)
            {
                AdjustPersistedBytes(delta);
            }
            return;
        }

        entries.Sort(static (a, b) => a.LastUsedUtc.CompareTo(b.LastUsedUtc));

        for (int i = 0; i < entries.Count && totalBytes > targetBytes; i++)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var candidate = entries[i];
            if (_activeTempPaths.ContainsKey(candidate.Path))
            {
                continue;
            }

            int stripe = GetStripeIndexFromArtifactPath(candidate.Path);
            lock (_writeLocks[stripe])
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                if (!StoragePathProtection.IsStrictlyInsideRoot(_rootDirectory, candidate.Path) ||
                    !ShaderContentDigest.TryParseHex(Path.GetFileNameWithoutExtension(candidate.Path), out _))
                    continue;
                long actualLength = GetFileLengthSafe(candidate.Path);
                if (actualLength <= 0L)
                {
                    continue;
                }

                if (TryDeleteFile(candidate.Path))
                {
                    totalBytes = Math.Max(0L, totalBytes - actualLength);
                    AdjustPersistedBytes(-actualLength);
                    Interlocked.Increment(ref _diskEvictions);
                    Interlocked.Add(ref _reclaimedBytes, actualLength);
                    CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Shader, reclaimedBytes: actualLength);
                }
            }
        }
    }

    private static int GetStripeIndexFromArtifactPath(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        if (name.Length >= 2 && byte.TryParse(name.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, null, out byte firstByte))
        {
            return firstByte & (WriteLockStripes - 1);
        }

        return 0;
    }

    private (long HighWater, long LowWater) ResolveBudgetWatermarks()
    {
        StorageBudgetOptions storageOptions = TempStorageRouter.Default.GetCurrentOptions();
        long configuredStorageBytes = storageOptions.ShaderCacheBytes > 0L
            && storageOptions.ShaderCacheBytes != StorageBudgetOptions.Default.ShaderCacheBytes
                ? storageOptions.ShaderCacheBytes
                : 0L;
        long maxBytes = _configuredMaxBytes > 0L ? _configuredMaxBytes : configuredStorageBytes;
        if (maxBytes <= 0L)
        {
            return (0L, 0L);
        }

        double highRatio = _configuredHighWaterRatio is > 0.0 and <= 1.0
            ? _configuredHighWaterRatio
            : (storageOptions.HighWaterRatio is > 0.0 and <= 1.0 ? storageOptions.HighWaterRatio : 1.0);
        double lowRatio = _configuredLowWaterRatio is > 0.0 and < 1.0
            ? _configuredLowWaterRatio
            : (storageOptions.LowWaterRatio is > 0.0 and < 1.0 ? storageOptions.LowWaterRatio : highRatio);
        if (lowRatio > highRatio)
        {
            lowRatio = highRatio;
        }

        long highWater = (long)Math.Floor(maxBytes * highRatio);
        long lowWater = (long)Math.Floor(maxBytes * lowRatio);
        return (Math.Max(1L, highWater), Math.Max(0L, lowWater));
    }

    private void TryWriteOwnershipMarkerSafe()
    {
        try
        {
            string normalized = StoragePathProtection.NormalizeFullPath(_rootDirectory);
            if (!StoragePathProtection.IsFileSystemRoot(normalized)
                && !StoragePathProtection.IsProtectedPath(normalized, TempStorageRouter.Default.GetProtectedRoots())
                && !StoragePathProtection.HasReparsePointInChain(normalized, normalized))
            {
                StoragePathProtection.WriteOwnershipMarker(normalized, "shader-cache");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Logger.Debug($"Skipped shader disk cache ownership marker at '{_rootDirectory}': {ex.Message}");
        }
    }

    private void AdjustPersistedBytes(long deltaBytes)
    {
        if (deltaBytes == 0L)
        {
            return;
        }

        long effectiveDelta;
        while (true)
        {
            long current = Interlocked.Read(ref _persistedBytes);
            long target = current + deltaBytes;
            if (target < 0L)
            {
                target = 0L;
            }

            if (Interlocked.CompareExchange(ref _persistedBytes, target, current) == current)
            {
                effectiveDelta = target - current;
                break;
            }
        }

        if (effectiveDelta == 0L)
        {
            return;
        }

        bool report;
        lock (_persistedReportLock)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _reportedPersistedBytes += effectiveDelta;
                report = true;
            }
            else
            {
                report = false;
            }
        }

        if (report)
        {
            CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(CacheCategory.Shader, deltaBytes: effectiveDelta);
        }
    }

    private static long GetFileLengthSafe(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0L;
        }
        catch
        {
            return 0L;
        }
    }

    private static void TryTouchAccessTimeQuietly(string path)
    {
        try
        {
            DateTime now = DateTime.UtcNow;
            if (now - File.GetLastAccessTimeUtc(path) > TimeSpan.FromMinutes(2))
            {
                File.SetLastAccessTimeUtc(path, now);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void RecordInvalidationAndDelete(int stripe, long observedVersion, string path)
    {
        Interlocked.Increment(ref _diskInvalidations);
        CacheCoordinatorRegistry.Default.RecordInvalidEntry(CacheCategory.Shader);
        _onInvalidation?.Invoke();
        lock (_writeLocks[stripe])
        {
            if (Interlocked.Read(ref _writeVersions[stripe]) == observedVersion)
            {
                long existingSize = GetFileLengthSafe(path);
                if (TryDeleteFile(path) && existingSize > 0L)
                {
                    AdjustPersistedBytes(-existingSize);
                    Interlocked.Add(ref _reclaimedBytes, existingSize);
                    CacheCoordinatorRegistry.Default.RecordReclaimedBytes(CacheCategory.Shader, bytes: existingSize);
                }
            }
        }
    }

    private void RecordCorruptionAndDelete(int stripe, long observedVersion, string path)
    {
        Interlocked.Increment(ref _diskCorruptions);
        CacheCoordinatorRegistry.Default.RecordInvalidEntry(CacheCategory.Shader);
        _onCorruption?.Invoke();
        lock (_writeLocks[stripe])
        {
            if (Interlocked.Read(ref _writeVersions[stripe]) == observedVersion)
            {
                long existingSize = GetFileLengthSafe(path);
                if (TryDeleteFile(path) && existingSize > 0L)
                {
                    AdjustPersistedBytes(-existingSize);
                    Interlocked.Add(ref _reclaimedBytes, existingSize);
                    CacheCoordinatorRegistry.Default.RecordReclaimedBytes(CacheCategory.Shader, bytes: existingSize);
                }
            }
        }
    }

    private static int GetStripeIndex(ShaderContentDigest keyDigest) =>
        (int)(keyDigest.A & (WriteLockStripes - 1));

    private static ShaderContentDigest ComputeEnvelopeChecksum(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(prefix);
        if (!payload.IsEmpty)
        {
            hasher.AppendData(payload);
        }
        Span<byte> digest = stackalloc byte[ShaderContentDigest.ByteSize];
        hasher.GetHashAndReset(digest);
        return ShaderContentDigest.ReadFrom(digest);
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to delete shader disk cache file '{path}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
        return false;
    }

    private enum ReadFailureKind
    {
        None = 0,
        Invalidation = 1,
        Corruption = 2
    }

    private readonly record struct ArtifactKey(ShaderDiskArtifactKind Kind, ShaderContentDigest KeyDigest);

    private struct PendingKeyState(long latestSequence, int queuedCount)
    {
        internal long LatestSequence = latestSequence;
        internal int QueuedCount = queuedCount;
    }

    private readonly struct WriteCommand
    {
        internal readonly ShaderDiskArtifactKind Kind;
        internal readonly ShaderContentDigest KeyDigest;
        internal readonly ShaderContentDigest InvalidationStampDigest;
        internal readonly byte[] Payload;
        internal readonly long Sequence;
        internal readonly TaskCompletionSource? FlushSignal;

        private WriteCommand(
            ShaderDiskArtifactKind kind,
            ShaderContentDigest keyDigest,
            ShaderContentDigest invalidationStampDigest,
            byte[] payload,
            long sequence,
            TaskCompletionSource? flushSignal)
        {
            Kind = kind;
            KeyDigest = keyDigest;
            InvalidationStampDigest = invalidationStampDigest;
            Payload = payload;
            Sequence = sequence;
            FlushSignal = flushSignal;
        }

        internal static WriteCommand ForArtifact(
            ShaderDiskArtifactKind kind,
            ShaderContentDigest keyDigest,
            ShaderContentDigest invalidationStampDigest,
            byte[] payload,
            long sequence) =>
            new(kind, keyDigest, invalidationStampDigest, payload, sequence, null);

        internal static WriteCommand ForFlush(TaskCompletionSource signal) =>
            new(default, default, default, Array.Empty<byte>(), 0L, signal);
    }
}
