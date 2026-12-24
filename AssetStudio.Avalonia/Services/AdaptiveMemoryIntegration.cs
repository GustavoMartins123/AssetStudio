#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services.Preview.Pipeline;

namespace AssetStudio.Avalonia.Services;

internal sealed class AvaloniaAdaptiveMemoryBridge : IDisposable
{
    private const long MinEvaluationIntervalMs = 500L;
    private static readonly object ActiveBridgesGate = new();
    private static readonly List<WeakReference<AvaloniaAdaptiveMemoryBridge>> ActiveBridges = new();

    private sealed class ThumbnailStoreBinding : IDisposable
    {
        private readonly AvaloniaAdaptiveMemoryBridge _owner;
        private readonly WeakReference<MultiLevelThumbnailStore> _storeRef;
        private IDisposable? _participantRegistration;
        private readonly Action<MemoryAdaptiveDirectives>? _onDirectivesUpdated;
        private int _disposed;

        public ThumbnailStoreBinding(
            AvaloniaAdaptiveMemoryBridge owner,
            MultiLevelThumbnailStore store,
            IDisposable participantRegistration,
            Action<MemoryAdaptiveDirectives>? onDirectivesUpdated)
        {
            _owner = owner;
            _storeRef = new WeakReference<MultiLevelThumbnailStore>(store);
            _participantRegistration = participantRegistration;
            _onDirectivesUpdated = onDirectivesUpdated;
        }

        public int GetPendingDiskWriteCount()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return 0;
            }

