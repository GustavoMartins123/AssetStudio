using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Caching;

namespace AssetStudio.Avalonia.Services.Shaders.Caching;

/// <summary>
/// Non-owning interface over shared shader artifact caches, disk persistence, and telemetry.
/// </summary>
internal interface IShaderArtifactShareHub
{
    string CodeFingerprint { get; }
    ShaderPipelineTelemetryRecorder Telemetry { get; }
    string DiskCacheDirectory { get; }
    bool DiskCacheEnabled { get; }
    long DiskHits { get; }
    long DiskMisses { get; }
    long DiskInvalidations { get; }
    long DiskCorruptions { get; }

    SingleFlightCache<TKey, TValue> GetOrCreateCache<TKey, TValue>(
        string slotName,
        long maxApproximateBytes = 0) where TKey : notnull;

    SingleFlightCache<ShaderTranslationCacheKey, ImmutableArray<byte>> SpirVTranslations { get; }

    ImmutableArray<byte> GetOrTranslateSpirV(
        ShaderTranslationCacheKey key,
        ShaderCacheInvalidationStamp stamp,
        ShaderPipelineStage stage,
        Func<byte[]> translate,
        Func<ReadOnlySpan<byte>, bool>? validateLoadedFromDisk,
        out bool wasMemoryHit,
        out bool wasDiskHit,
        out bool wasCoalesced);

    ImmutableArray<byte> GetOrTranslateSpirV(
        ShaderTranslationCacheKey key,
        ShaderCacheInvalidationStamp stamp,
        ShaderPipelineStage stage,
        Func<byte[]> translate,
        Func<ReadOnlySpan<byte>, bool>? validateLoadedFromDisk = null);

    TValue GetOrLoadOrComputeArtifact<TKey, TValue>(
        string slotName,
        TKey key,
        ShaderDiskArtifactKind diskKind,
        ShaderContentDigest diskKeyDigest,
        ShaderContentDigest invalidationStampDigest,
        Func<ReadOnlyMemory<byte>, (bool Ok, TValue Value)> deserialize,
        Func<TValue, byte[]> serialize,
        Func<TValue> compute,
        Func<TValue, long>? sizeEstimator,
        ShaderPipelineStage stage,
        out bool wasMemoryHit,
        out bool wasDiskHit,
        out bool wasCoalesced,
        long maxApproximateBytes = 0) where TKey : notnull;

    bool GetOrCheckDxbcActiveTime(
        ShaderContentDigest digest,
        int slot,
        int register,
        Func<(bool ShouldCache, bool Value)> check);

    bool TryReadDiskArtifact(
        ShaderDiskArtifactKind kind,
        ShaderContentDigest keyDigest,
        ShaderContentDigest invalidationStampDigest,
        out byte[] payload);

    void QueueWriteDiskArtifact(
        ShaderDiskArtifactKind kind,
        ShaderContentDigest keyDigest,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlyMemory<byte> payload);

    void WriteDiskArtifactSynchronous(
        ShaderDiskArtifactKind kind,
        ShaderContentDigest keyDigest,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlyMemory<byte> payload);

    bool TryReadNamedDiskBlob(
        string blobName,
        ShaderContentDigest invalidationStampDigest,
        out byte[] payload);

    void QueueWriteNamedDiskBlob(
        string blobName,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlyMemory<byte> payload);

    void WriteNamedDiskBlobSynchronous(
        string blobName,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlyMemory<byte> payload);

    bool TryDeleteDiskArtifact(ShaderDiskArtifactKind kind, ShaderContentDigest keyDigest);

    void FlushDiskCache();

    Task FlushDiskCacheAsync(CancellationToken cancellationToken = default);

    void ClearMemoryCaches();
}

/// <summary>
/// Central hub sharing named single-flight shader artifact caches, disk-backed SPIR-V
/// translations, persistent blobs, and pipeline telemetry across backends.
/// </summary>
internal sealed class ShaderArtifactShareHub : IShaderArtifactShareHub, ICacheParticipant, IDisposable
{
    internal const string DefaultDxilReflectorVersion = "dxil-reflect-v1";
    private const string DxbcActiveTimeSlotName = "dxbc.active_time";

