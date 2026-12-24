using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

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
    string? CodeFingerprintOverride = null);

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
    private const int DefaultWriteQueueCapacity = 1024;
    private static readonly TimeSpan DisposeDrainTimeout = TimeSpan.FromSeconds(5);

    private readonly string _rootDirectory;
    private readonly bool _enabled;
    private readonly Action? _onInvalidation;
    private readonly Action? _onCorruption;
    private readonly object[] _writeLocks;
    private readonly long[] _writeVersions;
    private readonly object _pendingSeqLock = new();
    private readonly Dictionary<ArtifactKey, PendingKeyState> _pendingWrites = new();
    private readonly Channel<WriteCommand>? _writeChannel;
    private readonly Task? _writerTask;

    private long _writeSequence;
    private int _disposed;
    private long _diskHits;
    private long _diskMisses;
    private long _diskWrites;
    private long _diskInvalidations;
    private long _diskCorruptions;
    private long _diskWriteErrors;
    private long _diskWriteDrops;

    internal PersistentShaderDiskCache(
        ShaderDiskCacheOptions? options = null,
        Action? onInvalidation = null,
        Action? onCorruption = null)
    {
        var resolved = options ?? new ShaderDiskCacheOptions();
        _rootDirectory = ResolveCacheDirectory(resolved.CacheDirectory);
        _enabled = resolved.Enabled && !string.IsNullOrWhiteSpace(_rootDirectory);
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
            _writeChannel = Channel.CreateBounded<WriteCommand>(new BoundedChannelOptions(DefaultWriteQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
            _writerTask = Task.Run(ProcessWriteQueueAsync);
        }
    }

    internal string RootDirectory => _rootDirectory;
    internal bool Enabled => _enabled;

    internal long DiskHits => Interlocked.Read(ref _diskHits);
    internal long DiskMisses => Interlocked.Read(ref _diskMisses);
    internal long DiskWrites => Interlocked.Read(ref _diskWrites);
    internal long DiskInvalidations => Interlocked.Read(ref _diskInvalidations);
    internal long DiskCorruptions => Interlocked.Read(ref _diskCorruptions);
    internal long DiskWriteErrors => Interlocked.Read(ref _diskWriteErrors);
    internal long DiskWriteDrops => Interlocked.Read(ref _diskWriteDrops);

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
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            Interlocked.Increment(ref _diskMisses);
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
            else
            {
                Interlocked.Increment(ref _diskWriteDrops);
                if (_pendingWrites.TryGetValue(artifactKey, out var state))
                {
                    // Advance LatestSequence so any older queued write for this key is skipped as stale.
                    state.LatestSequence = seq;
                    _pendingWrites[artifactKey] = state;
                }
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
            return TryDeleteFile(path);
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
        if (_writeChannel.Writer.TryWrite(WriteCommand.ForFlush(tcs)))
        {
            return tcs.Task;
        }

        return FlushWithBackpressureAsync(tcs);
    }

    private async Task FlushWithBackpressureAsync(TaskCompletionSource tcs)
    {
        if (_writeChannel == null || _writerTask == null)
        {
            return;
        }

        try
        {
            await _writeChannel.Writer.WriteAsync(WriteCommand.ForFlush(tcs)).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            await _writerTask.ConfigureAwait(false);
            return;
        }

        await tcs.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_writeChannel != null)
        {
            _writeChannel.Writer.TryComplete();
        }

        if (_writerTask != null)
        {
            try
            {
                if (!_writerTask.Wait(DisposeDrainTimeout))
                {
                    Logger.Warning($"Shader disk cache background writer did not finish draining within {DisposeDrainTimeout.TotalSeconds:0.#}s during dispose.");
                }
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

            tempPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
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
            tempPath = null;
            Interlocked.Increment(ref _writeVersions[stripe]);
            Interlocked.Increment(ref _diskWrites);
            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _diskWriteErrors);
            Logger.Warning($"Failed to write shader disk cache entry '{targetPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            if (!string.IsNullOrEmpty(tempPath))
            {
                TryDeleteFile(tempPath);
            }
            return false;
        }
    }

    private void RecordInvalidationAndDelete(int stripe, long observedVersion, string path)
    {
        Interlocked.Increment(ref _diskInvalidations);
        _onInvalidation?.Invoke();
        lock (_writeLocks[stripe])
        {
            if (Interlocked.Read(ref _writeVersions[stripe]) == observedVersion)
            {
                TryDeleteFile(path);
            }
        }
    }

    private void RecordCorruptionAndDelete(int stripe, long observedVersion, string path)
    {
        Interlocked.Increment(ref _diskCorruptions);
        _onCorruption?.Invoke();
        lock (_writeLocks[stripe])
        {
            if (Interlocked.Read(ref _writeVersions[stripe]) == observedVersion)
            {
                TryDeleteFile(path);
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
