#nullable enable
using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Performance;

public sealed class PerformanceMetricsHub
{
    private static readonly Lazy<PerformanceMetricsHub> s_default = new(() => new PerformanceMetricsHub());

    public static PerformanceMetricsHub Default => s_default.Value;

    private static readonly int LoadStageCount = Enum.GetValues<PerformanceLoadStage>().Length;
    private static readonly int ExportStageCount = Enum.GetValues<PerformanceExportStage>().Length;
    private static readonly int OperationKindCount = Enum.GetValues<PerformanceOperationKind>().Length;

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct PaddedIoShard
    {
        [FieldOffset(0)]
        public long ReadOps;
        [FieldOffset(8)]
        public long ReadBytes;
        [FieldOffset(16)]
        public long WriteOps;
        [FieldOffset(24)]
        public long WriteBytes;
        [FieldOffset(32)]
        public long SeekOps;
    }

    private sealed class StreamingDurationAccumulator
    {
        // Log2 histogram spanning 2^-10 ms (~0.001 ms) to 2^30 ms (~12 days) with 8 linear sub-buckets per octave.
        // True min, max, sum, count, and last remain exact for arbitrarily large or small durations.
        private const int MinExponent = -10;
        private const int MaxExponent = 30;
        private const int SubBucketsPerOctave = 8;
        private const int TotalBuckets = (MaxExponent - MinExponent) * SubBucketsPerOctave;

        private readonly object _gate = new();
        private long _count;
        private double _totalMs;
        private double _minMs = double.PositiveInfinity;
        private double _maxMs;
        private double _lastMs;
        private long[]? _buckets;

        public void Record(double elapsedMs)
        {
            if (double.IsNaN(elapsedMs) || double.IsInfinity(elapsedMs))
            {
                return;
            }

            double clamped = elapsedMs < 0 ? 0 : elapsedMs;
            int bucketIndex = MapToBucket(clamped);

            lock (_gate)
            {
                _count++;
                _totalMs += clamped;
                if (clamped < _minMs)
                {
                    _minMs = clamped;
                }
                if (clamped > _maxMs)
                {
                    _maxMs = clamped;
                }
                _lastMs = clamped;
                _buckets ??= new long[TotalBuckets];
                _buckets[bucketIndex]++;
            }
        }

        public PerformanceDurationSummary Snapshot()
        {
            lock (_gate)
            {
                if (_count == 0)
                {
                    return PerformanceDurationSummary.Empty;
                }

                double mean = _totalMs / _count;
                if (_count == 1 || _buckets == null)
                {
                    return new PerformanceDurationSummary(
                        _count,
                        _totalMs,
                        _minMs,
                        mean,
                        _minMs,
                        _maxMs,
                        _maxMs,
                        _maxMs,
                        _lastMs);
                }

                double p50 = ComputeQuantileLocked(0.50);
                double p95 = ComputeQuantileLocked(0.95);
                double p99 = ComputeQuantileLocked(0.99);
                return new PerformanceDurationSummary(
                    _count,
                    _totalMs,
                    _minMs,
                    mean,
                    p50,
                    p95,
                    p99,
                    _maxMs,
                    _lastMs);
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _count = 0;
                _totalMs = 0;
                _minMs = double.PositiveInfinity;
                _maxMs = 0;
                _lastMs = 0;
                if (_buckets != null)
                {
                    Array.Clear(_buckets, 0, _buckets.Length);
                }
            }
        }