    private static readonly Lazy<ShaderArtifactShareHub> DefaultLazy = new(
        static () => new ShaderArtifactShareHub(new ShaderDiskCacheOptions()),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly ConcurrentDictionary<string, CacheSlot> _namedCaches = new(StringComparer.Ordinal);
    private IDisposable? _registryHandle;

    internal static ShaderArtifactShareHub Default => DefaultLazy.Value;

    internal static ShaderArtifactShareHub? TryGetDefaultIfCreated() =>
        DefaultLazy.IsValueCreated ? DefaultLazy.Value : null;

    internal ShaderArtifactShareHub(
        ShaderDiskCacheOptions? options = null,
        long? spirVTranslationBudgetBytes = null)
    {
        long resolvedBudget = spirVTranslationBudgetBytes ?? 0L;
        if (resolvedBudget < 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(spirVTranslationBudgetBytes), "Byte budget cannot be negative.");
        }

        var resolved = options ?? new ShaderDiskCacheOptions();
        CodeFingerprint = ShaderCacheCodeFingerprint.Resolve(resolved.CodeFingerprintOverride);
        Telemetry = new ShaderPipelineTelemetryRecorder();
        DiskCache = new PersistentShaderDiskCache(
            resolved,
            onInvalidation: Telemetry.RecordDiskInvalidation,
            onCorruption: Telemetry.RecordDiskCorruption);

        SpirVTranslations = new SingleFlightCache<ShaderTranslationCacheKey, ImmutableArray<byte>>(resolvedBudget);
        _registryHandle = CacheCoordinatorRegistry.Default.Register(this);
    }

    public string Name => "ShaderArtifactShareHub";
    public CacheCategory Category => CacheCategory.Shader;
    public CacheStorageTier Tier => CacheStorageTier.Memory;

    internal PersistentShaderDiskCache DiskCache { get; }

    public string CodeFingerprint { get; }
    public ShaderPipelineTelemetryRecorder Telemetry { get; }
    public string DiskCacheDirectory => DiskCache.RootDirectory;
    public bool DiskCacheEnabled => DiskCache.Enabled;
    public long DiskHits => DiskCache.DiskHits;
    public long DiskMisses => DiskCache.DiskMisses;
    public long DiskInvalidations => DiskCache.DiskInvalidations;
    public long DiskCorruptions => DiskCache.DiskCorruptions;
    public SingleFlightCache<ShaderTranslationCacheKey, ImmutableArray<byte>> SpirVTranslations { get; }

    internal static ShaderArtifactShareHub CreateIsolated(
        ShaderDiskCacheOptions options,
        long? spirVTranslationBudgetBytes = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new ShaderArtifactShareHub(options, spirVTranslationBudgetBytes);
    }

    internal static void ClearDefaultMemoryCaches()
    {
        if (DefaultLazy.IsValueCreated)
        {
            DefaultLazy.Value.ClearMemoryCaches();
        }
    }

    internal static void FlushDefault()
    {
        if (DefaultLazy.IsValueCreated)
        {
            DefaultLazy.Value.FlushDiskCache();
        }
    }

