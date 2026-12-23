#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

internal sealed class GpuMemoryTelemetryHub : IDisposable
{
    private readonly record struct AdapterHeapKey(
        bool HasAdapterLuid,
        long AdapterLuid,
        GpuBackendKind BackendKind,
        string AdapterName);

    private readonly record struct AdapterHeapAggregate(
        long Budget,
        long Usage,
        long DedicatedBudget,
        long DedicatedUsage,
        long SharedUsage,
        long UmaOverlapBytes,
        long DedupAvoidedBytes,
        bool IsUma);

    private sealed class DeviceRegistration
    {
        public DeviceRegistration(long id, string deviceId, IShaderPreviewDevice device, Func<bool>? canTrim)
        {
            Id = id;
            DeviceId = deviceId;
            DeviceRef = new WeakReference<IShaderPreviewDevice>(device);
            CanTrim = canTrim;
        }

        public long Id { get; }
        public string DeviceId { get; }
        public WeakReference<IShaderPreviewDevice> DeviceRef { get; }
        public Func<bool>? CanTrim { get; }
    }

    private sealed class RegistrationLease : IDisposable
    {
        private GpuMemoryTelemetryHub? _hub;
        private readonly long _registrationId;
        private int _disposed;

        public RegistrationLease(GpuMemoryTelemetryHub hub, long registrationId)
        {
            _hub = hub;
            _registrationId = registrationId;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Interlocked.Exchange(ref _hub, null)?.Unregister(_registrationId);
        }
    }

    private readonly object _gate = new();
    private readonly List<DeviceRegistration> _registrations = new();
    private readonly TimeProvider _timeProvider;
    private long _nextRegistrationId;
    private int _disposed;

    public GpuMemoryTelemetryHub(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int RegisteredDeviceCount
    {
        get
        {
            lock (_gate)
            {
                PruneDeadEntriesLocked();
                return _registrations.Count;
            }
        }
    }

    public IDisposable RegisterDevice(string deviceId, IShaderPreviewDevice device, Func<bool>? canTrim = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentNullException.ThrowIfNull(device);

        long id;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return NoOpLease.Instance;
            }

            PruneDeadEntriesLocked();
            id = ++_nextRegistrationId;
            _registrations.Add(new DeviceRegistration(id, deviceId, device, canTrim));
        }