        private static int MapToBucket(double valueMs)
        {
            if (valueMs <= 0)
            {
                return 0;
            }

            double minValue = Math.ScaleB(1.0, MinExponent);
            if (valueMs < minValue)
            {
                return 0;
            }

            double maxValue = Math.ScaleB(1.0, MaxExponent);
            if (valueMs >= maxValue)
            {
                return TotalBuckets - 1;
            }

            int exponent = Math.ILogB(valueMs);
            if (exponent < MinExponent)
            {
                return 0;
            }
            if (exponent >= MaxExponent)
            {
                return TotalBuckets - 1;
            }

            double normalized = Math.ScaleB(valueMs, -exponent) - 1.0;
            int sub = (int)(normalized * SubBucketsPerOctave);
            if (sub < 0)
            {
                sub = 0;
            }
            else if (sub >= SubBucketsPerOctave)
            {
                sub = SubBucketsPerOctave - 1;
            }

            return ((exponent - MinExponent) * SubBucketsPerOctave) + sub;
        }

        private double ComputeQuantileLocked(double quantile)
        {
            var buckets = _buckets!;
            double targetRank = quantile * _count;
            long cumulative = 0;

            for (int i = 0; i < buckets.Length; i++)
            {
                long countInBucket = buckets[i];
                if (countInBucket == 0)
                {
                    continue;
                }

                if (cumulative + countInBucket >= targetRank)
                {
                    int octave = (i / SubBucketsPerOctave) + MinExponent;
                    int sub = i % SubBucketsPerOctave;
                    double lo = Math.ScaleB(1.0 + ((double)sub / SubBucketsPerOctave), octave);
                    double hi = Math.ScaleB(1.0 + ((double)(sub + 1) / SubBucketsPerOctave), octave);
                    double fraction = (targetRank - cumulative) / countInBucket;
                    double interpolated = lo + ((hi - lo) * Math.Clamp(fraction, 0.0, 1.0));
                    return Math.Clamp(interpolated, _minMs, _maxMs);
                }

                cumulative += countInBucket;
            }

            return _maxMs;
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class DetailedSessionLease : IDisposable
    {
        private PerformanceMetricsHub? _hub;

        public DetailedSessionLease(PerformanceMetricsHub hub)
        {
            _hub = hub;
        }

        public void Dispose()
        {
            var hub = Interlocked.Exchange(ref _hub, null);
            hub?.ReleaseDetailedSession();
        }
    }

    private sealed class OperationScopeLease : IDisposable
    {
        private PerformanceMetricsHub? _hub;
        private readonly int _kindIndex;

        public OperationScopeLease(PerformanceMetricsHub hub, int kindIndex)
        {
            _hub = hub;
            _kindIndex = kindIndex;
        }

        public void Dispose()
        {
            var hub = Interlocked.Exchange(ref _hub, null);
            if (hub != null)
            {
                Interlocked.Decrement(ref hub._activeOperations[_kindIndex]);
            }
        }
    }

    private sealed class ProviderRegistrationLease : IDisposable
    {
        private PerformanceMetricsHub? _hub;
        private readonly IPerformanceMetricProvider _provider;

        public ProviderRegistrationLease(PerformanceMetricsHub hub, IPerformanceMetricProvider provider)
        {
            _hub = hub;
            _provider = provider;
        }

        public void Dispose()
        {
            var hub = Interlocked.Exchange(ref _hub, null);
            hub?.UnregisterProvider(_provider);
        }
    }

    private readonly object _stateLock = new();
    private readonly object _providerLock = new();
    private readonly PaddedIoShard[] _ioShards;
    private readonly int _shardMask;
    private readonly int[] _activeOperations;
    private readonly StreamingDurationAccumulator[] _loadDurations;
    private readonly StreamingDurationAccumulator[] _exportDurations;
    private readonly StreamingDurationAccumulator _frameTotalMs = new();
    private readonly StreamingDurationAccumulator _framePrepMs = new();
    private readonly StreamingDurationAccumulator _frameDrawMs = new();
    private readonly StreamingDurationAccumulator _framePostMs = new();
    private readonly StreamingDurationAccumulator _frameCopyMs = new();
    private readonly StreamingDurationAccumulator _frameGpuMs = new();

    private int _manualDetailedEnabled;
    private int _detailedSessionCount;
    private int _detailedActive;
    private long _exportedItemCount;
    private string _lastFrameBackend = "None";
    private int _hasFrameSamples;
    private int _hasGpuFrameSamples;
    private IPerformanceMetricProvider[] _providers = Array.Empty<IPerformanceMetricProvider>();
    private Action[] _resetCallbacks = Array.Empty<Action>();

    public PerformanceMetricsHub()
    {
        int shardCount = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, Environment.ProcessorCount));
        _ioShards = new PaddedIoShard[shardCount];
        _shardMask = shardCount - 1;
        _activeOperations = new int[OperationKindCount];