            return _storeRef.TryGetTarget(out var store) ? Math.Max(0, store.PendingDiskWriteCount) : 0;
        }

        public void NotifyDirectives(MemoryAdaptiveDirectives directives)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                _onDirectivesUpdated?.Invoke(directives);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Warning($"Gallery adaptive directives callback failed: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _owner.UnregisterThumbnailStoreBinding(this);
            Interlocked.Exchange(ref _participantRegistration, null)?.Dispose();
        }
    }

    private readonly object _gate = new();
    private readonly AdaptiveMemoryCoordinator _coordinator;
    private readonly List<IDisposable> _registrations = new();
    private readonly List<ThumbnailStoreBinding> _thumbnailStoreBindings = new();
    private IDisposable? _sharedDevicePoolRegistration;
    private IDisposable? _gpuTelemetryHubRegistration;
    private long _lastEvaluationTickMs = -MinEvaluationIntervalMs;
    private int _evaluationInFlight;
    private int _disposed;

    public AvaloniaAdaptiveMemoryBridge(
        AdaptiveMemoryCoordinator coordinator,
        MemoryBudgetTracker tracker,
        SharedPreviewDevicePool? sharedDevicePool = null,
        Func<IEnumerable<AssetsManager>>? activeManagersProvider = null,
        GpuMemoryTelemetryHub? gpuTelemetryHub = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        ArgumentNullException.ThrowIfNull(tracker);

        _registrations.Add(_coordinator.RegisterRecoveryParticipant(
            new CoreBufferRecoveryParticipant(
                getRetainedPoolBytes: () => tracker.GetSnapshot().PooledBufferRetainedBytes,
                trimReadBufferPool: target => tracker.TrimReadBufferPool(target))));
        _registrations.Add(_coordinator.RegisterRecoveryParticipant(
            CreateLazyShaderSceneCacheParticipant(
                "ShaderPreviewSceneCache.Shared",
                static () => ShaderPreviewSceneCache.Shared,
                clearSharedSegmentCacheOnFullClear: true)));

        if (activeManagersProvider != null)
        {
            _registrations.Add(_coordinator.RegisterRecoveryParticipant(new SessionLruCacheRecoveryParticipant(activeManagersProvider)));
        }

        if (sharedDevicePool != null)
        {
            AttachSharedDevicePool(sharedDevicePool);
        }

        if (gpuTelemetryHub != null)
        {
            AttachGpuMemoryTelemetryHub(gpuTelemetryHub);
        }

        RegisterActiveBridge(this);
    }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal static void TryEvaluateActivePressure(CancellationToken cancellationToken = default)
    {
        _ = TryEvaluateGalleryPressure(cancellationToken);
    }

    internal static MemoryAdaptiveDirectives? TryEvaluateGalleryPressure(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        List<AvaloniaAdaptiveMemoryBridge>? liveBridges = null;
        lock (ActiveBridgesGate)
        {
            for (int i = ActiveBridges.Count - 1; i >= 0; i--)
            {
                if (!ActiveBridges[i].TryGetTarget(out var bridge) || bridge.IsDisposed)
                {
                    ActiveBridges.RemoveAt(i);
                    continue;
                }

                liveBridges ??= new List<AvaloniaAdaptiveMemoryBridge>(ActiveBridges.Count);
                liveBridges.Add(bridge);
            }
        }

        if (liveBridges == null)
        {
            return null;
        }

        MemoryAdaptiveDirectives? mostSevere = null;
        for (int i = 0; i < liveBridges.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return mostSevere;
            }

            var evaluated = liveBridges[i].TryEvaluateThrottled(cancellationToken);
            if (evaluated != null && (mostSevere == null || evaluated.PressureLevel > mostSevere.PressureLevel))
            {
                mostSevere = evaluated;
            }
        }

        return mostSevere;
    }

    internal IDisposable RegisterThumbnailStore(
        MultiLevelThumbnailStore store,
        Action<MemoryAdaptiveDirectives>? onDirectivesUpdated = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        store.AttachMemoryLedger(_coordinator.Ledger);
        var participantReg = _coordinator.RegisterRecoveryParticipant(store.CreateRecoveryParticipant());
        var binding = new ThumbnailStoreBinding(this, store, participantReg, onDirectivesUpdated);
        lock (_gate)
        {
            if (_disposed != 0)
            {
                participantReg.Dispose();
                return binding;
            }

            _thumbnailStoreBindings.Add(binding);
        }

        return binding;
    }

    internal int GetPendingThumbnailWriteCount()
    {
        ThumbnailStoreBinding[] bindings;
        lock (_gate)
        {
            bindings = _thumbnailStoreBindings.Count == 0
                ? Array.Empty<ThumbnailStoreBinding>()
                : _thumbnailStoreBindings.ToArray();
        }

        int total = 0;
        for (int i = 0; i < bindings.Length; i++)
        {
            total += bindings[i].GetPendingDiskWriteCount();
        }

        return total;
    }

    private void UnregisterThumbnailStoreBinding(ThumbnailStoreBinding binding)
    {
        lock (_gate)
        {
            _thumbnailStoreBindings.Remove(binding);
        }
    }

    private MemoryAdaptiveDirectives? TryEvaluateThrottled(CancellationToken cancellationToken)
    {
        if (IsDisposed || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        long nowTick = Environment.TickCount64;
        long previousTick = Volatile.Read(ref _lastEvaluationTickMs);
        if (unchecked(nowTick - previousTick) < MinEvaluationIntervalMs)
        {
            return null;
        }

        if (Interlocked.CompareExchange(ref _evaluationInFlight, 1, 0) != 0)
        {
            return null;
        }

        try
        {
            nowTick = Environment.TickCount64;
            previousTick = Volatile.Read(ref _lastEvaluationTickMs);
            if (IsDisposed || cancellationToken.IsCancellationRequested || unchecked(nowTick - previousTick) < MinEvaluationIntervalMs)
            {
                return null;
            }

            Volatile.Write(ref _lastEvaluationTickMs, nowTick);
            var directives = _coordinator.EvaluateAndApplyPressure(cancellationToken);
            ThumbnailStoreBinding[] bindings;
            lock (_gate)
            {
                bindings = _thumbnailStoreBindings.Count == 0
                    ? Array.Empty<ThumbnailStoreBinding>()
                    : _thumbnailStoreBindings.ToArray();
            }

            for (int i = 0; i < bindings.Length; i++)
            {
                bindings[i].NotifyDirectives(directives);
            }

            return directives;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Logger.Warning($"Adaptive memory evaluation failed: {ex.Message}");
            return null;
        }
        finally
        {
            Volatile.Write(ref _evaluationInFlight, 0);
        }
    }

    private static void RegisterActiveBridge(AvaloniaAdaptiveMemoryBridge bridge)
    {
        lock (ActiveBridgesGate)
        {
            for (int i = ActiveBridges.Count - 1; i >= 0; i--)
            {
                if (!ActiveBridges[i].TryGetTarget(out var existing) || existing.IsDisposed)
                {
                    ActiveBridges.RemoveAt(i);
                }
            }

            ActiveBridges.Add(new WeakReference<AvaloniaAdaptiveMemoryBridge>(bridge));
        }
    }

    private static void UnregisterActiveBridge(AvaloniaAdaptiveMemoryBridge bridge)
    {
        lock (ActiveBridgesGate)
        {
            for (int i = ActiveBridges.Count - 1; i >= 0; i--)
            {
                if (!ActiveBridges[i].TryGetTarget(out var existing) || existing.IsDisposed || ReferenceEquals(existing, bridge))
                {
                    ActiveBridges.RemoveAt(i);
                }
            }
        }
    }

    internal void AttachSharedDevicePool(SharedPreviewDevicePool? sharedDevicePool)
    {
        IDisposable? previous;
        IDisposable? next = null;

        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            previous = _sharedDevicePoolRegistration;
            if (sharedDevicePool != null)
            {
                next = _coordinator.RegisterRecoveryParticipant(
                    new SharedPreviewDevicePoolRecoveryParticipant(
                        isDisposed: () => sharedDevicePool.IsDisposed,
                        trimIdleResources: aggressive => sharedDevicePool.TrimIdleUnreferencedResources(aggressive)));
            }

            _sharedDevicePoolRegistration = next;
        }

        previous?.Dispose();
    }

    internal void AttachGpuMemoryTelemetryHub(GpuMemoryTelemetryHub? hub)
    {
        IDisposable? previous;
        IDisposable? next = null;

        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            previous = _gpuTelemetryHubRegistration;
            if (hub != null)
            {
                next = _coordinator.RegisterRecoveryParticipant(hub.CreateRecoveryParticipant());
            }

            _gpuTelemetryHubRegistration = next;
        }

        previous?.Dispose();
    }

    internal static IMemoryRecoveryParticipant CreateShaderSceneCacheParticipant(
        string name,
        ShaderPreviewSceneCache cache,
        bool clearSharedSegmentCacheOnFullClear = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(cache);
        return new ShaderPreviewSceneCacheRecoveryParticipant(name, () => cache, clearSharedSegmentCacheOnFullClear);
    }

    internal static IMemoryRecoveryParticipant CreateLazyShaderSceneCacheParticipant(
        string name,
        Func<ShaderPreviewSceneCache> cacheProvider,
        bool clearSharedSegmentCacheOnFullClear = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(cacheProvider);
        return new ShaderPreviewSceneCacheRecoveryParticipant(name, cacheProvider, clearSharedSegmentCacheOnFullClear);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        UnregisterActiveBridge(this);

        IDisposable? poolRegistration;
        IDisposable? telemetryHubRegistration;
        IDisposable[] registrations;
        ThumbnailStoreBinding[] bindings;
        lock (_gate)
        {
            poolRegistration = _sharedDevicePoolRegistration;
            _sharedDevicePoolRegistration = null;
            telemetryHubRegistration = _gpuTelemetryHubRegistration;
            _gpuTelemetryHubRegistration = null;
            registrations = _registrations.ToArray();
            _registrations.Clear();
            bindings = _thumbnailStoreBindings.ToArray();
            _thumbnailStoreBindings.Clear();
        }

        for (int i = bindings.Length - 1; i >= 0; i--)
        {
            bindings[i].Dispose();
        }

        telemetryHubRegistration?.Dispose();
        poolRegistration?.Dispose();
        for (int i = registrations.Length - 1; i >= 0; i--)
        {
            registrations[i].Dispose();
        }
    }

    private sealed class CoreBufferRecoveryParticipant : IMemoryRecoveryParticipant
    {
        private readonly Func<long> _getRetainedPoolBytes;
        private readonly Func<long, long> _trimReadBufferPool;

        public CoreBufferRecoveryParticipant(Func<long> getRetainedPoolBytes, Func<long, long> trimReadBufferPool)
        {
            _getRetainedPoolBytes = getRetainedPoolBytes;
            _trimReadBufferPool = trimReadBufferPool;
        }

        public string Name => "CoreTemporaryAndDecompressionBuffers";
        public MemoryBudgetCategory Category => MemoryBudgetCategory.TemporaryBuffers;
        public ResourcePriority Priority => ResourcePriority.BackgroundProcessing;
        public MemoryRecoveryAction SupportedActions =>
            MemoryRecoveryAction.ShrinkUnusedCaches
            | MemoryRecoveryAction.DiscardExpiredEntries
            | MemoryRecoveryAction.MigrateTempBuffersToDiskSpill;

        public MemoryRecoveryResult ExecuteRecovery(MemoryRecoveryContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            double retentionFactor = double.IsFinite(context.CacheRetentionFactor)
                ? Math.Clamp(context.CacheRetentionFactor, 0.0, 1.0)
                : 1.0;

            long poolBefore = Math.Max(0L, _getRetainedPoolBytes());
            long poolTarget = retentionFactor <= 0.0
                ? 0L
                : (long)Math.Floor(poolBefore * retentionFactor);
            long reclaimedBytes = _trimReadBufferPool(poolTarget);

            if (retentionFactor < 1.0 || context.PressureLevel == MemoryPressureLevel.Critical)
            {
                long blockCacheTarget = retentionFactor <= 0.0 || context.PressureLevel == MemoryPressureLevel.Critical
                    ? 0L
                    : (long)Math.Floor(Math.Max(0L, UnityFsBlockStream.GlobalMaxCachedBytes) * retentionFactor);
                long freedBlockBytes = UnityFsBlockStream.TrimGlobalCache(blockCacheTarget);
                reclaimedBytes = SaturatingAdd(reclaimedBytes, freedBlockBytes);
            }

            if (context.PressureLevel is MemoryPressureLevel.Elevated or MemoryPressureLevel.Critical)
            {
                BigArrayPool<byte>.TrimLargeBuffers();
                BigArrayPool<System.Numerics.Vector4>.TrimLargeBuffers();
                BigArrayPool<float>.TrimLargeBuffers();
                BigArrayPool<uint>.TrimLargeBuffers();
            }

            if (context.PressureLevel == MemoryPressureLevel.Critical)
            {
                AssetsManager.TrimGlobalCaches();
            }

            return new MemoryRecoveryResult(reclaimedBytes, ItemsEvicted: 0, SkippedPinnedItems: 0, SpilledToDisk: false);
        }
    }

    private sealed class ShaderPreviewSceneCacheRecoveryParticipant : IMemoryRecoveryParticipant
    {
        private readonly Func<ShaderPreviewSceneCache> _cacheProvider;
        private readonly bool _clearSharedSegmentCacheOnFullClear;

        public ShaderPreviewSceneCacheRecoveryParticipant(
            string name,
            Func<ShaderPreviewSceneCache> cacheProvider,
            bool clearSharedSegmentCacheOnFullClear)
        {
            Name = name;
            _cacheProvider = cacheProvider;
            _clearSharedSegmentCacheOnFullClear = clearSharedSegmentCacheOnFullClear;
        }

        public string Name { get; }
        public MemoryBudgetCategory Category => MemoryBudgetCategory.Shaders;
        public ResourcePriority Priority => ResourcePriority.ForegroundPreview;
        public MemoryRecoveryAction SupportedActions =>
            MemoryRecoveryAction.DiscardExpiredEntries
            | MemoryRecoveryAction.ShrinkUnusedCaches
            | MemoryRecoveryAction.UnloadInactivePreviews;

        public MemoryRecoveryResult ExecuteRecovery(MemoryRecoveryContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            double retentionFactor = double.IsFinite(context.CacheRetentionFactor)
                ? Math.Clamp(context.CacheRetentionFactor, 0.0, 1.0)
                : 1.0;

            long reclaimedBytes = _cacheProvider().TrimToFraction(retentionFactor, out int itemsEvicted);
            if (_clearSharedSegmentCacheOnFullClear
                && context.PressureLevel == MemoryPressureLevel.Critical
                && retentionFactor <= 0.0)
            {
                SerializedShaderPreview.ClearSharedSegmentCache();
            }

            return new MemoryRecoveryResult(reclaimedBytes, itemsEvicted, SkippedPinnedItems: 0, SpilledToDisk: false);
        }
    }

    private sealed class SharedPreviewDevicePoolRecoveryParticipant : IMemoryRecoveryParticipant
    {
        private readonly Func<bool> _isDisposed;
        private readonly Func<bool, MemoryRecoveryResult> _trimIdleResources;

        public SharedPreviewDevicePoolRecoveryParticipant(
            Func<bool> isDisposed,
            Func<bool, MemoryRecoveryResult> trimIdleResources)
        {
            _isDisposed = isDisposed;
            _trimIdleResources = trimIdleResources;
        }

        public string Name => "SharedPreviewDevicePool";
        public MemoryBudgetCategory Category => MemoryBudgetCategory.GraphicsResources;
        public ResourcePriority Priority => ResourcePriority.VisibleScene;
        public MemoryRecoveryAction SupportedActions => MemoryRecoveryAction.RemoveUnreferencedGraphicsResources;

        public MemoryRecoveryResult ExecuteRecovery(MemoryRecoveryContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (_isDisposed())
            {
                return new MemoryRecoveryResult(0L, 0, 0, SpilledToDisk: false);
            }

            bool aggressive = context.PressureLevel == MemoryPressureLevel.Critical;
            return _trimIdleResources(aggressive);
        }
    }

    private sealed class SessionLruCacheRecoveryParticipant : IMemoryRecoveryParticipant
    {
        private readonly Func<IEnumerable<AssetsManager>> _activeManagersProvider;

        public SessionLruCacheRecoveryParticipant(Func<IEnumerable<AssetsManager>> activeManagersProvider)
        {
            _activeManagersProvider = activeManagersProvider;
        }

        public string Name => "ActiveSessionAssetLruCaches";
        public MemoryBudgetCategory Category => MemoryBudgetCategory.MaterializedObjects;
        public ResourcePriority Priority => ResourcePriority.BackgroundProcessing;
        public MemoryRecoveryAction SupportedActions =>
            MemoryRecoveryAction.ShrinkUnusedCaches | MemoryRecoveryAction.DeferUnnecessaryMaterializations;

        public MemoryRecoveryResult ExecuteRecovery(MemoryRecoveryContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            var managers = _activeManagersProvider();
            if (managers == null)
            {
                return new MemoryRecoveryResult(0L, 0, 0, SpilledToDisk: false);
            }

            var visited = new HashSet<AssetsManager>(ReferenceEqualityComparer.Instance);
            long totalReclaimedBytes = 0L;
            int totalItemsEvicted = 0;
            int totalSkippedPinned = 0;

            foreach (var manager in managers)
            {
                if (manager == null || !visited.Add(manager))
                {
                    continue;
                }

                long bytesBefore = Math.Max(0L, manager.LruCache.EstimatedBytes);
                int evicted = manager.LruCache.TrimUnpinnedToFraction(context.CacheRetentionFactor);
                long bytesAfter = Math.Max(0L, manager.LruCache.EstimatedBytes);
                long delta = Math.Max(0L, bytesBefore - bytesAfter);
                if (context.PressureLevel is MemoryPressureLevel.Elevated or MemoryPressureLevel.Critical)
                {
                    long metadataFreed = manager.TrimSessionMetadataCaches();
                    delta = SaturatingAdd(delta, metadataFreed);
                }
                totalReclaimedBytes = SaturatingAdd(totalReclaimedBytes, delta);
                totalItemsEvicted += evicted;
                totalSkippedPinned += Math.Max(0, manager.LruCache.PinnedCount);
            }

            return new MemoryRecoveryResult(totalReclaimedBytes, totalItemsEvicted, totalSkippedPinned, SpilledToDisk: false);
        }
    }

    private static long SaturatingAdd(long current, long delta) =>
        delta <= 0L ? current : (current > long.MaxValue - delta ? long.MaxValue : current + delta);
}
