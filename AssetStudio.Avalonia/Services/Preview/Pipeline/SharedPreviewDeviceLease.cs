#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Preview.Pipeline
{
    public readonly record struct SharedPreviewDeviceKey(
        ShaderPreviewBackendKind? PreferredBackend = null,
        long? AdapterLuid = null,
        bool SingleThreaded = false)
    {
        public static SharedPreviewDeviceKey Default => new(null, null, false);

        internal bool IsResolved { get; init; }
        internal bool TranslateSpirv { get; init; }
        internal ShaderTranslationPolicy Policy { get; init; }
        internal long Generation { get; init; }
        internal bool ExplicitVulkan { get; init; }

        internal SharedPreviewDeviceKey ForPreview(GraphicsRoute route, bool nativeSpirv, ShaderPreviewBackendKind? available)
        {
            var decision = route.Decide(nativeSpirv, PreferredBackend, available).EnsureSupported();
            return this with
            {
                IsResolved = true,
                PreferredBackend = decision.Backend,
                TranslateSpirv = decision.Translate,
                Policy = decision.Policy,
                Generation = route.Generation,
                ExplicitVulkan = route.Backend == ShaderPreviewBackendKind.Vulkan
            };
        }

        internal SharedPreviewDeviceKey ForPreview(string? setting, bool nativeSpirv, bool requestSource)
        {
            var backend = string.IsNullOrWhiteSpace(setting) ? PreferredBackend :
                ShaderPreviewRendererFactory.ParseBackendOverride(setting.Trim())
                    ?? throw new NotSupportedException($"Unknown preview backend '{setting}'.");
            var route = new GraphicsRoute(backend, ShaderTranslationPolicy.Compatibility,
                LegacySource: requestSource && backend == ShaderPreviewBackendKind.OpenGL);
            return ForPreview(route, nativeSpirv, null);
        }
    }

    public sealed class SharedPreviewDevicePool : IDisposable
    {
        private sealed class PooledDeviceEntry
        {
            public PooledDeviceEntry(long instanceId, SharedPreviewDeviceKey key, IShaderPreviewDevice device)
            {
                InstanceId = instanceId;
                Key = key;
                Device = device;
            }

            public long InstanceId { get; }
            public SharedPreviewDeviceKey Key { get; }
            public IShaderPreviewDevice Device { get; }
        }

        private sealed class TrimmingDeviceEntry
        {
            public TrimmingDeviceEntry(PooledDeviceEntry entry, long invalidationEpoch)
            {
                Entry = entry;
                InvalidationEpoch = invalidationEpoch;
            }

            public PooledDeviceEntry Entry { get; }
            public long InvalidationEpoch { get; }
            public bool Invalidated { get; set; }
        }

        private readonly object _poolLock = new();
        private readonly Dictionary<SharedPreviewDeviceKey, Stack<PooledDeviceEntry>> _idleDevices = new();
        private readonly Dictionary<long, TrimmingDeviceEntry> _trimmingDevices = new();
        private readonly Dictionary<long, IShaderPreviewDevice> _activeLeasedDevices = new();
        private readonly Dictionary<long, int> _activeDeviceRefCounts = new();
        private readonly Dictionary<long, TrackedResourceHandle> _deviceLedgerHandles = new();
        private readonly Dictionary<long, ResourcePinLease> _activeDevicePins = new();
        private readonly Dictionary<long, IDisposable> _deviceTelemetryRegistrations = new();
        private readonly Dictionary<long, long> _lastKnownDeviceBytes = new();
        private readonly Func<SharedPreviewDeviceKey, IShaderPreviewDevice> _deviceFactory;
        private readonly bool _usesBuiltInDevices;
        private readonly Func<bool> _isAvailableProbe;
        private readonly Func<ShaderPreviewBackendKind?> _preferredBackendProbe;
        private readonly Func<string?> _preferredBackendNameProbe;
        private ConsolidatedMemoryLedger? _memoryLedger;
        private GpuMemoryTelemetryHub? _telemetryHub;

        private long _nextDeviceInstanceId;
        private long _invalidationEpoch;
        private long _deviceCreationCount;
        private long _leaseAcquireCount;
        private long _leaseReuseCount;
        private long _deviceDiscardCount;
        private int _activeLeaseCount;
        private int _disposed;

        public SharedPreviewDevicePool()
            : this(
                CreateDefaultDevice,
                static () => ShaderPreviewRendererFactory.Default.IsAvailable,
                static () => ShaderPreviewRendererFactory.Default.PreferredBackend,
                static () => ShaderPreviewRendererFactory.Default.PreferredBackendName)
        {
            _usesBuiltInDevices = true;
        }

        internal SharedPreviewDevicePool(Func<IShaderPreviewDevice> deviceFactory)
            : this(
                _ => deviceFactory(),
                static () => true,
                static () => null,
                static () => null)
        {
            ArgumentNullException.ThrowIfNull(deviceFactory);
        }

        internal SharedPreviewDevicePool(
            Func<SharedPreviewDeviceKey, IShaderPreviewDevice> deviceFactory,
            Func<bool>? isAvailableProbe = null,
            Func<ShaderPreviewBackendKind?>? preferredBackendProbe = null,
            Func<string?>? preferredBackendNameProbe = null)
        {
            _deviceFactory = deviceFactory ?? throw new ArgumentNullException(nameof(deviceFactory));
            _isAvailableProbe = isAvailableProbe ?? (static () => true);
            _preferredBackendProbe = preferredBackendProbe ?? (static () => null);
            _preferredBackendNameProbe = preferredBackendNameProbe ?? (static () => null);
        }

        public long DeviceCreationCount => Interlocked.Read(ref _deviceCreationCount);
        public long LeaseAcquireCount => Interlocked.Read(ref _leaseAcquireCount);
        public long LeaseReuseCount => Interlocked.Read(ref _leaseReuseCount);
        public long DeviceDiscardCount => Interlocked.Read(ref _deviceDiscardCount);
        public int ActiveLeaseCount => Volatile.Read(ref _activeLeaseCount);
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public int PooledDeviceCount
        {
            get
            {
                lock (_poolLock)
                {
                    int total = 0;
                    foreach (var stack in _idleDevices.Values)
                    {
                        total += stack.Count;
                    }

                    return total;
                }
            }
        }

        internal bool HasMemoryLedger
        {
            get
            {
                lock (_poolLock)
                {
                    return _memoryLedger != null;
                }
            }
        }

        internal bool IsAvailable => !IsDisposed && _isAvailableProbe();
        internal ShaderPreviewBackendKind? PreferredBackend => _preferredBackendProbe();
        internal string? PreferredBackendName => _preferredBackendNameProbe();

        public void AttachMemoryLedger(ConsolidatedMemoryLedger? ledger)
        {
            List<ResourcePinLease> pinsToDispose;
            List<TrackedResourceHandle> handlesToDispose;
            lock (_poolLock)
            {
                if (ReferenceEquals(_memoryLedger, ledger))
                {
                    return;
                }

                pinsToDispose = new List<ResourcePinLease>(_activeDevicePins.Values);
                handlesToDispose = new List<TrackedResourceHandle>(_deviceLedgerHandles.Values);
                _activeDevicePins.Clear();
                _deviceLedgerHandles.Clear();
                _memoryLedger = ledger;

                if (ledger != null && !IsDisposed)
                {
                    foreach (var stack in _idleDevices.Values)
                    {
                        foreach (var entry in stack)
                        {
                            var handle = ledger.Track(
                                CreateDeviceAccountingKey(entry.InstanceId),
                                MemoryBudgetCategory.GraphicsResources,
                                ResourcePriority.VisibleScene,
                                _lastKnownDeviceBytes.GetValueOrDefault(entry.InstanceId),
                                startPinned: false);
                            _deviceLedgerHandles[entry.InstanceId] = handle;
                        }
                    }

                    foreach (var trimming in _trimmingDevices.Values)
                    {
                        if (trimming.Invalidated || trimming.InvalidationEpoch != _invalidationEpoch)
                        {
                            continue;
                        }

                        var handle = ledger.Track(
                            CreateDeviceAccountingKey(trimming.Entry.InstanceId),
                            MemoryBudgetCategory.GraphicsResources,
                            ResourcePriority.VisibleScene,
                            _lastKnownDeviceBytes.GetValueOrDefault(trimming.Entry.InstanceId),
                            startPinned: false);
                        _deviceLedgerHandles[trimming.Entry.InstanceId] = handle;
                    }

                    foreach (var (instanceId, device) in _activeLeasedDevices)
                    {
                        _ = device;
                        var handle = ledger.Track(
                            CreateDeviceAccountingKey(instanceId),
                            MemoryBudgetCategory.GraphicsResources,
                            ResourcePriority.VisibleScene,
                            _lastKnownDeviceBytes.GetValueOrDefault(instanceId),
                            startPinned: false);
                        _deviceLedgerHandles[instanceId] = handle;
                        if (_activeDeviceRefCounts.TryGetValue(instanceId, out int refCount) && refCount > 0)
                        {
                            _activeDevicePins[instanceId] = handle.Pin();
                        }
                    }
                }
            }

            DisposePinsAndHandles(pinsToDispose, handlesToDispose);
        }

        internal void AttachTelemetryHub(GpuMemoryTelemetryHub? telemetryHub)
        {
            List<IDisposable> oldRegistrations;
            List<(long InstanceId, IShaderPreviewDevice Device)> toRegister;
            lock (_poolLock)
            {
                if (ReferenceEquals(_telemetryHub, telemetryHub))
                {
                    return;
                }

                oldRegistrations = new List<IDisposable>(_deviceTelemetryRegistrations.Values);
                _deviceTelemetryRegistrations.Clear();
                _telemetryHub = telemetryHub;

                toRegister = new List<(long, IShaderPreviewDevice)>();
                if (telemetryHub != null && !IsDisposed)
                {
                    foreach (var stack in _idleDevices.Values)
                    {
                        foreach (var entry in stack)
                        {
                            toRegister.Add((entry.InstanceId, entry.Device));
                        }
                    }

                    foreach (var trimming in _trimmingDevices.Values)
                    {
                        if (!trimming.Invalidated && trimming.InvalidationEpoch == _invalidationEpoch)
                        {
                            toRegister.Add((trimming.Entry.InstanceId, trimming.Entry.Device));
                        }
                    }

                    foreach (var (instanceId, device) in _activeLeasedDevices)
                    {
                        toRegister.Add((instanceId, device));
                    }
                }
            }

            DisposeRegistrations(oldRegistrations);
            if (telemetryHub == null || toRegister.Count == 0)
            {
                return;
            }

            var staleRegistrations = new List<IDisposable>();
            for (int i = 0; i < toRegister.Count; i++)
            {
                var (instanceId, device) = toRegister[i];
                var registration = telemetryHub.RegisterDevice($"pool-{instanceId}", device, canTrim: static () => false);
                lock (_poolLock)
                {
                    if (IsDisposed
                        || !ReferenceEquals(_telemetryHub, telemetryHub)
                        || _deviceTelemetryRegistrations.ContainsKey(instanceId)
                        || !IsKnownDeviceLocked(instanceId))
                    {
                        staleRegistrations.Add(registration);
                    }
                    else
                    {
                        _deviceTelemetryRegistrations[instanceId] = registration;
                    }
                }
            }

            DisposeRegistrations(staleRegistrations);
        }

        public MemoryRecoveryResult TrimIdleUnreferencedResources(bool aggressive)
        {
            var entriesToEvict = new List<(PooledDeviceEntry Entry, TrackedResourceHandle? Handle, IDisposable? TelemetryReg)>();
            var devicesToTrim = new List<TrimmingDeviceEntry>();
            int skippedPinned = 0;

            lock (_poolLock)
            {
                if (IsDisposed)
                {
                    return new MemoryRecoveryResult(0L, 0, 0, SpilledToDisk: false);
                }

                long capturedEpoch = _invalidationEpoch;
                var emptyKeys = new List<SharedPreviewDeviceKey>();
                foreach (var kvp in _idleDevices)
                {
                    var retained = new Stack<PooledDeviceEntry>();
                    while (kvp.Value.Count > 0)
                    {
                        var entry = kvp.Value.Pop();
                        if (IsEntryInUseOrPinnedLocked(entry.InstanceId))
                        {
                            skippedPinned++;
                            retained.Push(entry);
                            continue;
                        }

                        if (aggressive)
                        {
                            _deviceLedgerHandles.TryGetValue(entry.InstanceId, out var handle);
                            _deviceLedgerHandles.Remove(entry.InstanceId);
                            _deviceTelemetryRegistrations.TryGetValue(entry.InstanceId, out var telemetryReg);
                            _deviceTelemetryRegistrations.Remove(entry.InstanceId);
                            _lastKnownDeviceBytes.Remove(entry.InstanceId);
                            entriesToEvict.Add((entry, handle, telemetryReg));
                        }
                        else
                        {
                            var trimming = new TrimmingDeviceEntry(entry, capturedEpoch);
                            _trimmingDevices[entry.InstanceId] = trimming;
                            devicesToTrim.Add(trimming);
                        }
                    }

                    while (retained.Count > 0)
                    {
                        kvp.Value.Push(retained.Pop());
                    }

                    if (kvp.Value.Count == 0)
                    {
                        emptyKeys.Add(kvp.Key);
                    }
                }

                for (int i = 0; i < emptyKeys.Count; i++)
                {
                    _idleDevices.Remove(emptyKeys[i]);
                }
            }

            long reclaimedBytes = 0L;
            int itemsEvicted = 0;

            for (int i = 0; i < entriesToEvict.Count; i++)
            {
                var (entry, handle, telemetryReg) = entriesToEvict[i];
                long bytesBefore = 0L;
                GpuMemoryTrimResult trimResult = default;
                try
                {
                    using var scope = entry.Device.EnterContextScope();
                    bytesBefore = EstimateDeviceVramBytes(entry.Device);
                    trimResult = TrimDeviceSafely(entry.Device, GpuMemoryTrimLevel.Aggressive);
                }
                catch
                {
                }

                telemetryReg?.Dispose();
                handle?.Dispose();
                Interlocked.Increment(ref _deviceDiscardCount);
                DisposeDeviceSafely(entry.Device);
                long evictedReclaimed = Math.Max(bytesBefore, trimResult.ReclaimedBytes);
                reclaimedBytes = SaturatingAdd(reclaimedBytes, evictedReclaimed);
                itemsEvicted++;
            }

            for (int i = 0; i < devicesToTrim.Count; i++)
            {
                var trimming = devicesToTrim[i];
                var entry = trimming.Entry;
                long beforeBytes = 0L;
                long afterBytes = 0L;
                GpuMemoryTrimResult trimResult = default;
                bool trimCompleted = false;
                bool disposeNow = false;
                TrackedResourceHandle? handleToDispose = null;
                IDisposable? telemetryToDispose = null;

                try
                {
                    using var scope = entry.Device.EnterContextScope();
                    beforeBytes = EstimateDeviceVramBytes(entry.Device);
                    if (!IsDisposed)
                    {
                        trimResult = TrimDeviceSafely(entry.Device, GpuMemoryTrimLevel.Idle);
                    }

                    afterBytes = EstimateDeviceVramBytes(entry.Device);
                    trimCompleted = true;
                }
                catch
                {
                }
                finally
                {
                    lock (_poolLock)
                    {
                        _trimmingDevices.Remove(entry.InstanceId);
                        if (IsDisposed || trimming.Invalidated || trimming.InvalidationEpoch != _invalidationEpoch)
                        {
                            disposeNow = true;
                            _lastKnownDeviceBytes.Remove(entry.InstanceId);
                            if (_deviceLedgerHandles.Remove(entry.InstanceId, out var currentHandle))
                            {
                                handleToDispose = currentHandle;
                            }

                            if (_deviceTelemetryRegistrations.Remove(entry.InstanceId, out var currentReg))
                            {
                                telemetryToDispose = currentReg;
                            }
                        }
                        else
                        {
                            if (trimCompleted)
                            {
                                _lastKnownDeviceBytes[entry.InstanceId] = afterBytes;
                                if (_deviceLedgerHandles.TryGetValue(entry.InstanceId, out var currentHandle))
                                {
                                    currentHandle.UpdateBytes(afterBytes);
                                }
                            }

                            if (!_idleDevices.TryGetValue(entry.Key, out var stack))
                            {
                                stack = new Stack<PooledDeviceEntry>();
                                _idleDevices[entry.Key] = stack;
                            }

                            stack.Push(entry);
                        }
                    }
                }

                if (disposeNow)
                {
                    telemetryToDispose?.Dispose();
                    handleToDispose?.Dispose();
                    Interlocked.Increment(ref _deviceDiscardCount);
                    DisposeDeviceSafely(entry.Device);
                    reclaimedBytes = SaturatingAdd(reclaimedBytes, Math.Max(beforeBytes, trimResult.ReclaimedBytes));
                    itemsEvicted++;
                }
                else
                {
                    long delta = Math.Max(trimResult.ReclaimedBytes, Math.Max(0L, beforeBytes - afterBytes));
                    reclaimedBytes = SaturatingAdd(reclaimedBytes, delta);
                    int trimmedItems = SaturatingAddInt(
                        SaturatingAddInt(trimResult.ReleasedResources, trimResult.ReclaimedSlabs),
                        trimResult.DrainedRetiredResources);
                    if (trimmedItems > 0)
                    {
                        itemsEvicted += trimmedItems;
                    }
                }
            }

            return new MemoryRecoveryResult(reclaimedBytes, itemsEvicted, skippedPinned, SpilledToDisk: false);
        }

        public SharedPreviewDeviceLease AcquireLease(SharedPreviewDeviceKey key = default) =>
            AcquireLease(key, nativeSpirv: false);

        private SharedPreviewDeviceLease AcquireLease(SharedPreviewDeviceKey key, bool nativeSpirv)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var route = GraphicsRouting.Current;
            // Providers and renderers must resolve the same key before looking up an idle device.
            if (!key.IsResolved)
                key = key.ForPreview(route, nativeSpirv, key.PreferredBackend ?? route.Backend ?? PreferredBackend);
            else if (_usesBuiltInDevices && (key.Generation != route.Generation || route.Error != null ||
                route.EnvironmentBackend != null && route.Backend != key.PreferredBackend ||
                route.SourceDisabled && key.TranslateSpirv || route.LegacySource && !key.TranslateSpirv))
                throw new InvalidOperationException("The device request conflicts with the current graphics session.");
            using var scope = GraphicsRouting.Push(route with
            {
                Backend = key.PreferredBackend ?? route.Backend,
                Policy = key.Policy,
                LegacySource = key.TranslateSpirv && key.Policy == ShaderTranslationPolicy.Compatibility
            });

            PooledDeviceEntry? reused = null;
            lock (_poolLock)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                if (_idleDevices.TryGetValue(key, out var stack) && stack.Count > 0)
                {
                    reused = stack.Pop();
                    MarkDeviceLeasedLocked(reused.InstanceId, reused.Device);
                }
            }

            if (reused != null)
            {
                Interlocked.Increment(ref _leaseAcquireCount);
                Interlocked.Increment(ref _leaseReuseCount);
                Interlocked.Increment(ref _activeLeaseCount);
                return new SharedPreviewDeviceLease(this, reused.InstanceId, reused.Key, reused.Device);
            }

            var createdDevice = _deviceFactory(key)
                ?? throw new InvalidOperationException("SharedPreviewDevicePool device factory returned null.");
            bool estimateVram;
            lock (_poolLock)
            {
                if (IsDisposed)
                {
                    DisposeDeviceSafely(createdDevice);
                    throw new ObjectDisposedException(nameof(SharedPreviewDevicePool));
                }

                estimateVram = _memoryLedger != null;
            }

            long initialVramBytes = estimateVram ? EstimateDeviceVramBytesScoped(createdDevice) : 0L;
            var instanceId = Interlocked.Increment(ref _nextDeviceInstanceId);
            GpuMemoryTelemetryHub? hubToRegister;
            lock (_poolLock)
            {
                if (IsDisposed)
                {
                    DisposeDeviceSafely(createdDevice);
                    throw new ObjectDisposedException(nameof(SharedPreviewDevicePool));
                }

                _lastKnownDeviceBytes[instanceId] = initialVramBytes;
                MarkDeviceLeasedLocked(instanceId, createdDevice);
                hubToRegister = _telemetryHub;
            }

            if (hubToRegister != null)
            {
                var registration = hubToRegister.RegisterDevice($"pool-{instanceId}", createdDevice, canTrim: static () => false);
                bool disposeRegistration = false;
                lock (_poolLock)
                {
                    if (IsDisposed
                        || !ReferenceEquals(_telemetryHub, hubToRegister)
                        || _deviceTelemetryRegistrations.ContainsKey(instanceId)
                        || !IsKnownDeviceLocked(instanceId))
                    {
                        disposeRegistration = true;
                    }
                    else
                    {
                        _deviceTelemetryRegistrations[instanceId] = registration;
                    }
                }

                if (disposeRegistration)
                {
                    registration.Dispose();
                }
            }

            Interlocked.Increment(ref _deviceCreationCount);
            Interlocked.Increment(ref _leaseAcquireCount);
            Interlocked.Increment(ref _activeLeaseCount);

            return new SharedPreviewDeviceLease(this, instanceId, key, createdDevice);
        }

        internal IShaderPreviewRendererFactory CreateRendererFactory(SharedPreviewDeviceKey defaultKey = default) =>
            new PooledShaderPreviewRendererFactory(this, defaultKey);

        public void InvalidateAll()
        {
            List<PooledDeviceEntry> toDispose;
            List<TrackedResourceHandle> handlesToDispose;
            List<ResourcePinLease> pinsToDispose;
            List<IDisposable> telemetryToDispose;
            lock (_poolLock)
            {
                _invalidationEpoch++;
                toDispose = DrainAllIdleLocked();
                (pinsToDispose, handlesToDispose, telemetryToDispose) = DetachTrackingForEntriesLocked(toDispose);
            }

            DisposeRegistrations(telemetryToDispose);
            DisposePinsAndHandles(pinsToDispose, handlesToDispose);
            for (int i = 0; i < toDispose.Count; i++)
            {
                Interlocked.Increment(ref _deviceDiscardCount);
                DisposeDeviceSafely(toDispose[i].Device);
            }
        }

        public void InvalidateBackend(ShaderPreviewBackendKind backendKind)
        {
            var toDispose = new List<PooledDeviceEntry>();
            List<TrackedResourceHandle> handlesToDispose;
            List<ResourcePinLease> pinsToDispose;
            List<IDisposable> telemetryToDispose;
            lock (_poolLock)
            {
                var remainingKeys = new List<SharedPreviewDeviceKey>();
                foreach (var kvp in _idleDevices)
                {
                    var retained = new Stack<PooledDeviceEntry>();
                    while (kvp.Value.Count > 0)
                    {
                        var entry = kvp.Value.Pop();
                        if (entry.Device.BackendKind == backendKind)
                        {
                            toDispose.Add(entry);
                        }
                        else
                        {
                            retained.Push(entry);
                        }
                    }

                    while (retained.Count > 0)
                    {
                        kvp.Value.Push(retained.Pop());
                    }

                    if (kvp.Value.Count == 0)
                    {
                        remainingKeys.Add(kvp.Key);
                    }
                }

                for (int i = 0; i < remainingKeys.Count; i++)
                {
                    _idleDevices.Remove(remainingKeys[i]);
                }

                foreach (var trimming in _trimmingDevices.Values)
                {
                    if (trimming.Entry.Device.BackendKind == backendKind)
                    {
                        trimming.Invalidated = true;
                    }
                }

                (pinsToDispose, handlesToDispose, telemetryToDispose) = DetachTrackingForEntriesLocked(toDispose);
            }

            DisposeRegistrations(telemetryToDispose);
            DisposePinsAndHandles(pinsToDispose, handlesToDispose);
            for (int i = 0; i < toDispose.Count; i++)
            {
                Interlocked.Increment(ref _deviceDiscardCount);
                DisposeDeviceSafely(toDispose[i].Device);
            }
        }

        internal void ReturnOrDiscard(
            long instanceId,
            SharedPreviewDeviceKey key,
            IShaderPreviewDevice device,
            bool faulted,
            long? precomputedVramBytes = null)
        {
            Interlocked.Decrement(ref _activeLeaseCount);

            ResourcePinLease? pinToDispose = null;
            TrackedResourceHandle? handleToDispose = null;
            IDisposable? telemetryToDispose = null;
            bool disposeNow = faulted || IsDisposed ||
                (_usesBuiltInDevices && key.Generation != GraphicsRouting.Session.Generation);
            long vramBytes = 0L;
            if (!disposeNow)
            {
                if (precomputedVramBytes.HasValue)
                {
                    vramBytes = precomputedVramBytes.Value;
                }
                else if (HasMemoryLedger)
                {
                    vramBytes = EstimateDeviceVramBytesScoped(device);
                }
            }

            lock (_poolLock)
            {
                int remainingRefCount = DecrementDeviceRefCountLocked(instanceId);
                if (disposeNow || IsDisposed)
                {
                    disposeNow = true;
                    _activeLeasedDevices.Remove(instanceId);
                    _activeDeviceRefCounts.Remove(instanceId);
                    _lastKnownDeviceBytes.Remove(instanceId);
                    if (_activeDevicePins.Remove(instanceId, out var activePin))
                    {
                        pinToDispose = activePin;
                    }

                    if (_deviceLedgerHandles.Remove(instanceId, out var handle))
                    {
                        handleToDispose = handle;
                    }

                    if (_deviceTelemetryRegistrations.Remove(instanceId, out var telemetryReg))
                    {
                        telemetryToDispose = telemetryReg;
                    }
                }
                else
                {
                    if (remainingRefCount == 0)
                    {
                        _activeLeasedDevices.Remove(instanceId);
                        _lastKnownDeviceBytes[instanceId] = vramBytes;
                        if (_activeDevicePins.Remove(instanceId, out var activePin))
                        {
                            pinToDispose = activePin;
                        }

                        if (_deviceLedgerHandles.TryGetValue(instanceId, out var handle))
                        {
                            handle.UpdateBytes(vramBytes);
                        }

                        if (!_idleDevices.TryGetValue(key, out var stack))
                        {
                            stack = new Stack<PooledDeviceEntry>();
                            _idleDevices[key] = stack;
                        }

                        stack.Push(new PooledDeviceEntry(instanceId, key, device));
                    }
                }
            }

            telemetryToDispose?.Dispose();
            pinToDispose?.Dispose();
            handleToDispose?.Dispose();

            if (disposeNow)
            {
                Interlocked.Increment(ref _deviceDiscardCount);
                DisposeDeviceSafely(device);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            List<PooledDeviceEntry> toDispose;
            List<ResourcePinLease> pinsToDispose;
            List<TrackedResourceHandle> handlesToDispose;
            List<IDisposable> telemetryToDispose;
            lock (_poolLock)
            {
                toDispose = DrainAllIdleLocked();
                pinsToDispose = new List<ResourcePinLease>(_activeDevicePins.Values);
                handlesToDispose = new List<TrackedResourceHandle>(_deviceLedgerHandles.Values);
                telemetryToDispose = new List<IDisposable>(_deviceTelemetryRegistrations.Values);
                _activeDevicePins.Clear();
                _deviceLedgerHandles.Clear();
                _deviceTelemetryRegistrations.Clear();
                _lastKnownDeviceBytes.Clear();
                _activeLeasedDevices.Clear();
                _activeDeviceRefCounts.Clear();
                _trimmingDevices.Clear();
                _memoryLedger = null;
                _telemetryHub = null;
            }

            DisposeRegistrations(telemetryToDispose);
            DisposePinsAndHandles(pinsToDispose, handlesToDispose);
            for (int i = 0; i < toDispose.Count; i++)
            {
                DisposeDeviceSafely(toDispose[i].Device);
            }
        }

        private static ResourceAccountingKey CreateDeviceAccountingKey(long instanceId) =>
            new("gpu-device", $"pool-{instanceId}");

        private static long QueryAllocatedBytesSafely(IShaderPreviewDevice device)
        {
            try
            {
                return Math.Max(0L, device.QueryAllocatedDeviceBytes());
            }
            catch
            {
                return 0L;
            }
        }

        private static long EstimateDeviceVramBytesScoped(IShaderPreviewDevice device)
        {
            try
            {
                using var scope = device.EnterContextScope();
                return EstimateDeviceVramBytes(device);
            }
            catch
            {
                return QueryAllocatedBytesSafely(device);
            }
        }

        internal static long EstimateDeviceVramBytes(IShaderPreviewDevice device)
        {
            try
            {
                var detailed = device.CaptureDetailedMemoryMetrics();
                if (detailed.TotalTrackedDeviceBytes > 0L)
                {
                    return detailed.TotalTrackedDeviceBytes;
                }

                long legacyBytes = Math.Max(0L, PreviewMemoryMetrics.Capture(device).DeviceResourceBytes);
                if (legacyBytes > 0L)
                {
                    return legacyBytes;
                }

                return QueryAllocatedBytesSafely(device);
            }
            catch
            {
                return QueryAllocatedBytesSafely(device);
            }
        }

        private static GpuMemoryTrimResult TrimDeviceSafely(IShaderPreviewDevice device, GpuMemoryTrimLevel level)
        {
            try
            {
                return device.TrimUnusedMemory(level);
            }
            catch
            {
                return default;
            }
        }

        private bool IsKnownDeviceLocked(long instanceId)
        {
            if (_activeLeasedDevices.ContainsKey(instanceId) || _trimmingDevices.ContainsKey(instanceId))
            {
                return true;
            }

            foreach (var stack in _idleDevices.Values)
            {
                foreach (var entry in stack)
                {
                    if (entry.InstanceId == instanceId)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static long SaturatingAdd(long current, long delta) =>
            delta <= 0L ? current : (current > long.MaxValue - delta ? long.MaxValue : current + delta);

        private static int SaturatingAddInt(int current, int delta) =>
            delta <= 0 ? current : (current > int.MaxValue - delta ? int.MaxValue : current + delta);

        private bool IsEntryInUseOrPinnedLocked(long instanceId)
        {
            if (_activeDeviceRefCounts.TryGetValue(instanceId, out int refCount) && refCount > 0)
            {
                return true;
            }

            return _memoryLedger != null && _memoryLedger.IsPinned(CreateDeviceAccountingKey(instanceId));
        }

        private void MarkDeviceLeasedLocked(long instanceId, IShaderPreviewDevice device)
        {
            _activeLeasedDevices[instanceId] = device;
            _activeDeviceRefCounts.TryGetValue(instanceId, out int currentCount);
            _activeDeviceRefCounts[instanceId] = currentCount + 1;

            if (_memoryLedger == null)
            {
                return;
            }

            long vramBytes = _lastKnownDeviceBytes.GetValueOrDefault(instanceId);
            if (!_deviceLedgerHandles.TryGetValue(instanceId, out var handle))
            {
                handle = _memoryLedger.Track(
                    CreateDeviceAccountingKey(instanceId),
                    MemoryBudgetCategory.GraphicsResources,
                    ResourcePriority.VisibleScene,
                    vramBytes,
                    startPinned: false);
                _deviceLedgerHandles[instanceId] = handle;
            }
            else
            {
                handle.Touch();
                handle.UpdateBytes(vramBytes);
            }

            if (!_activeDevicePins.ContainsKey(instanceId))
            {
                _activeDevicePins[instanceId] = handle.Pin();
            }
        }

        private int DecrementDeviceRefCountLocked(long instanceId)
        {
            if (!_activeDeviceRefCounts.TryGetValue(instanceId, out int currentCount) || currentCount <= 1)
            {
                _activeDeviceRefCounts.Remove(instanceId);
                return 0;
            }

            int updated = currentCount - 1;
            _activeDeviceRefCounts[instanceId] = updated;
            return updated;
        }

        private (List<ResourcePinLease> Pins, List<TrackedResourceHandle> Handles, List<IDisposable> Telemetry) DetachTrackingForEntriesLocked(
            List<PooledDeviceEntry> entries)
        {
            var pins = new List<ResourcePinLease>();
            var handles = new List<TrackedResourceHandle>();
            var telemetry = new List<IDisposable>();
            for (int i = 0; i < entries.Count; i++)
            {
                long id = entries[i].InstanceId;
                if (_activeDevicePins.Remove(id, out var pin))
                {
                    pins.Add(pin);
                }

                if (_deviceLedgerHandles.Remove(id, out var handle))
                {
                    handles.Add(handle);
                }

                if (_deviceTelemetryRegistrations.Remove(id, out var reg))
                {
                    telemetry.Add(reg);
                }

                _lastKnownDeviceBytes.Remove(id);
            }

            return (pins, handles, telemetry);
        }

        private static void DisposeRegistrations(List<IDisposable> registrations)
        {
            for (int i = 0; i < registrations.Count; i++)
            {
                try
                {
                    registrations[i].Dispose();
                }
                catch
                {
                }
            }
        }

        private static void DisposePinsAndHandles(
            List<ResourcePinLease> pins,
            List<TrackedResourceHandle> handles)
        {
            for (int i = 0; i < pins.Count; i++)
            {
                pins[i].Dispose();
            }

            for (int i = 0; i < handles.Count; i++)
            {
                handles[i].Dispose();
            }
        }

        private List<PooledDeviceEntry> DrainAllIdleLocked()
        {
            var result = new List<PooledDeviceEntry>();
            foreach (var stack in _idleDevices.Values)
            {
                while (stack.Count > 0)
                {
                    result.Add(stack.Pop());
                }
            }

            _idleDevices.Clear();
            return result;
        }

        private static IShaderPreviewDevice CreateDefaultDevice(SharedPreviewDeviceKey key)
        {
            if (key.PreferredBackend == ShaderPreviewBackendKind.Vulkan)
            {
                var backend = ShaderPreviewRendererFactory.GetRegisteredBackends()
                    .SingleOrDefault(b => b.Kind == ShaderPreviewBackendKind.Vulkan);
                if (backend == null)
                {
                    throw new PlatformNotSupportedException("Native SPIR-V requires an available Vulkan device.");
                }

                var support = backend.Probe();
                if (support == ShaderPreviewBackendSupport.Unavailable)
                {
                    throw new PlatformNotSupportedException("Native SPIR-V requires an available Vulkan device.");
                }

                if (!key.ExplicitVulkan && support == ShaderPreviewBackendSupport.Software)
                {
                    throw new PlatformNotSupportedException("Native SPIR-V requires a Vulkan GPU or an explicit Vulkan selection for software rendering.");
                }

                return backend.CreateDevice();
            }

            if (key.PreferredBackend.HasValue)
            {
                var explicitBackend = ShaderPreviewRendererFactory.GetAllBuiltInBackends()
                    .FirstOrDefault(b => b.Kind == key.PreferredBackend.Value);
                if (explicitBackend != null)
                {
                    if (key.PreferredBackend.Value == ShaderPreviewBackendKind.Direct3D11
                        && (key.AdapterLuid.HasValue || key.SingleThreaded))
                    {
                        return new D3D11PreviewDevice(key.AdapterLuid, key.SingleThreaded);
                    }

                    var device = ShaderPreviewRendererFactory.CreateSelectedDevice(explicitBackend, key.AdapterLuid, key.SingleThreaded);
                    if (device.TranslatesSpirvGraphics != key.TranslateSpirv && key.Policy != ShaderTranslationPolicy.Prefer)
                    {
                        device.Dispose();
                        throw new InvalidOperationException("The device does not support the selected shader translation policy.");
                    }
                    return device;
                }
                throw new PlatformNotSupportedException($"Preview backend '{key.PreferredBackend}' is not registered.");
            }

            return ShaderPreviewRendererFactory.Default.CreateDevice(key.AdapterLuid, key.SingleThreaded);
        }

        private static void DisposeDeviceSafely(IShaderPreviewDevice device)
        {
            try
            {
                device.Dispose();
            }
            catch
            {
            }
        }

        private sealed class PooledShaderPreviewRendererFactory : IShaderPreviewRendererFactory
        {
            private readonly SharedPreviewDevicePool _pool;
            private readonly SharedPreviewDeviceKey _defaultKey;

            public PooledShaderPreviewRendererFactory(SharedPreviewDevicePool pool, SharedPreviewDeviceKey defaultKey)
            {
                _pool = pool;
                _defaultKey = defaultKey;
            }

            public bool IsAvailable => _pool.IsAvailable;
            public ShaderPreviewBackendKind? PreferredBackend => _pool.PreferredBackend;
            public string? PreferredBackendName => _pool.PreferredBackendName;

            public IShaderPreviewRenderer Create(ShaderPreviewScene scene)
            {
                ArgumentNullException.ThrowIfNull(scene);
                var route = GraphicsRouting.Current;
                using var scope = GraphicsRouting.Push(route);
                bool hasSpirV = scene.HdrpLitPreview == null && scene.Operations
                    .OfType<ShaderPreviewProgramOperation>()
                    .SelectMany(static operation => operation.Stages)
                    .Any(static stage => PreviewSpirv.IsModule(stage.Bytecode));
                if (scene.HdrpLitPreview != null && route.Policy == ShaderTranslationPolicy.Require)
                    throw new NotSupportedException("An approximate material cannot satisfy the required shader translation.");

                if (scene.HdrpLitPreview is { } hdrpPreview)
                {
                    var hdrpLease = _pool.AcquireLease(_defaultKey, hasSpirV);
                    try
                    {
                        return new HdrpLitPreviewRenderer(hdrpPreview, hdrpLease.Device);
                    }
                    catch
                    {
                        hdrpLease.Dispose();
                        throw;
                    }
                }

                var lease = _pool.AcquireLease(_defaultKey, hasSpirV);
                try
                {
                    return new ShaderPreviewRenderer(scene, lease.Device);
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }
        }
    }

    public sealed class SharedPreviewDeviceLease : IDisposable
    {
        private readonly SharedPreviewDevicePool _pool;
        private readonly IShaderPreviewDevice _underlyingDevice;
        private readonly LeasedShaderPreviewDeviceProxy _proxy;
        private int _faulted;
        private int _disposed;
        private string? _faultReason;

        internal SharedPreviewDeviceLease(
            SharedPreviewDevicePool pool,
            long deviceInstanceId,
            SharedPreviewDeviceKey key,
            IShaderPreviewDevice underlyingDevice)
        {
            _pool = pool ?? throw new ArgumentNullException(nameof(pool));
            DeviceInstanceId = deviceInstanceId;
            Key = key;
            _underlyingDevice = underlyingDevice ?? throw new ArgumentNullException(nameof(underlyingDevice));
            _proxy = new LeasedShaderPreviewDeviceProxy(this, underlyingDevice);
        }

        public long DeviceInstanceId { get; }
        public SharedPreviewDeviceKey Key { get; }
        public ShaderPreviewBackendKind BackendKind => _underlyingDevice.BackendKind;
        public string BackendName => _underlyingDevice.BackendName;
        public bool IsFaulted => Volatile.Read(ref _faulted) != 0;
        public string? FaultReason => Volatile.Read(ref _faultReason);
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        internal IShaderPreviewDevice Device => _proxy;
        internal IShaderPreviewDevice UnderlyingDevice => _underlyingDevice;

        public void MarkDeviceLost(string? reason = null)
        {
            Volatile.Write(ref _faulted, 1);
            if (!string.IsNullOrWhiteSpace(reason))
            {
                Volatile.Write(ref _faultReason, reason);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            bool faulted = IsFaulted;
            long? capturedVramBytes = null;
            if (!faulted)
            {
                try
                {
                    bool captureVramBytes = _pool.HasMemoryLedger;
                    _proxy.ReleaseTrackedResources(captureVramBytes, out long vramBytes);
                    if (captureVramBytes)
                    {
                        capturedVramBytes = vramBytes;
                    }
                }
                catch (Exception ex)
                {
                    MarkDeviceLost(ex.Message);
                    faulted = true;
                }
            }

            _pool.ReturnOrDiscard(DeviceInstanceId, Key, _underlyingDevice, faulted, capturedVramBytes);
        }

        internal static bool IsDeviceLostException(Exception ex) =>
            DiagnosticExceptionClassifier.IsDeviceLostException(ex);

        private sealed class LeasedShaderPreviewDeviceProxy : IShaderPreviewDevice
        {
            private readonly object _trackLock = new();
            private readonly SharedPreviewDeviceLease _lease;
            private readonly IShaderPreviewDevice _inner;
            private readonly HashSet<GpuBufferHandle> _buffers = new();
            private readonly HashSet<GpuComputeBufferHandle> _computeBuffers = new();
            private readonly HashSet<GpuAppendBufferHandle> _appendBuffers = new();
            private readonly HashSet<GpuIndirectBufferHandle> _indirectBuffers = new();
            private readonly HashSet<GpuTextureHandle> _textures = new();
            private readonly HashSet<GpuSamplerHandle> _samplers = new();
            private readonly HashSet<GpuGraphicsPipelineHandle> _graphicsPipelines = new();
            private readonly HashSet<GpuComputePipelineHandle> _computePipelines = new();

            public LeasedShaderPreviewDeviceProxy(SharedPreviewDeviceLease lease, IShaderPreviewDevice inner)
            {
                _lease = lease;
                _inner = inner;
            }

            public string BackendName => _inner.BackendName;
            public ShaderPreviewBackendKind BackendKind => _inner.BackendKind;
            public PreviewDeviceCapabilities Capabilities => _inner.Capabilities;
            public bool TranslatesSpirvGraphics => _inner.TranslatesSpirvGraphics;
            public bool TranslatesSpirvCompute => _inner.TranslatesSpirvCompute;

            public IDisposable EnterContextScope()
            {
                ThrowIfLeaseDisposed();
                try
                {
                    return _inner.EnterContextScope();
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuBufferHandle CreateBuffer(
                ReadOnlySpan<byte> initialData,
                PreviewBufferKind kind,
                bool mutable = false,
                int structureStride = 0)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateBuffer(initialData, kind, mutable, structureStride);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _buffers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuBufferHandle CreateGpuWritableConstantBuffer(int byteSize)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateGpuWritableConstantBuffer(byteSize);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _buffers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.UpdateBuffer(buffer, data);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyBuffer(GpuBufferHandle buffer)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (buffer.IsValid)
                {
                    lock (_trackLock)
                    {
                        _buffers.Remove(buffer);
                    }
                }

                try
                {
                    _inner.DestroyBuffer(buffer);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    return _inner.MapDynamicBuffer(buffer, noOverwrite);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void UnmapDynamicBuffer(GpuBufferHandle buffer)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.UnmapDynamicBuffer(buffer);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateComputeBuffer(elementCount, elementStride);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _computeBuffers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyComputeBuffer(GpuComputeBufferHandle buffer)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (buffer.IsValid)
                {
                    lock (_trackLock)
                    {
                        _computeBuffers.Remove(buffer);
                    }
                }

                try
                {
                    _inner.DestroyComputeBuffer(buffer);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateAppendBuffer(capacity, elementStride);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _appendBuffers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyAppendBuffer(GpuAppendBufferHandle buffer)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (buffer.IsValid)
                {
                    lock (_trackLock)
                    {
                        _appendBuffers.Remove(buffer);
                    }
                }

                try
                {
                    _inner.DestroyAppendBuffer(buffer);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateIndirectArgumentsBuffer(drawCount);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _indirectBuffers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.UpdateIndirectArgumentsBuffer(argsBuffer, data);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyIndirectArgumentsBuffer(GpuIndirectBufferHandle handle)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (handle.IsValid)
                {
                    lock (_trackLock)
                    {
                        _indirectBuffers.Remove(handle);
                    }
                }

                try
                {
                    _inner.DestroyIndirectArgumentsBuffer(handle);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuTextureHandle CreateTexture(
                PreviewTextureDesc desc,
                ReadOnlySpan<byte> initialData = default,
                ReadOnlySpan<PreviewTextureSubresource> subresources = default)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateTexture(desc, initialData, subresources);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _textures.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.UpdateTexture2D(texture, pixels, rowPitch, arraySlice, mipLevel);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void GenerateTextureMips(GpuTextureHandle texture)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.GenerateTextureMips(texture);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyTexture(GpuTextureHandle texture)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (texture.IsValid)
                {
                    lock (_trackLock)
                    {
                        _textures.Remove(texture);
                    }
                }

                try
                {
                    _inner.DestroyTexture(texture);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateSampler(desc);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _samplers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroySampler(GpuSamplerHandle sampler)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (sampler.IsValid)
                {
                    lock (_trackLock)
                    {
                        _samplers.Remove(sampler);
                    }
                }

                try
                {
                    _inner.DestroySampler(sampler);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateGraphicsPipeline(desc);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _graphicsPipelines.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (pipeline.IsValid)
                {
                    lock (_trackLock)
                    {
                        _graphicsPipelines.Remove(pipeline);
                    }
                }

                try
                {
                    _inner.DestroyGraphicsPipeline(pipeline);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateComputePipeline(desc);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _computePipelines.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyComputePipeline(GpuComputePipelineHandle pipeline)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (pipeline.IsValid)
                {
                    lock (_trackLock)
                    {
                        _computePipelines.Remove(pipeline);
                    }
                }

                try
                {
                    _inner.DestroyComputePipeline(pipeline);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void ClearBindings() => Forward(() => _inner.ClearBindings());
            public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) =>
                Forward(() => _inner.ClearFrame(colorTarget, depthTarget, size, showBackgroundPattern, background, depthValue));
            public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) =>
                Forward(() => _inner.ClearColor(colorTarget, color));
            public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel = 0) =>
                Forward(() => _inner.ClearColor(colorTarget, color, arraySlice, mipLevel));
            public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) =>
                Forward(() => _inner.ClearDepth(depthTarget, value, clearStencil));
            public void ClearComputeOutput(GpuComputeBufferHandle buffer) =>
                Forward(() => _inner.ClearComputeOutput(buffer));
            public void ClearComputeOutput(GpuTextureHandle texture) =>
                Forward(() => _inner.ClearComputeOutput(texture));

            public nint GetTextureSharedHandle(GpuTextureHandle handle) =>
                Forward(() => _inner.GetTextureSharedHandle(handle));
            public bool AcquireSharedTexture(GpuTextureHandle handle, uint timeoutMs = 100) =>
                Forward(() => _inner.AcquireSharedTexture(handle, timeoutMs));
            public void ReleaseSharedTexture(GpuTextureHandle handle) =>
                Forward(() => _inner.ReleaseSharedTexture(handle));
            public bool TryExportTextureZeroCopy(GpuTextureHandle handle, out PreviewZeroCopyExportInfo exportInfo)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    return _inner.TryExportTextureZeroCopy(handle, out exportInfo);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }
            public void PrepareSharedTextureForPresent(GpuTextureHandle handle) =>
                Forward(() => _inner.PrepareSharedTextureForPresent(handle));
            public void CompleteSharedTexturePresent(GpuTextureHandle handle) =>
                Forward(() => _inner.CompleteSharedTexturePresent(handle));
            public void CompleteSharedTexturePresent(GpuTextureHandle handle, bool consumerSignaledExternalSemaphore) =>
                Forward(() => _inner.CompleteSharedTexturePresent(handle, consumerSignaledExternalSemaphore));
            public void FlushSharedTextureForFenceConsumer(GpuTextureHandle handle) =>
                Forward(() => _inner.FlushSharedTextureForFenceConsumer(handle));
            public void Flush() => Forward(() => _inner.Flush());

            public void SetRenderPass(PreviewRenderPassDesc pass) =>
                Forward(() => _inner.SetRenderPass(pass));
            public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) =>
                Forward(() => _inner.SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology));
            public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology, int indexByteOffset) =>
                Forward(() => _inner.SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology, indexByteOffset));
            public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.SetVertexStreams(streams, indexBuffer);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }
            public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer, int indexByteOffset)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.SetVertexStreams(streams, indexBuffer, indexByteOffset);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }
            public void SetTopology(PreviewPrimitiveTopology topology) =>
                Forward(() => _inner.SetTopology(topology));
            public void BindComputePipeline(GpuComputePipelineHandle pipeline) =>
                Forward(() => _inner.BindComputePipeline(pipeline));

            public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
                Forward(() => _inner.SetConstantBuffer(stage, slot, buffer));
            public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize) =>
                Forward(() => _inner.SetConstantBufferRange(stage, slot, buffer, byteOffset, byteSize));
            public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) =>
                Forward(() => _inner.SetTexture(stage, slot, texture));
            public void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel) =>
                Forward(() => _inner.SetTextureMip(stage, slot, texture, mipLevel));
            public void SetTextures(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuTextureHandle> textures)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.SetTextures(stage, startSlot, textures);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }
            public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) =>
                Forward(() => _inner.SetSampler(stage, slot, sampler));
            public void SetSamplers(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuSamplerHandle> samplers)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.SetSamplers(stage, startSlot, samplers);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }
            public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
                Forward(() => _inner.SetStructuredBuffer(stage, slot, buffer));
            public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) =>
                Forward(() => _inner.SetStructuredBuffer(stage, slot, buffer));
            public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) =>
                Forward(() => _inner.SetStructuredBuffer(stage, slot, buffer));
            public void SetIndirectArgumentsBuffer(ShaderPreviewProgramKind stage, int slot, GpuIndirectBufferHandle argsBuffer) =>
                Forward(() => _inner.SetIndirectArgumentsBuffer(stage, slot, argsBuffer));
            public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) =>
                Forward(() => _inner.SetComputeOutput(slot, buffer));
            public void SetComputeOutput(int slot, GpuTextureHandle texture) =>
                Forward(() => _inner.SetComputeOutput(slot, texture));
            public void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel) =>
                Forward(() => _inner.SetComputeOutputMip(slot, texture, mipLevel));
            public void SetComputeOutputIndirect(int slot, GpuIndirectBufferHandle argsBuffer) =>
                Forward(() => _inner.SetComputeOutputIndirect(slot, argsBuffer));
            public void SetComputeOutputWithCounter(int slot, GpuComputeBufferHandle buffer, int initialCounterValue = -1) =>
                Forward(() => _inner.SetComputeOutputWithCounter(slot, buffer, initialCounterValue));
            public void SetComputeOutputAppend(int slot, GpuAppendBufferHandle buffer, int initialCounterValue = -1) =>
                Forward(() => _inner.SetComputeOutputAppend(slot, buffer, initialCounterValue));

            public void DrawIndexed(int indexCount, int startIndex = 0) =>
                Forward(() => _inner.DrawIndexed(indexCount, startIndex));
            public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0) =>
                Forward(() => _inner.DrawIndexedInstanced(indexCount, instanceCount, startIndex, baseVertex, startInstance));
            public void MultiDrawIndexedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount) =>
                Forward(() => _inner.MultiDrawIndexedIndirect(argsBuffer, byteOffset, drawCount));
            public void DrawIndexedInstancedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset) =>
                Forward(() => _inner.DrawIndexedInstancedIndirect(argsBuffer, byteOffset));
            public void DrawVertices(int vertexCount) =>
                Forward(() => _inner.DrawVertices(vertexCount));
            public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) =>
                Forward(() => _inner.DrawAppendPoints(appendBuffer));
            public void MultiDrawIndexedIndirectCount(GpuIndirectBufferHandle argsBuffer, int byteOffset, GpuComputeBufferHandle counter, int counterOffset, int maxDrawCount) =>
                Forward(() => _inner.MultiDrawIndexedIndirectCount(argsBuffer, byteOffset, counter, counterOffset, maxDrawCount));
            public void DrawIndexedIndirectParallel(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount, int workers) =>
                Forward(() => _inner.DrawIndexedIndirectParallel(argsBuffer, byteOffset, drawCount, workers));
            public void DispatchAsync(uint groupsX, uint groupsY, uint groupsZ) =>
                Forward(() => _inner.DispatchAsync(groupsX, groupsY, groupsZ));
            public void WaitForCompute() =>
                Forward(() => _inner.WaitForCompute());
            public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) =>
                Forward(() => _inner.Dispatch(groupsX, groupsY, groupsZ));
            public void DispatchIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset = 0) =>
                Forward(() => _inner.DispatchIndirect(argsBuffer, byteOffset));
            public void CopyStructureCount(GpuAppendBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) =>
                Forward(() => _inner.CopyStructureCount(source, destination, destinationByteOffset));
            public void CopyStructureCount(GpuComputeBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) =>
                Forward(() => _inner.CopyStructureCount(source, destination, destinationByteOffset));
            public void SubmitPipelineBarriers(ReadOnlySpan<GpuBarrierTransition> transitions)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.SubmitPipelineBarriers(transitions);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) =>
                Forward(() => _inner.CopyColor(source, destination, resolveMultisample));
            public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) =>
                Forward(() => _inner.CopySubresource(source, sourceMip, sourceSlice, destination, destinationMip, destinationSlice));
            public void CopyBufferRegion(GpuComputeBufferHandle srcBuffer, int srcByteOffset, GpuBufferHandle dstBuffer, int dstByteOffset, int byteCount) =>
                Forward(() => _inner.CopyBufferRegion(srcBuffer, srcByteOffset, dstBuffer, dstByteOffset, byteCount));

            public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) =>
                Forward(() => _inner.RequireMultisampling(format, sampleCount));
            public void RequireVertexRenderTargetArrayIndex() =>
                Forward(() => _inner.RequireVertexRenderTargetArrayIndex());

            private void Forward(Action action)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            private T Forward<T>(Func<T> action)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    return action();
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    return _inner.ReadPixels(source, width, height, format);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.ReadPixelsInto(source, width, height, format, destination);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuMemoryBudgetInfo QueryMemoryBudget() =>
                Forward(() => _inner.QueryMemoryBudget());
            public GpuMemoryCategoryBreakdown CaptureDetailedMemoryMetrics() =>
                Forward(() => _inner.CaptureDetailedMemoryMetrics());
            public PreviewMemoryMetrics CaptureMemoryMetrics() =>
                Forward(() => _inner.CaptureMemoryMetrics());
            public GpuFragmentationMetrics QueryFragmentationMetrics() =>
                Forward(() => _inner.QueryFragmentationMetrics());
            public GpuMemoryTrimResult TrimUnusedMemory(GpuMemoryTrimLevel level = GpuMemoryTrimLevel.Idle) =>
                Forward(() => _inner.TrimUnusedMemory(level));
            public void TagBufferCategory(GpuBufferHandle buffer, GpuMemoryCategory category) =>
                Forward(() => _inner.TagBufferCategory(buffer, category));
            public void TagTextureCategory(GpuTextureHandle texture, GpuMemoryCategory category) =>
                Forward(() => _inner.TagTextureCategory(texture, category));
            public void RegisterOomEvictionCallback(Func<long, long>? callback) =>
                Forward(() => _inner.RegisterOomEvictionCallback(callback));
            public void PollDeferredDestructions() =>
                Forward(() => _inner.PollDeferredDestructions());

            public void Dispose()
            {
                _lease.Dispose();
            }

            internal void ReleaseTrackedResources(bool captureVramBytes, out long capturedVramBytes)
            {
                capturedVramBytes = 0L;
                GpuGraphicsPipelineHandle[] pipelines;
                GpuComputePipelineHandle[] computePipelines;
                GpuSamplerHandle[] samplers;
                GpuTextureHandle[] textures;
                GpuIndirectBufferHandle[] indirects;
                GpuAppendBufferHandle[] appendBuffers;
                GpuComputeBufferHandle[] computes;
                GpuBufferHandle[] buffers;

                lock (_trackLock)
                {
                    pipelines = _graphicsPipelines.Count > 0 ? _graphicsPipelines.ToArray() : Array.Empty<GpuGraphicsPipelineHandle>();
                    computePipelines = _computePipelines.Count > 0 ? _computePipelines.ToArray() : Array.Empty<GpuComputePipelineHandle>();
                    samplers = _samplers.Count > 0 ? _samplers.ToArray() : Array.Empty<GpuSamplerHandle>();
                    textures = _textures.Count > 0 ? _textures.ToArray() : Array.Empty<GpuTextureHandle>();
                    indirects = _indirectBuffers.Count > 0 ? _indirectBuffers.ToArray() : Array.Empty<GpuIndirectBufferHandle>();
                    appendBuffers = _appendBuffers.Count > 0 ? _appendBuffers.ToArray() : Array.Empty<GpuAppendBufferHandle>();
                    computes = _computeBuffers.Count > 0 ? _computeBuffers.ToArray() : Array.Empty<GpuComputeBufferHandle>();
                    buffers = _buffers.Count > 0 ? _buffers.ToArray() : Array.Empty<GpuBufferHandle>();

                    _graphicsPipelines.Clear();
                    _computePipelines.Clear();
                    _samplers.Clear();
                    _textures.Clear();
                    _indirectBuffers.Clear();
                    _appendBuffers.Clear();
                    _computeBuffers.Clear();
                    _buffers.Clear();
                }

                using (_inner.EnterContextScope())
                {
                    _inner.RegisterOomEvictionCallback(null);
                    _inner.ClearBindings();

                    for (int i = 0; i < pipelines.Length; i++)
                    {
                        _inner.DestroyGraphicsPipeline(pipelines[i]);
                    }

                    for (int i = 0; i < computePipelines.Length; i++)
                    {
                        _inner.DestroyComputePipeline(computePipelines[i]);
                    }

                    for (int i = 0; i < samplers.Length; i++)
                    {
                        _inner.DestroySampler(samplers[i]);
                    }

                    for (int i = 0; i < textures.Length; i++)
                    {
                        _inner.DestroyTexture(textures[i]);
                    }

                    for (int i = 0; i < indirects.Length; i++)
                    {
                        _inner.DestroyIndirectArgumentsBuffer(indirects[i]);
                    }

                    for (int i = 0; i < appendBuffers.Length; i++)
                    {
                        _inner.DestroyAppendBuffer(appendBuffers[i]);
                    }

                    for (int i = 0; i < computes.Length; i++)
                    {
                        _inner.DestroyComputeBuffer(computes[i]);
                    }

                    for (int i = 0; i < buffers.Length; i++)
                    {
                        _inner.DestroyBuffer(buffers[i]);
                    }

                    if (captureVramBytes)
                    {
                        capturedVramBytes = SharedPreviewDevicePool.EstimateDeviceVramBytes(_inner);
                    }
                }
            }

            private void ThrowIfLeaseDisposed()
            {
                ObjectDisposedException.ThrowIf(_lease.IsDisposed, _lease);
            }

            private void ObserveException(Exception ex)
            {
                if (IsDeviceLostException(ex))
                {
                    _lease.MarkDeviceLost(ex.Message);
                }
            }
        }
    }
}