    public SingleFlightCache<TKey, TValue> GetOrCreateCache<TKey, TValue>(
        string slotName,
        long maxApproximateBytes = 0) where TKey : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slotName);
        if (maxApproximateBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxApproximateBytes), "Byte budget cannot be negative.");
        }

        CacheSlot slot = _namedCaches.GetOrAdd(
            slotName,
            _ =>
            {
                var cache = new SingleFlightCache<TKey, TValue>(maxApproximateBytes);
                return new CacheSlot(cache, cache.Clear, cache.TrimToFraction);
            });

        if (slot.Cache is SingleFlightCache<TKey, TValue> typed)
        {
            return typed;
        }

        throw new InvalidOperationException(
            $"Shader cache slot '{slotName}' is already registered with type '{slot.Cache.GetType().Name}', not '{typeof(SingleFlightCache<TKey, TValue>).Name}'.");
    }

    public ImmutableArray<byte> GetOrTranslateSpirV(
        ShaderTranslationCacheKey key,
        ShaderCacheInvalidationStamp stamp,
        ShaderPipelineStage stage,
        Func<byte[]> translate,
        Func<ReadOnlySpan<byte>, bool>? validateLoadedFromDisk = null) =>
        GetOrTranslateSpirV(key, stamp, stage, translate, validateLoadedFromDisk, out _, out _, out _);

    public ImmutableArray<byte> GetOrTranslateSpirV(
        ShaderTranslationCacheKey key,
        ShaderCacheInvalidationStamp stamp,
        ShaderPipelineStage stage,
        Func<byte[]> translate,
        Func<ReadOnlySpan<byte>, bool>? validateLoadedFromDisk,
        out bool wasMemoryHit,
        out bool wasDiskHit,
        out bool wasCoalesced)
    {
        ArgumentNullException.ThrowIfNull(translate);
        long start = Stopwatch.GetTimestamp();
        ShaderContentDigest invalidationStampDigest = stamp.ComputeDigest();
        bool loadedFromDisk = false;

        ImmutableArray<byte> result = SpirVTranslations.GetOrAdd(
            key,
            k =>
            {
                ShaderContentDigest keyDigest = k.ComputeDigest();
                if (DiskCache.TryRead(ShaderDiskArtifactKind.SpirVTranslation, keyDigest, invalidationStampDigest, out byte[] diskBytes))
                {
                    if (validateLoadedFromDisk == null || TryValidateQuietly(diskBytes, validateLoadedFromDisk))
                    {
                        loadedFromDisk = true;
                        return ImmutableCollectionsMarshal.AsImmutableArray(diskBytes);
                    }

                    Telemetry.RecordDiskCorruption();
                    DiskCache.TryDelete(ShaderDiskArtifactKind.SpirVTranslation, keyDigest);
                }

                byte[] produced = translate();
                ArgumentNullException.ThrowIfNull(produced);
                DiskCache.QueueWrite(ShaderDiskArtifactKind.SpirVTranslation, keyDigest, invalidationStampDigest, produced);
                return ImmutableArray.Create(produced);
            },
            out wasMemoryHit,
            out wasCoalesced,
            static bytes => bytes.IsDefault ? 0L : bytes.Length);

        wasDiskHit = loadedFromDisk;
        Telemetry.RecordStage(
            stage,
            Stopwatch.GetTimestamp() - start,
            cacheHit: wasMemoryHit,
            diskHit: wasDiskHit,
            coalesced: wasCoalesced);
        return result;
    }

    public TValue GetOrLoadOrComputeArtifact<TKey, TValue>(
        string slotName,
        TKey key,
        ShaderDiskArtifactKind diskKind,
        ShaderContentDigest diskKeyDigest,
        ShaderContentDigest invalidationStampDigest,
        Func<ReadOnlyMemory<byte>, (bool Ok, TValue Value)> deserialize,
        Func<TValue, byte[]> serialize,
        Func<TValue> compute,
        Func<TValue, long>? sizeEstimator,
        ShaderPipelineStage stage,
        out bool wasMemoryHit,
        out bool wasDiskHit,
        out bool wasCoalesced,
        long maxApproximateBytes = 0) where TKey : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slotName);
        ArgumentNullException.ThrowIfNull(deserialize);
        ArgumentNullException.ThrowIfNull(serialize);
        ArgumentNullException.ThrowIfNull(compute);

        SingleFlightCache<TKey, TValue> cache = GetOrCreateCache<TKey, TValue>(slotName, maxApproximateBytes);
        long start = Stopwatch.GetTimestamp();
        bool loadedFromDisk = false;

        TValue result = cache.GetOrAdd(
            key,
            _ =>
            {
                if (DiskCache.TryRead(diskKind, diskKeyDigest, invalidationStampDigest, out byte[] diskBytes))
                {
                    var (ok, deserialized) = TryDeserializeQuietly(diskBytes, deserialize);
                    if (ok)
                    {
                        loadedFromDisk = true;
                        return deserialized;
                    }

                    Telemetry.RecordDiskCorruption();
                    DiskCache.TryDelete(diskKind, diskKeyDigest);
                }

                TValue produced = compute();
                byte[] serialized = serialize(produced);
                ArgumentNullException.ThrowIfNull(serialized);
                DiskCache.QueueWrite(diskKind, diskKeyDigest, invalidationStampDigest, serialized);
                return produced;
            },
            out wasMemoryHit,
            out wasCoalesced,
            sizeEstimator);

        wasDiskHit = loadedFromDisk;
        Telemetry.RecordStage(
            stage,
            Stopwatch.GetTimestamp() - start,
            cacheHit: wasMemoryHit,
            diskHit: wasDiskHit,
            coalesced: wasCoalesced);
        return result;
    }

    public bool GetOrCheckDxbcActiveTime(
        ShaderContentDigest digest,
        int slot,
        int register,
        Func<(bool ShouldCache, bool Value)> check)
    {
        if (slot < 0 || register < 0)
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(check);
        var cache = GetOrCreateCache<(ShaderContentDigest Digest, int Slot, int Register), bool>(DxbcActiveTimeSlotName);
        var key = (digest, slot, register);
        if (cache.TryGet(key, out bool cached))
        {
            return cached;
        }

        return cache.GetOrAddConditional(key, _ => check(), out _, out _);
    }

    public bool TryReadDiskArtifact(
        ShaderDiskArtifactKind kind,
        ShaderContentDigest keyDigest,
        ShaderContentDigest invalidationStampDigest,
        out byte[] payload) =>
        DiskCache.TryRead(kind, keyDigest, invalidationStampDigest, out payload);

    public void QueueWriteDiskArtifact(
        ShaderDiskArtifactKind kind,
        ShaderContentDigest keyDigest,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlyMemory<byte> payload) =>
        DiskCache.QueueWrite(kind, keyDigest, invalidationStampDigest, payload);

    public void WriteDiskArtifactSynchronous(
        ShaderDiskArtifactKind kind,
        ShaderContentDigest keyDigest,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlyMemory<byte> payload) =>
        DiskCache.WriteSynchronous(kind, keyDigest, invalidationStampDigest, payload.Span);

    public bool TryReadNamedDiskBlob(
        string blobName,
        ShaderContentDigest invalidationStampDigest,
        out byte[] payload) =>
        DiskCache.TryReadNamedBlob(blobName, invalidationStampDigest, out payload);

    public void QueueWriteNamedDiskBlob(
        string blobName,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlyMemory<byte> payload) =>
        DiskCache.QueueWriteNamedBlob(blobName, invalidationStampDigest, payload);

    public void WriteNamedDiskBlobSynchronous(
        string blobName,
        ShaderContentDigest invalidationStampDigest,
        ReadOnlyMemory<byte> payload) =>
        DiskCache.WriteNamedBlobSynchronous(blobName, invalidationStampDigest, payload.Span);

    public bool TryDeleteDiskArtifact(ShaderDiskArtifactKind kind, ShaderContentDigest keyDigest) =>
        DiskCache.TryDelete(kind, keyDigest);

    public void FlushDiskCache() => DiskCache.Flush();

    public Task FlushDiskCacheAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        Task flushTask = DiskCache.FlushAsync();
        return cancellationToken.CanBeCanceled ? flushTask.WaitAsync(cancellationToken) : flushTask;
    }

    public void ClearMemoryCaches()
    {
        SpirVTranslations.Clear();
        foreach (CacheSlot slot in _namedCaches.Values)
        {
            slot.Clear();
        }
    }

    public CacheMetricsSnapshot CaptureMetrics() => default;

    public int InvalidateBySource(string sourceKey) => 0;

    public int InvalidateByProject(string projectKey) => 0;

    public long TrimToFraction(double retainFraction)
    {
        long reclaimed = SpirVTranslations.TrimToFraction(retainFraction);
        foreach (CacheSlot slot in _namedCaches.Values)
        {
            reclaimed += slot.Trim(retainFraction);
        }
        return reclaimed;
    }

    public void Dispose()
    {
        IDisposable? handle = Interlocked.Exchange(ref _registryHandle, null);
        handle?.Dispose();
        DiskCache.Dispose();
    }

    private static bool TryValidateQuietly(byte[] bytes, Func<ReadOnlySpan<byte>, bool> validate)
    {
        try
        {
            return validate(bytes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FormatException or ArgumentException)
        {
            string summary = global::AssetStudio.DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            global::AssetStudio.Logger.Warning(
                $"Cached SPIR-V failed validation and will be re-translated: {summary}");
            return false;
        }
    }

    private static (bool Ok, TValue Value) TryDeserializeQuietly<TValue>(
        byte[] bytes,
        Func<ReadOnlyMemory<byte>, (bool Ok, TValue Value)> deserialize)
    {
        try
        {
            return deserialize(bytes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FormatException or ArgumentException)
        {
            string summary = global::AssetStudio.DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            global::AssetStudio.Logger.Warning(
                $"Cached shader artifact failed deserialization and will be recomputed: {summary}");
            return (false, default!);
        }
    }

    private sealed record CacheSlot(object Cache, Action Clear, Func<double, long> Trim);
}