        return new RegistrationLease(this, id);
    }

    public GpuAggregatedMemoryReport CaptureAggregatedReport()
    {
        var now = _timeProvider.GetUtcNow();
        var liveDevices = SnapshotLiveDevices();
        if (liveDevices.Count == 0)
        {
            return new GpuAggregatedMemoryReport(
                EffectiveBudgetBytes: null,
                EffectiveUsageBytes: null,
                AnyUnifiedMemory: false,
                DedicatedBudgetBytes: 0L,
                DedicatedUsageBytes: 0L,
                SharedHostUsageBytes: 0L,
                UmaOverlapAvoidedBytes: 0L,
                Categories: default,
                Devices: Array.Empty<GpuDeviceMemorySnapshot>(),
                CapturedUtc: now);
        }

        var snapshots = new List<GpuDeviceMemorySnapshot>(liveDevices.Count);
        var heapStats = new Dictionary<AdapterHeapKey, AdapterHeapAggregate>();
        GpuMemoryCategoryBreakdown totalCategories = default;
        bool anyUma = false;

        for (int i = 0; i < liveDevices.Count; i++)
        {
            var (deviceId, device, _) = liveDevices[i];
            GpuMemoryBudgetInfo budget;
            GpuMemoryCategoryBreakdown categories = default;
            GpuFragmentationMetrics fragmentation = default;

            try
            {
                using var scope = device.EnterContextScope();
                try
                {
                    budget = device.QueryMemoryBudget();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not ObjectDisposedException)
                {
                    budget = GpuMemoryBudgetInfo.Unavailable(device.BackendName, PreviewMemoryMetrics.MapGpuBackendKind(device.BackendKind), now);
                }

                try
                {
                    categories = CaptureDetailedWithFallback(device);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not ObjectDisposedException)
                {
                    categories = default;
                }

                try
                {
                    fragmentation = device.QueryFragmentationMetrics();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not ObjectDisposedException)
                {
                    fragmentation = default;
                }
            }
            catch (ObjectDisposedException)
            {
                continue;
            }
            catch
            {
                budget = GpuMemoryBudgetInfo.Unavailable(device.BackendName, PreviewMemoryMetrics.MapGpuBackendKind(device.BackendKind), now);
            }

            snapshots.Add(new GpuDeviceMemorySnapshot(deviceId, budget, categories, fragmentation, now));
            totalCategories = totalCategories.Combine(in categories);

            bool isUma = budget.IsUnifiedMemory;
            if (isUma)
            {
                anyUma = true;
            }

            var heapKey = budget.AdapterLuid != 0L
                ? new AdapterHeapKey(true, budget.AdapterLuid, GpuBackendKind.Unknown, string.Empty)
                : new AdapterHeapKey(
                    false,
                    0L,
                    budget.BackendKind,
                    string.IsNullOrWhiteSpace(budget.AdapterName) ? deviceId : budget.AdapterName);

            long entryBudget = Math.Max(0L, budget.EffectiveBudgetBytes);
            long entryUsage = Math.Max(0L, budget.EffectiveUsageBytes);
            long entryDedicatedBudget = isUma
                ? 0L
                : (budget.LocalBudgetBytes > 0L ? budget.LocalBudgetBytes : Math.Max(0L, budget.DedicatedVideoMemoryBytes));
            long entryDedicatedUsage = isUma ? 0L : Math.Max(0L, budget.LocalUsageBytes);
            long entrySharedUsage = isUma ? entryUsage : Math.Max(0L, budget.NonLocalUsageBytes);
            long entryUmaOverlap = isUma ? Math.Max(0L, budget.SystemRamOverlapBytes) : 0L;

            if (heapStats.TryGetValue(heapKey, out var existing))
            {
                bool combinedUma = existing.IsUma || isUma;
                long dedupAvoided = existing.DedupAvoidedBytes;
                if (combinedUma)
                {
                    dedupAvoided = SaturatingAdd(dedupAvoided, Math.Min(existing.SharedUsage, entrySharedUsage));
                }

                heapStats[heapKey] = new AdapterHeapAggregate(
                    Budget: Math.Max(existing.Budget, entryBudget),
                    Usage: Math.Max(existing.Usage, entryUsage),
                    DedicatedBudget: combinedUma ? 0L : Math.Max(existing.DedicatedBudget, entryDedicatedBudget),
                    DedicatedUsage: combinedUma ? 0L : Math.Max(existing.DedicatedUsage, entryDedicatedUsage),
                    SharedUsage: Math.Max(existing.SharedUsage, entrySharedUsage),
                    UmaOverlapBytes: Math.Max(existing.UmaOverlapBytes, entryUmaOverlap),
                    DedupAvoidedBytes: dedupAvoided,
                    IsUma: combinedUma);
            }
            else
            {
                heapStats[heapKey] = new AdapterHeapAggregate(
                    Budget: entryBudget,
                    Usage: entryUsage,
                    DedicatedBudget: entryDedicatedBudget,
                    DedicatedUsage: entryDedicatedUsage,
                    SharedUsage: entrySharedUsage,
                    UmaOverlapBytes: entryUmaOverlap,
                    DedupAvoidedBytes: 0L,
                    IsUma: isUma);
            }
        }

        long totalBudget = 0L;
        long totalUsage = 0L;
        long totalDedicatedBudget = 0L;
        long totalDedicatedUsage = 0L;
        long totalSharedHostUsage = 0L;
        long umaOverlapAvoidedBytes = 0L;
        bool hasAnyBudget = false;
        bool hasAnyUsage = false;

        foreach (var entry in heapStats.Values)
        {
            if (entry.Budget > 0L)
            {
                hasAnyBudget = true;
                totalBudget = SaturatingAdd(totalBudget, entry.Budget);
            }

            if (entry.Usage > 0L)
            {
                hasAnyUsage = true;
                totalUsage = SaturatingAdd(totalUsage, entry.Usage);
            }

            totalDedicatedBudget = SaturatingAdd(totalDedicatedBudget, entry.DedicatedBudget);
            totalDedicatedUsage = SaturatingAdd(totalDedicatedUsage, entry.DedicatedUsage);
            totalSharedHostUsage = SaturatingAdd(totalSharedHostUsage, entry.SharedUsage);
            if (entry.IsUma)
            {
                umaOverlapAvoidedBytes = SaturatingAdd(umaOverlapAvoidedBytes, entry.UmaOverlapBytes);
                umaOverlapAvoidedBytes = SaturatingAdd(umaOverlapAvoidedBytes, entry.DedupAvoidedBytes);
            }
        }

        long? effectiveBudget = hasAnyBudget ? totalBudget : null;
        long? effectiveUsage = hasAnyUsage ? totalUsage : (totalCategories.TotalTrackedDeviceBytes > 0L ? totalCategories.TotalTrackedDeviceBytes : null);

        return new GpuAggregatedMemoryReport(
            EffectiveBudgetBytes: effectiveBudget,
            EffectiveUsageBytes: effectiveUsage,
            AnyUnifiedMemory: anyUma,
            DedicatedBudgetBytes: totalDedicatedBudget,
            DedicatedUsageBytes: totalDedicatedUsage,
            SharedHostUsageBytes: totalSharedHostUsage,
            UmaOverlapAvoidedBytes: umaOverlapAvoidedBytes,
            Categories: totalCategories,
            Devices: snapshots,
            CapturedUtc: now);
    }

    public GpuMemoryTrimResult TrimAllDevices(GpuMemoryTrimLevel level = GpuMemoryTrimLevel.Idle)
    {
        var liveDevices = SnapshotLiveDevices();
        GpuMemoryTrimResult combined = default;

        for (int i = 0; i < liveDevices.Count; i++)
        {
            var (deviceId, device, canTrim) = liveDevices[i];
            if (canTrim != null)
            {
                bool allowed;
                try
                {
                    allowed = canTrim();
                }
                catch
                {
                    allowed = false;
                }

                if (!allowed)
                {
                    continue;
                }
            }

            try
            {
                using var scope = device.EnterContextScope();
                var trimmed = device.TrimUnusedMemory(level);
                combined = combined.Combine(in trimmed);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Warning($"GPU memory trim failed for device '{deviceId}' ({device.BackendName}): {ex.Message}");
            }
        }

        return combined;
    }

    public IMemoryRecoveryParticipant CreateRecoveryParticipant() =>
        new GpuTelemetryHubRecoveryParticipant(this);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            _registrations.Clear();
        }
    }

    private void Unregister(long registrationId)
    {
        lock (_gate)
        {
            for (int i = _registrations.Count - 1; i >= 0; i--)
            {
                if (_registrations[i].Id == registrationId)
                {
                    _registrations.RemoveAt(i);
                    break;
                }
            }
        }
    }

    private List<(string DeviceId, IShaderPreviewDevice Device, Func<bool>? CanTrim)> SnapshotLiveDevices()
    {
        lock (_gate)
        {
            var live = new List<(string DeviceId, IShaderPreviewDevice Device, Func<bool>? CanTrim)>(_registrations.Count);
            for (int i = _registrations.Count - 1; i >= 0; i--)
            {
                var entry = _registrations[i];
                if (!entry.DeviceRef.TryGetTarget(out var device))
                {
                    _registrations.RemoveAt(i);
                    continue;
                }

                live.Add((entry.DeviceId, device, entry.CanTrim));
            }

            live.Reverse();
            return live;
        }
    }

    private void PruneDeadEntriesLocked()
    {
        for (int i = _registrations.Count - 1; i >= 0; i--)
        {
            if (!_registrations[i].DeviceRef.TryGetTarget(out _))
            {
                _registrations.RemoveAt(i);
            }
        }
    }

    private static GpuMemoryCategoryBreakdown CaptureDetailedWithFallback(IShaderPreviewDevice device)
    {
        var detailed = device.CaptureDetailedMemoryMetrics();
        if (detailed.TotalTrackedDeviceBytes > 0L
            || detailed.PersistentlyMappedBytes > 0L
            || detailed.ManagedBufferBytes > 0L)
        {
            return detailed;
        }

        var legacy = PreviewMemoryMetrics.Capture(device);
        if (legacy.BufferBytes == 0L
            && legacy.TextureBytes == 0L
            && legacy.StagingBytes == 0L
            && legacy.PersistentlyMappedBytes == 0L
            && legacy.ManagedBufferBytes == 0L)
        {
            return detailed;
        }

        return new GpuMemoryCategoryBreakdown(
            TexturesBytes: Math.Max(0L, legacy.TextureBytes),
            StorageBuffersBytes: Math.Max(0L, legacy.BufferBytes),
            StagingBuffersBytes: Math.Max(0L, legacy.StagingBytes),
            PersistentlyMappedBytes: Math.Max(0L, legacy.PersistentlyMappedBytes),
            ManagedBufferBytes: Math.Max(0L, legacy.ManagedBufferBytes));
    }

    private sealed class GpuTelemetryHubRecoveryParticipant : IMemoryRecoveryParticipant
    {
        private readonly WeakReference<GpuMemoryTelemetryHub> _hubRef;

        public GpuTelemetryHubRecoveryParticipant(GpuMemoryTelemetryHub hub)
        {
            _hubRef = new WeakReference<GpuMemoryTelemetryHub>(hub);
        }

        public string Name => "GpuMemoryTelemetryHub";
        public MemoryBudgetCategory Category => MemoryBudgetCategory.GraphicsResources;
        public ResourcePriority Priority => ResourcePriority.VisibleScene;
        public MemoryRecoveryAction SupportedActions =>
            MemoryRecoveryAction.RemoveUnreferencedGraphicsResources
            | MemoryRecoveryAction.ShrinkUnusedCaches;

        public MemoryRecoveryResult ExecuteRecovery(MemoryRecoveryContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!_hubRef.TryGetTarget(out var hub) || Volatile.Read(ref hub._disposed) != 0)
            {
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }

            var trimLevel = context.PressureLevel switch
            {
                MemoryPressureLevel.Normal => (GpuMemoryTrimLevel?)null,
                MemoryPressureLevel.Moderate => GpuMemoryTrimLevel.Idle,
                MemoryPressureLevel.Elevated => GpuMemoryTrimLevel.Moderate,
                MemoryPressureLevel.Critical => GpuMemoryTrimLevel.Aggressive,
                MemoryPressureLevel.Recovery => GpuMemoryTrimLevel.Idle,
                _ => GpuMemoryTrimLevel.Idle
            };

            if (!trimLevel.HasValue)
            {
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }

            var trimmed = hub.TrimAllDevices(trimLevel.Value);
            int evicted = SaturatingAddInt(
                SaturatingAddInt(trimmed.ReleasedResources, trimmed.ReclaimedSlabs),
                trimmed.DrainedRetiredResources);
            return new MemoryRecoveryResult(trimmed.ReclaimedBytes, evicted, SkippedPinnedItems: 0, SpilledToDisk: false);
        }
    }

    private static long SaturatingAdd(long current, long delta) =>
        delta <= 0L ? current : (current > long.MaxValue - delta ? long.MaxValue : current + delta);

    private static int SaturatingAddInt(int current, int delta) =>
        delta <= 0 ? current : (current > int.MaxValue - delta ? int.MaxValue : current + delta);

    private sealed class NoOpLease : IDisposable
    {
        public static readonly NoOpLease Instance = new();
        public void Dispose() { }
    }
}