        _loadDurations = new StreamingDurationAccumulator[LoadStageCount];
        for (int i = 0; i < _loadDurations.Length; i++)
        {
            _loadDurations[i] = new StreamingDurationAccumulator();
        }

        _exportDurations = new StreamingDurationAccumulator[ExportStageCount];
        for (int i = 0; i < _exportDurations.Length; i++)
        {
            _exportDurations[i] = new StreamingDurationAccumulator();
        }
    }

    public bool IsDetailedCollectionEnabled => Volatile.Read(ref _detailedActive) != 0;

    public IDisposable BeginDetailedSession()
    {
        lock (_stateLock)
        {
            _detailedSessionCount++;
            Volatile.Write(ref _detailedActive, 1);
        }

        return new DetailedSessionLease(this);
    }

    public void SetDetailedCollectionEnabled(bool enabled)
    {
        lock (_stateLock)
        {
            _manualDetailedEnabled = enabled ? 1 : 0;
            Volatile.Write(ref _detailedActive, (_manualDetailedEnabled != 0 || _detailedSessionCount > 0) ? 1 : 0);
        }
    }

    public void ResetCounters()
    {
        for (int i = 0; i < _ioShards.Length; i++)
        {
            Interlocked.Exchange(ref _ioShards[i].ReadOps, 0);
            Interlocked.Exchange(ref _ioShards[i].ReadBytes, 0);
            Interlocked.Exchange(ref _ioShards[i].WriteOps, 0);
            Interlocked.Exchange(ref _ioShards[i].WriteBytes, 0);
            Interlocked.Exchange(ref _ioShards[i].SeekOps, 0);
        }

        for (int i = 0; i < _loadDurations.Length; i++)
        {
            _loadDurations[i].Reset();
        }

        for (int i = 0; i < _exportDurations.Length; i++)
        {
            _exportDurations[i].Reset();
        }

        Interlocked.Exchange(ref _exportedItemCount, 0);
        _frameTotalMs.Reset();
        _framePrepMs.Reset();
        _frameDrawMs.Reset();
        _framePostMs.Reset();
        _frameCopyMs.Reset();
        _frameGpuMs.Reset();
        Volatile.Write(ref _hasFrameSamples, 0);
        Volatile.Write(ref _hasGpuFrameSamples, 0);
        Volatile.Write(ref _lastFrameBackend, "None");

        var resetCallbacks = Volatile.Read(ref _resetCallbacks);
        for (int i = 0; i < resetCallbacks.Length; i++)
        {
            try
            {
                resetCallbacks[i]();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
    }

    public void RecordIoRead(long bytes, long ops = 1)
    {
        if (!IsDetailedCollectionEnabled)
        {
            return;
        }

        ref var shard = ref _ioShards[Environment.CurrentManagedThreadId & _shardMask];
        if (ops > 0)
        {
            Interlocked.Add(ref shard.ReadOps, ops);
        }
        if (bytes > 0)
        {
            Interlocked.Add(ref shard.ReadBytes, bytes);
        }
    }

    public void RecordIoWrite(long bytes, long ops = 1)
    {
        if (!IsDetailedCollectionEnabled)
        {
            return;
        }

        ref var shard = ref _ioShards[Environment.CurrentManagedThreadId & _shardMask];
        if (ops > 0)
        {
            Interlocked.Add(ref shard.WriteOps, ops);
        }
        if (bytes > 0)
        {
            Interlocked.Add(ref shard.WriteBytes, bytes);
        }
    }

    public void RecordIoSeek(long ops = 1)
    {
        if (!IsDetailedCollectionEnabled || ops <= 0)
        {
            return;
        }

        ref var shard = ref _ioShards[Environment.CurrentManagedThreadId & _shardMask];
        Interlocked.Add(ref shard.SeekOps, ops);
    }

    public void RecordLoadDuration(PerformanceLoadStage stage, double elapsedMs)
    {
        if (!IsDetailedCollectionEnabled)
        {
            return;
        }

        int index = (int)stage;
        if ((uint)index < (uint)_loadDurations.Length)
        {
            _loadDurations[index].Record(elapsedMs);
        }
    }

    public void RecordExportDuration(PerformanceExportStage stage, double elapsedMs, long items = 0)
    {
        if (!IsDetailedCollectionEnabled)
        {
            return;
        }

        int index = (int)stage;
        if ((uint)index < (uint)_exportDurations.Length)
        {
            _exportDurations[index].Record(elapsedMs);
        }

        if (items > 0)
        {
            Interlocked.Add(ref _exportedItemCount, items);
        }
    }

    public void RecordFrameTime(
        string backendName,
        double totalMs,
        double preparationMs = 0,
        double drawMs = 0,
        double postProcessingMs = 0,
        double finalCopyMs = 0,
        double? gpuFrameMs = null)
    {
        if (!IsDetailedCollectionEnabled)
        {
            return;
        }

        Volatile.Write(ref _lastFrameBackend, SanitizeBackendName(backendName));

        _frameTotalMs.Record(totalMs);
        if (preparationMs > 0)
        {
            _framePrepMs.Record(preparationMs);
        }
        if (drawMs > 0)
        {
            _frameDrawMs.Record(drawMs);
        }
        if (postProcessingMs > 0)
        {
            _framePostMs.Record(postProcessingMs);
        }
        if (finalCopyMs > 0)
        {
            _frameCopyMs.Record(finalCopyMs);
        }
        if (gpuFrameMs.HasValue)
        {
            _frameGpuMs.Record(gpuFrameMs.Value);
            Volatile.Write(ref _hasGpuFrameSamples, 1);
        }

        Volatile.Write(ref _hasFrameSamples, 1);
    }

    public IDisposable BeginOperationScope(PerformanceOperationKind kind)
    {
        if (!IsDetailedCollectionEnabled)
        {
            return NoopDisposable.Instance;
        }

        int index = (int)kind;
        if ((uint)index >= (uint)_activeOperations.Length)
        {
            return NoopDisposable.Instance;
        }

        Interlocked.Increment(ref _activeOperations[index]);
        return new OperationScopeLease(this, index);
    }

    public IDisposable RegisterProvider(IPerformanceMetricProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        lock (_providerLock)
        {
            for (int i = 0; i < _providers.Length; i++)
            {
                if (ReferenceEquals(_providers[i], provider))
                {
                    return NoopDisposable.Instance;
                }
            }

            var next = new IPerformanceMetricProvider[_providers.Length + 1];
            Array.Copy(_providers, next, _providers.Length);
            next[^1] = provider;
            Volatile.Write(ref _providers, next);
        }

        return new ProviderRegistrationLease(this, provider);
    }

    internal void RegisterResetCallback(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        lock (_providerLock)
        {
            for (int i = 0; i < _resetCallbacks.Length; i++)
            {
                if (ReferenceEquals(_resetCallbacks[i], callback))
                {
                    return;
                }
            }

            var next = new Action[_resetCallbacks.Length + 1];
            Array.Copy(_resetCallbacks, next, _resetCallbacks.Length);
            next[^1] = callback;
            Volatile.Write(ref _resetCallbacks, next);
        }
    }

    public PerformanceMetricSnapshot CaptureSnapshot(PerformanceSnapshotRequest? request = null)
    {
        bool includeOsProbes = request?.IncludeProcessOsProbes ?? true;
        bool detailedEnabled = IsDetailedCollectionEnabled;
        var builder = new PerformanceMetricSnapshotBuilder();

        long readOps = 0;
        long readBytes = 0;
        long writeOps = 0;
        long writeBytes = 0;
        long seekOps = 0;
        for (int i = 0; i < _ioShards.Length; i++)
        {
            readOps += Interlocked.Read(ref _ioShards[i].ReadOps);
            readBytes += Interlocked.Read(ref _ioShards[i].ReadBytes);
            writeOps += Interlocked.Read(ref _ioShards[i].WriteOps);
            writeBytes += Interlocked.Read(ref _ioShards[i].WriteBytes);
            seekOps += Interlocked.Read(ref _ioShards[i].SeekOps);
        }

        builder.IoReadOps = readOps;
        builder.IoReadBytes = readBytes;
        builder.IoWriteOps = writeOps;
        builder.IoWriteBytes = writeBytes;
        builder.IoSeekOps = seekOps;

        var opKinds = Enum.GetValues<PerformanceOperationKind>();
        for (int i = 0; i < opKinds.Length; i++)
        {
            int count = Volatile.Read(ref _activeOperations[i]);
            if (count > 0)
            {
                builder.AddActiveOperation(opKinds[i].ToString(), count);
            }
        }

        var loadStages = Enum.GetValues<PerformanceLoadStage>();
        for (int i = 0; i < loadStages.Length; i++)
        {
            builder.LoadingStages.Add(new PerformanceStageTimingEntry(loadStages[i].ToString(), _loadDurations[i].Snapshot()));
        }

        var exportStages = Enum.GetValues<PerformanceExportStage>();
        for (int i = 0; i < exportStages.Length; i++)
        {
            builder.ExportStages.Add(new PerformanceStageTimingEntry(exportStages[i].ToString(), _exportDurations[i].Snapshot()));
        }
        builder.ExportedItemCount = Interlocked.Read(ref _exportedItemCount);

        if (Volatile.Read(ref _hasFrameSamples) != 0)
        {
            builder.FrameTimes = new PerformanceFrameTimeSnapshot(
                IsAvailable: true,
                BackendName: Volatile.Read(ref _lastFrameBackend),
                TotalFrameMs: _frameTotalMs.Snapshot(),
                PreparationMs: _framePrepMs.Snapshot(),
                DrawMs: _frameDrawMs.Snapshot(),
                PostProcessingMs: _framePostMs.Snapshot(),
                FinalCopyMs: _frameCopyMs.Snapshot(),
                GpuFrameMs: Volatile.Read(ref _hasGpuFrameSamples) != 0 ? _frameGpuMs.Snapshot() : null);
        }

        var providers = Volatile.Read(ref _providers);
        for (int i = 0; i < providers.Length; i++)
        {
            try
            {
                providers[i].Populate(builder);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        if (includeOsProbes)
        {
            PopulateProcessOsProbes(builder);
        }

        return builder.Build(DateTimeOffset.UtcNow, detailedEnabled);
    }

    private static string SanitizeBackendName(string? backendName)
    {
        if (string.IsNullOrWhiteSpace(backendName))
        {
            return "Unknown";
        }

        string trimmed = backendName.Trim();
        if (trimmed.Contains("Direct3D", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("D3D11", StringComparison.OrdinalIgnoreCase))
        {
            return "Direct3D11";
        }
        if (trimmed.Contains("Vulkan", StringComparison.OrdinalIgnoreCase))
        {
            return "Vulkan";
        }
        if (trimmed.Contains("OpenGL", StringComparison.OrdinalIgnoreCase))
        {
            return "OpenGL";
        }
        if (trimmed.Contains("Metal", StringComparison.OrdinalIgnoreCase))
        {
            return "Metal";
        }
        if (trimmed.Contains("Software", StringComparison.OrdinalIgnoreCase))
        {
            return "Software";
        }

        return "Unknown";
    }

    private void ReleaseDetailedSession()
    {
        lock (_stateLock)
        {
            if (_detailedSessionCount > 0)
            {
                _detailedSessionCount--;
            }
            Volatile.Write(ref _detailedActive, (_manualDetailedEnabled != 0 || _detailedSessionCount > 0) ? 1 : 0);
        }
    }

    private void UnregisterProvider(IPerformanceMetricProvider provider)
    {
        lock (_providerLock)
        {
            int idx = -1;
            for (int i = 0; i < _providers.Length; i++)
            {
                if (ReferenceEquals(_providers[i], provider))
                {
                    idx = i;
                    break;
                }
            }

            if (idx < 0)
            {
                return;
            }

            if (_providers.Length == 1)
            {
                Volatile.Write(ref _providers, Array.Empty<IPerformanceMetricProvider>());
                return;
            }

            var next = new IPerformanceMetricProvider[_providers.Length - 1];
            if (idx > 0)
            {
                Array.Copy(_providers, 0, next, 0, idx);
            }
            if (idx < _providers.Length - 1)
            {
                Array.Copy(_providers, idx + 1, next, idx, _providers.Length - idx - 1);
            }
            Volatile.Write(ref _providers, next);
        }
    }

    private static void PopulateProcessOsProbes(PerformanceMetricSnapshotBuilder builder)
    {
        bool needRam = builder.Ram == null || !builder.Ram.IsAvailable;
        bool needHandles = !builder.IsProcessOsHandleCountAvailable;
        if (!needRam && !needHandles)
        {
            return;
        }

        long workingSet = 0;
        long privateBytes = 0;
        int handleCount = 0;
        bool handlesOk = false;
        bool processOk = false;

        try
        {
            using var process = Process.GetCurrentProcess();
            if (needRam)
            {
                workingSet = process.WorkingSet64;
                privateBytes = process.PrivateMemorySize64;
                processOk = true;
            }
            if (needHandles)
            {
                handleCount = process.HandleCount;
                handlesOk = true;
            }
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        if (needHandles && handlesOk)
        {
            builder.IsProcessOsHandleCountAvailable = true;
            builder.ProcessOsHandleCount = handleCount;
        }

        if (needRam)
        {
            try
            {
                var gcInfo = GC.GetGCMemoryInfo();
                long totalPhys = gcInfo.TotalAvailableMemoryBytes;
                long availPhys = totalPhys > 0
                    ? Math.Max(0, totalPhys - gcInfo.MemoryLoadBytes)
                    : 0;
                builder.Ram = new PerformanceRamSnapshot(
                    IsAvailable: processOk || totalPhys > 0,
                    WorkingSetBytes: workingSet,
                    PrivateMemoryBytes: privateBytes,
                    ManagedHeapBytes: GC.GetTotalMemory(forceFullCollection: false),
                    TotalPhysicalBytes: totalPhys,
                    AvailablePhysicalBytes: availPhys,
                    Gen0Collections: GC.CollectionCount(0),
                    Gen1Collections: GC.CollectionCount(1),
                    Gen2Collections: GC.CollectionCount(2),
                    GcPauseTimePercentage: gcInfo.PauseTimePercentage);
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException)
            {
                if (processOk)
                {
                    builder.Ram = new PerformanceRamSnapshot(
                        IsAvailable: true,
                        WorkingSetBytes: workingSet,
                        PrivateMemoryBytes: privateBytes,
                        ManagedHeapBytes: GC.GetTotalMemory(forceFullCollection: false),
                        TotalPhysicalBytes: 0,
                        AvailablePhysicalBytes: 0,
                        Gen0Collections: GC.CollectionCount(0),
                        Gen1Collections: GC.CollectionCount(1),
                        Gen2Collections: GC.CollectionCount(2),
                        GcPauseTimePercentage: 0);
                }
            }
        }
    }
}
