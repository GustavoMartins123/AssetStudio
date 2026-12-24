using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Caching;

public sealed class CachePinLease : IDisposable
{
    private Action? _release;

    internal CachePinLease(Action release)
    {
        _release = release;
    }

    public void Dispose()
    {
        Action? release = Interlocked.Exchange(ref _release, null);
        release?.Invoke();
    }
}

public sealed class ScanResistantCache<TKey, TValue> : ICacheParticipant, ICacheProjectMetricsProvider, IDisposable
    where TKey : notnull
{
    private const int VictimInspectionWindow = 8;

    private readonly object _gate = new();
    private readonly IEqualityComparer<TKey> _comparer;
    private readonly Dictionary<TKey, CacheNode> _entries;
    private readonly LinkedList<CacheNode> _probation = new();
    private readonly LinkedList<CacheNode> _protected = new();
    private readonly Dictionary<string, HashSet<TKey>> _bySource = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<TKey>> _byProject = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<TKey>> _byDependency = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProjectCounters> _projectCounters = new(StringComparer.Ordinal);
    private readonly Dictionary<TKey, ActiveFlight> _activeFlights;
    private readonly LinkedList<ActiveFlight> _activeFlightOrder = new();
    private readonly Dictionary<TKey, long> _invalidatedKeyEpochs;
    private readonly Dictionary<string, long> _invalidatedSourceEpochs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _invalidatedProjectEpochs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _invalidatedDependencyEpochs = new(StringComparer.Ordinal);
    private readonly SingleFlightCoalescer<TKey, (TValue Value, CacheEntryOptions Options)> _coalescer;
    private readonly Action<TKey, TValue>? _onEvicted;
    private readonly long _maxBytes;
    private readonly int _maxEntries;
    private readonly long _probationMaxBytes;
    private readonly long _protectedMaxBytes;
    private readonly int _probationMaxEntries;
    private readonly int _protectedMaxEntries;
    private IDisposable? _registryHandle;

    private long _probationBytes;
    private long _protectedBytes;
    private long _hits;
    private long _misses;
    private long _evictions;
    private long _reclaimedBytes;
    private double _estimatedTimeSavedMs;
    private double _totalRebuildTimeMs;
    private long _invalidEntries;
    private long _invalidationEpoch;
    private long _clearEpoch;
    private bool _disposed;

    public string Name { get; }
    public CacheCategory Category { get; }
    public CacheStorageTier Tier { get; }

    public ScanResistantCache(
        string name,
        CacheCategory category,
        CacheStorageTier tier = CacheStorageTier.Memory,
        long maxBytes = 0,
        int maxEntries = 0,
        double probationRatio = 0.25,
        CacheCoordinatorRegistry? registry = null,
        Action<TKey, TValue>? onEvicted = null,
        IEqualityComparer<TKey>? comparer = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Cache name must not be empty.", nameof(name));
        }

        if (double.IsNaN(probationRatio) || probationRatio <= 0.0 || probationRatio >= 1.0)
        {
            probationRatio = 0.25;
        }
        else
        {
            probationRatio = Math.Clamp(probationRatio, 0.05, 0.90);
        }

        Name = name;
        Category = category;
        Tier = tier;
        _maxBytes = maxBytes > 0 ? maxBytes : 0;
        _maxEntries = maxEntries > 0 ? maxEntries : 0;
        _onEvicted = onEvicted;
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
        _entries = new Dictionary<TKey, CacheNode>(_comparer);
        _activeFlights = new Dictionary<TKey, ActiveFlight>(_comparer);
        _invalidatedKeyEpochs = new Dictionary<TKey, long>(_comparer);
        _coalescer = new SingleFlightCoalescer<TKey, (TValue Value, CacheEntryOptions Options)>(_comparer);

        if (_maxBytes > 0)
        {
            if (_maxBytes == 1)
            {
                _probationMaxBytes = 1;
                _protectedMaxBytes = 0;
            }
            else
            {
                _probationMaxBytes = Math.Clamp((long)Math.Round(_maxBytes * probationRatio), 1L, _maxBytes - 1L);
                _protectedMaxBytes = _maxBytes - _probationMaxBytes;
            }
        }

        if (_maxEntries > 0)
        {
            if (_maxEntries == 1)
            {
                _probationMaxEntries = 1;
                _protectedMaxEntries = 0;
            }
            else
            {
                _probationMaxEntries = Math.Clamp((int)Math.Round(_maxEntries * probationRatio), 1, _maxEntries - 1);
                _protectedMaxEntries = _maxEntries - _probationMaxEntries;
            }
        }

        if (registry != null)
        {
            _registryHandle = registry.Register(this);
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public long ResidentBytes
    {
        get
        {
            lock (_gate)
            {
                return _probationBytes + _protectedBytes;
            }
        }
    }

    public long CoalescedWaiters => _coalescer.CoalescedWaiters;
    public long FactoryExecutions => _coalescer.TotalExecutions;

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_gate)
        {
            if (TryGetCoreLocked(key, recordMetrics: true, pin: false, out CacheNode? node))
            {
                value = node!.Value;
                return true;
            }
        }

        value = default!;
        return false;
    }

    public bool TryPin(TKey key, out TValue value, out CachePinLease lease)
    {
        CacheNode? pinnedNode = null;
        lock (_gate)
        {
            if (TryGetCoreLocked(key, recordMetrics: true, pin: true, out pinnedNode))
            {
                value = pinnedNode!.Value;
                lease = new CachePinLease(() => ReleasePin(pinnedNode));
                return true;
            }
        }

        value = default!;
        lease = new CachePinLease(static () => { });
        return false;
    }

    public void Set(TKey key, TValue value, CacheEntryOptions options = default)
    {
        List<(TKey Key, TValue Value)>? evicted = null;
        lock (_gate)
        {
            if (!_disposed)
            {
                evicted = SetCoreLocked(key, value, options);
            }
        }

        InvokeEvictedCallbacks(evicted);
    }

    public TValue GetOrAdd(
        TKey key,
        Func<TKey, (TValue Value, CacheEntryOptions Options)> factory,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ct.ThrowIfCancellationRequested();

        if (TryGet(key, out TValue existing))
        {
            return existing;
        }

        (TValue value, _) = _coalescer.Execute(
            key,
            k => BuildAndStore(k, factory),
            ct);
        return value;
    }

    public async Task<TValue> GetOrAddAsync(
        TKey key,
        Func<TKey, CancellationToken, Task<(TValue Value, CacheEntryOptions Options)>> factory,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ct.ThrowIfCancellationRequested();

        if (TryGet(key, out TValue existing))
        {
            return existing;
        }

        (TValue value, _) = await _coalescer.ExecuteAsync(
            key,
            (k, sharedCt) => BuildAndStoreAsync(k, factory, sharedCt),
            ct).ConfigureAwait(false);
        return value;
    }

    public bool InvalidateKey(TKey key)
    {
        List<(TKey Key, TValue Value)>? evicted = null;
        lock (_gate)
        {
            long epoch = ++_invalidationEpoch;
            if (_activeFlightOrder.Count > 0)
            {
                _invalidatedKeyEpochs[key] = epoch;
            }

            if (!_entries.TryGetValue(key, out CacheNode? node))
            {
                return false;
            }

            RemoveNodeLocked(node, isEviction: false, countAsInvalid: true, ref evicted);
        }

        InvokeEvictedCallbacks(evicted);
        return true;
    }

    public int InvalidateBySource(string sourceKey)
    {
        if (string.IsNullOrEmpty(sourceKey))
        {
            return 0;
        }

        int removed;
        List<(TKey Key, TValue Value)>? evicted = null;
        lock (_gate)
        {
            long epoch = ++_invalidationEpoch;
            if (_activeFlightOrder.Count > 0)
            {
                _invalidatedSourceEpochs[sourceKey] = epoch;
            }

            removed = RemoveByIndexLocked(_bySource, sourceKey, ref evicted);
        }

        InvokeEvictedCallbacks(evicted);
        return removed;
    }

    public int InvalidateByProject(string projectKey)
    {
        if (string.IsNullOrEmpty(projectKey))
        {
            return 0;
        }

        int removed;
        List<(TKey Key, TValue Value)>? evicted = null;
        lock (_gate)
        {
            long epoch = ++_invalidationEpoch;
            if (_activeFlightOrder.Count > 0)
            {
                _invalidatedProjectEpochs[projectKey] = epoch;
            }

            removed = RemoveByIndexLocked(_byProject, projectKey, ref evicted);
        }

        InvokeEvictedCallbacks(evicted);
        return removed;
    }

    public int InvalidateByDependency(string dependencyKey)
    {
        if (string.IsNullOrEmpty(dependencyKey))
        {
            return 0;
        }

        int removed;
        List<(TKey Key, TValue Value)>? evicted = null;
        lock (_gate)
        {
            long epoch = ++_invalidationEpoch;
            if (_activeFlightOrder.Count > 0)
            {
                _invalidatedDependencyEpochs[dependencyKey] = epoch;
            }

            removed = RemoveByIndexLocked(_byDependency, dependencyKey, ref evicted);
        }

        InvokeEvictedCallbacks(evicted);
        return removed;
    }

    public long TrimToFraction(double retainFraction)
    {
        if (double.IsNaN(retainFraction))
        {
            throw new ArgumentOutOfRangeException(nameof(retainFraction), "Retain fraction must not be NaN.");
        }

        double clamped = Math.Clamp(retainFraction, 0.0, 1.0);
        if (clamped >= 1.0)
        {
            return 0;
        }

        long reclaimed = 0;
        List<(TKey Key, TValue Value)>? evicted = null;
        lock (_gate)
        {
            long currentBytes = _probationBytes + _protectedBytes;
            int currentCount = _entries.Count;
            long targetBytes = (long)Math.Floor(currentBytes * clamped);
            int targetCount = (int)Math.Floor(currentCount * clamped);
            long nowTicks = Stopwatch.GetTimestamp();

            while ((_probationBytes + _protectedBytes > targetBytes || _entries.Count > targetCount)
                   && _entries.Count > 0)
            {
                CacheNode? victim = SelectVictimLocked(_probation, excludedNode: null, nowTicks)
                                    ?? SelectVictimLocked(_protected, excludedNode: null, nowTicks);
                if (victim == null)
                {
                    break;
                }

                reclaimed += victim.SizeBytes;
                RemoveNodeLocked(victim, isEviction: true, countAsInvalid: false, ref evicted);
            }
        }

        InvokeEvictedCallbacks(evicted);
        return reclaimed;
    }

    public void Clear()
    {
        List<(TKey Key, TValue Value)>? evicted = null;
        lock (_gate)
        {
            MarkAllFlightsInvalidatedLocked();
            ClearEntriesLocked(ref evicted);
        }

        InvokeEvictedCallbacks(evicted);
    }

    public void RecordInvalidEntries(long count, string? projectKey = null)
    {
        if (count <= 0)
        {
            return;
        }

        lock (_gate)
        {
            _invalidEntries += count;
            if (!string.IsNullOrEmpty(projectKey))
            {
                GetOrCreateProjectCountersLocked(projectKey).InvalidEntries += count;
            }
        }
    }

    public CacheMetricsSnapshot CaptureMetrics()
    {
        lock (_gate)
        {
            return new CacheMetricsSnapshot(
                Hits: _hits,
                Misses: _misses,
                Evictions: _evictions,
                ResidentBytes: _probationBytes + _protectedBytes,
                PersistedBytes: 0,
                ReclaimedBytes: _reclaimedBytes,
                EstimatedTimeSavedMs: _estimatedTimeSavedMs,
                TotalRebuildTimeMs: _totalRebuildTimeMs,
                InvalidEntries: _invalidEntries);
        }
    }

    public IReadOnlyDictionary<string, CacheProjectMetricsSnapshot> CaptureProjectMetrics()
    {
        lock (_gate)
        {
            if (_projectCounters.Count == 0)
            {
                return new Dictionary<string, CacheProjectMetricsSnapshot>(0, StringComparer.Ordinal);
            }

            var result = new Dictionary<string, CacheProjectMetricsSnapshot>(_projectCounters.Count, StringComparer.Ordinal);
            foreach (var (projectKey, counters) in _projectCounters)
            {
                result[projectKey] = new CacheProjectMetricsSnapshot(
                    ProjectKey: projectKey,
                    Hits: counters.Hits,
                    Misses: counters.Misses,
                    Evictions: counters.Evictions,
                    ResidentBytes: counters.ResidentBytes > 0 ? counters.ResidentBytes : 0,
                    PersistedBytes: 0,
                    ReclaimedBytes: counters.ReclaimedBytes,
                    EstimatedTimeSavedMs: counters.EstimatedTimeSavedMs,
                    TotalRebuildTimeMs: counters.TotalRebuildTimeMs,
                    InvalidEntries: counters.InvalidEntries);
            }

            return result;
        }
    }

    public void ClearProjectMetrics(string projectKey)
    {
        if (string.IsNullOrEmpty(projectKey))
        {
            return;
        }

        lock (_gate)
        {
            _projectCounters.Remove(projectKey);
        }
    }

    public void Dispose()
    {
        IDisposable? handle;
        List<(TKey Key, TValue Value)>? evicted = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            handle = _registryHandle;
            _registryHandle = null;
            MarkAllFlightsInvalidatedLocked();
            ClearEntriesLocked(ref evicted);
        }

        handle?.Dispose();
        InvokeEvictedCallbacks(evicted);
    }

    private (TValue Value, CacheEntryOptions Options) BuildAndStore(
        TKey key,
        Func<TKey, (TValue Value, CacheEntryOptions Options)> factory)
    {
        ActiveFlight flight;
        lock (_gate)
        {
            if (TryGetCoreLocked(key, recordMetrics: true, pin: false, out CacheNode? hitNode))
            {
                return (hitNode!.Value, default);
            }

            _misses++;
            flight = BeginFlightLocked(key);
        }

        long startTicks = Stopwatch.GetTimestamp();
        (TValue Value, CacheEntryOptions Options) produced;
        try
        {
            produced = factory(key);
        }
        catch
        {
            EndFlight(key, flight);
            throw;
        }

        double elapsedMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
        CacheEntryOptions effectiveOptions = NormalizeOptionsAfterBuild(produced.Options, elapsedMs);
        List<(TKey Key, TValue Value)>? evicted = null;

        lock (_gate)
        {
            _totalRebuildTimeMs += elapsedMs;
            if (!string.IsNullOrEmpty(effectiveOptions.ProjectKey))
            {
                ProjectCounters pc = GetOrCreateProjectCountersLocked(effectiveOptions.ProjectKey);
                pc.Misses++;
                pc.TotalRebuildTimeMs += elapsedMs;
            }

            bool invalidated = IsFlightInvalidatedLocked(key, flight, effectiveOptions);
            EndFlightLocked(key, flight);

            if (!_disposed && !invalidated)
            {
                evicted = SetCoreLocked(key, produced.Value, effectiveOptions);
            }
        }

        InvokeEvictedCallbacks(evicted);
        return (produced.Value, effectiveOptions);
    }

    private async Task<(TValue Value, CacheEntryOptions Options)> BuildAndStoreAsync(
        TKey key,
        Func<TKey, CancellationToken, Task<(TValue Value, CacheEntryOptions Options)>> factory,
        CancellationToken ct)
    {
        ActiveFlight flight;
        lock (_gate)
        {
            if (TryGetCoreLocked(key, recordMetrics: true, pin: false, out CacheNode? hitNode))
            {
                return (hitNode!.Value, default);
            }

            _misses++;
            flight = BeginFlightLocked(key);
        }

        long startTicks = Stopwatch.GetTimestamp();
        (TValue Value, CacheEntryOptions Options) produced;
        try
        {
            produced = await factory(key, ct).ConfigureAwait(false);
        }
        catch
        {
            EndFlight(key, flight);
            throw;
        }

        double elapsedMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
        CacheEntryOptions effectiveOptions = NormalizeOptionsAfterBuild(produced.Options, elapsedMs);
        List<(TKey Key, TValue Value)>? evicted = null;

        lock (_gate)
        {
            _totalRebuildTimeMs += elapsedMs;
            if (!string.IsNullOrEmpty(effectiveOptions.ProjectKey))
            {
                ProjectCounters pc = GetOrCreateProjectCountersLocked(effectiveOptions.ProjectKey);
                pc.Misses++;
                pc.TotalRebuildTimeMs += elapsedMs;
            }

            bool invalidated = IsFlightInvalidatedLocked(key, flight, effectiveOptions);
            EndFlightLocked(key, flight);

            if (!_disposed && !invalidated)
            {
                evicted = SetCoreLocked(key, produced.Value, effectiveOptions);
            }
        }

        InvokeEvictedCallbacks(evicted);
        return (produced.Value, effectiveOptions);
    }

    private static CacheEntryOptions NormalizeOptionsAfterBuild(CacheEntryOptions options, double elapsedMs)
    {
        double rebuildCost = options.RebuildCostMs > 0 && double.IsFinite(options.RebuildCostMs)
            ? options.RebuildCostMs
            : (double.IsFinite(elapsedMs) && elapsedMs > 0 ? elapsedMs : 0);
        return options with { RebuildCostMs = rebuildCost };
    }

    private ActiveFlight BeginFlightLocked(TKey key)
    {
        var flight = new ActiveFlight(_invalidationEpoch);
        flight.OrderNode = _activeFlightOrder.AddLast(flight);
        _activeFlights[key] = flight;
        return flight;
    }

    private void EndFlight(TKey key, ActiveFlight flight)
    {
        lock (_gate)
        {
            EndFlightLocked(key, flight);
        }
    }

    private void EndFlightLocked(TKey key, ActiveFlight flight)
    {
        if (_activeFlights.TryGetValue(key, out ActiveFlight? current) && ReferenceEquals(current, flight))
        {
            _activeFlights.Remove(key);
        }

        bool wasOldest = flight.OrderNode != null && ReferenceEquals(flight.OrderNode, _activeFlightOrder.First);
        if (flight.OrderNode != null)
        {
            _activeFlightOrder.Remove(flight.OrderNode);
            flight.OrderNode = null;
        }

        if (_activeFlightOrder.Count == 0)
        {
            _invalidatedKeyEpochs.Clear();
            _invalidatedSourceEpochs.Clear();
            _invalidatedProjectEpochs.Clear();
            _invalidatedDependencyEpochs.Clear();
        }
        else if (wasOldest)
        {
            long minActiveEpoch = _activeFlightOrder.First!.Value.StartEpoch;
            PruneEpochMapLocked(_invalidatedKeyEpochs, minActiveEpoch);
            PruneEpochMapLocked(_invalidatedSourceEpochs, minActiveEpoch);
            PruneEpochMapLocked(_invalidatedProjectEpochs, minActiveEpoch);
            PruneEpochMapLocked(_invalidatedDependencyEpochs, minActiveEpoch);
        }
    }

    private bool IsFlightInvalidatedLocked(TKey key, ActiveFlight flight, CacheEntryOptions options)
    {
        long startEpoch = flight.StartEpoch;
        if (_clearEpoch > startEpoch)
        {
            return true;
        }

        if (_invalidatedKeyEpochs.TryGetValue(key, out long keyEpoch) && keyEpoch > startEpoch)
        {
            return true;
        }

        if (!string.IsNullOrEmpty(options.SourceKey)
            && _invalidatedSourceEpochs.TryGetValue(options.SourceKey, out long sourceEpoch)
            && sourceEpoch > startEpoch)
        {
            return true;
        }

        if (!string.IsNullOrEmpty(options.ProjectKey)
            && _invalidatedProjectEpochs.TryGetValue(options.ProjectKey, out long projectEpoch)
            && projectEpoch > startEpoch)
        {
            return true;
        }

        if (options.Dependencies != null)
        {
            for (int i = 0; i < options.Dependencies.Count; i++)
            {
                string? dep = options.Dependencies[i];
                if (!string.IsNullOrEmpty(dep)
                    && _invalidatedDependencyEpochs.TryGetValue(dep, out long depEpoch)
                    && depEpoch > startEpoch)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void MarkAllFlightsInvalidatedLocked()
    {
        long epoch = ++_invalidationEpoch;
        if (_activeFlightOrder.Count > 0)
        {
            _clearEpoch = epoch;
        }
    }

    private static void PruneEpochMapLocked<TIndexKey>(Dictionary<TIndexKey, long> map, long minActiveEpoch)
        where TIndexKey : notnull
    {
        if (map.Count == 0)
        {
            return;
        }

        List<TIndexKey>? expired = null;
        foreach (var (k, epoch) in map)
        {
            if (epoch <= minActiveEpoch)
            {
                expired ??= new List<TIndexKey>();
                expired.Add(k);
            }
        }

        if (expired != null)
        {
            for (int i = 0; i < expired.Count; i++)
            {
                map.Remove(expired[i]);
            }
        }
    }

    private bool TryGetCoreLocked(TKey key, bool recordMetrics, bool pin, out CacheNode? node)
    {
        if (!_entries.TryGetValue(key, out node) || node.Removed)
        {
            node = null;
            return false;
        }

        long nowTicks = Stopwatch.GetTimestamp();
        node.AccessCount++;
        node.LastAccessTicks = nowTicks;
        if (pin)
        {
            node.PinCount++;
        }

        if (recordMetrics)
        {
            _hits++;
            if (node.RebuildCostMs > 0)
            {
                _estimatedTimeSavedMs += node.RebuildCostMs;
            }

            if (!string.IsNullOrEmpty(node.ProjectKey))
            {
                ProjectCounters pc = GetOrCreateProjectCountersLocked(node.ProjectKey);
                pc.Hits++;
                if (node.RebuildCostMs > 0)
                {
                    pc.EstimatedTimeSavedMs += node.RebuildCostMs;
                }
            }
        }

        if (node.Segment == Segment.Probation)
        {
            bool canPromote = (_maxEntries <= 0 || _protectedMaxEntries > 0)
                              && (_maxBytes <= 0 || _protectedMaxBytes > 0);
            if (canPromote && (node.AccessCount >= 2 || node.Priority >= CachePriority.High))
            {
                PromoteToProtectedLocked(node, nowTicks);
            }
            else if (node.ListNode != null)
            {
                _probation.Remove(node.ListNode);
                _probation.AddFirst(node.ListNode);
            }
        }
        else if (node.ListNode != null)
        {
            _protected.Remove(node.ListNode);
            _protected.AddFirst(node.ListNode);
        }

        return true;
    }

    private List<(TKey Key, TValue Value)>? SetCoreLocked(TKey key, TValue value, CacheEntryOptions options)
    {
        long sizeBytes = options.SizeBytes > 0 ? options.SizeBytes : 0;
        double rebuildCostMs = double.IsFinite(options.RebuildCostMs) && options.RebuildCostMs > 0
            ? options.RebuildCostMs
            : 0;
        string? projectKey = string.IsNullOrEmpty(options.ProjectKey) ? null : options.ProjectKey;
        string? sourceKey = string.IsNullOrEmpty(options.SourceKey) ? null : options.SourceKey;
        string[] dependencies = NormalizeDependencies(options.Dependencies);
        List<(TKey Key, TValue Value)>? evicted = null;

        if (_entries.TryGetValue(key, out CacheNode? existing))
        {
            RemoveNodeLocked(existing, isEviction: false, countAsInvalid: false, ref evicted);
        }

        // Admit any entry fitting within total capacity by demoting/evicting cold entries when needed.
        if (_maxBytes > 0 && sizeBytes > _maxBytes)
        {
            return evicted;
        }

        bool canEnterProtected = options.Priority >= CachePriority.High
                                 && (_maxEntries <= 0 || _protectedMaxEntries > 0)
                                 && (_maxBytes <= 0 || _protectedMaxBytes > 0);
        Segment initialSegment = canEnterProtected ? Segment.Protected : Segment.Probation;

        var node = new CacheNode(
            key,
            value,
            initialSegment,
            sizeBytes,
            rebuildCostMs,
            options.Priority,
            projectKey,
            sourceKey,
            dependencies,
            Stopwatch.GetTimestamp());

        _entries[key] = node;
        if (initialSegment == Segment.Protected)
        {
            node.ListNode = _protected.AddFirst(node);
            _protectedBytes += sizeBytes;
        }
        else
        {
            node.ListNode = _probation.AddFirst(node);
            _probationBytes += sizeBytes;
        }

        if (!string.IsNullOrEmpty(projectKey))
        {
            GetOrCreateProjectCountersLocked(projectKey).ResidentBytes += sizeBytes;
        }

        AddReverseIndexesLocked(node);
        long nowTicks = node.LastAccessTicks;
        if (initialSegment == Segment.Protected)
        {
            DemoteProtectedOverflowLocked(node, nowTicks);
        }

        EvictIfOverBudgetLocked(node, nowTicks, ref evicted);
        return evicted;
    }

    private void PromoteToProtectedLocked(CacheNode node, long nowTicks)
    {
        if (node.ListNode == null)
        {
            return;
        }

        _probation.Remove(node.ListNode);
        _probationBytes -= node.SizeBytes;
        node.Segment = Segment.Protected;
        _protected.AddFirst(node.ListNode);
        _protectedBytes += node.SizeBytes;

        DemoteProtectedOverflowLocked(node, nowTicks);
    }

    private void DemoteProtectedOverflowLocked(CacheNode excludedNode, long nowTicks)
    {
        while (IsProtectedOverBudgetLocked())
        {
            CacheNode? demotee = SelectVictimLocked(_protected, excludedNode, nowTicks);
            if (demotee?.ListNode == null)
            {
                break;
            }

            _protected.Remove(demotee.ListNode);
            _protectedBytes -= demotee.SizeBytes;
            demotee.Segment = Segment.Probation;
            _probation.AddFirst(demotee.ListNode);
            _probationBytes += demotee.SizeBytes;
        }
    }

    private void EvictIfOverBudgetLocked(CacheNode newlyInserted, long nowTicks, ref List<(TKey Key, TValue Value)>? evicted)
    {
        while (IsTotalOverBudgetLocked())
        {
            CacheNode? victim = SelectVictimLocked(_probation, newlyInserted, nowTicks);
            if (victim == null)
            {
                victim = SelectVictimLocked(_protected, newlyInserted, nowTicks);
            }

            if (victim == null)
            {
                break;
            }

            RemoveNodeLocked(victim, isEviction: true, countAsInvalid: false, ref evicted);
        }
    }

    private bool IsProtectedOverBudgetLocked()
    {
        if (_maxEntries > 0 && _protected.Count > _protectedMaxEntries)
        {
            return true;
        }

        if (_maxBytes > 0 && _protectedBytes > _protectedMaxBytes)
        {
            return true;
        }

        return false;
    }

    private bool IsTotalOverBudgetLocked()
    {
        if (_maxEntries > 0 && _entries.Count > _maxEntries)
        {
            return true;
        }

        if (_maxBytes > 0 && (_probationBytes + _protectedBytes) > _maxBytes)
        {
            return true;
        }

        return false;
    }

    private CacheNode? SelectVictimLocked(LinkedList<CacheNode> segment, CacheNode? excludedNode, long nowTicks)
    {
        CacheNode? best = null;
        double bestScore = double.PositiveInfinity;
        int inspected = 0;

        LinkedListNode<CacheNode>? cursor = segment.Last;
        while (cursor != null && inspected < VictimInspectionWindow)
        {
            CacheNode candidate = cursor.Value;
            cursor = cursor.Previous;

            if (ReferenceEquals(candidate, excludedNode) || candidate.PinCount > 0)
            {
                continue;
            }

            double score = ComputeEvictionScore(candidate, nowTicks);
            inspected++;
            if (score < bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        return best;
    }

    private double ComputeEvictionScore(CacheNode node, long nowTicks)
    {
        double priorityWeight = node.Priority switch
        {
            CachePriority.Speculative => 0.25,
            CachePriority.Low => 0.6,
            CachePriority.Normal => 1.0,
            CachePriority.High => 4.0,
            CachePriority.Pinned => 1e12,
            _ => 1.0
        };

        double frequency = 1.0 + Math.Log2(1.0 + node.AccessCount);
        double rebuildFactor = 1.0 + Math.Log2(1.0 + Math.Max(0.0, node.RebuildCostMs));
        double ageSeconds = Math.Max(0.0, (nowTicks - node.LastAccessTicks) / (double)Stopwatch.Frequency);
        double value = priorityWeight * frequency * rebuildFactor / (1.0 + ageSeconds);

        if (_maxBytes <= 0)
        {
            return value;
        }

        double effectiveSize = node.SizeBytes > 0 ? node.SizeBytes : 1024.0;
        return value / effectiveSize;
    }

    private int RemoveByIndexLocked(
        Dictionary<string, HashSet<TKey>> index,
        string indexKey,
        ref List<(TKey Key, TValue Value)>? evicted)
    {
        if (!index.TryGetValue(indexKey, out HashSet<TKey>? keys) || keys.Count == 0)
        {
            return 0;
        }

        var snapshot = new List<TKey>(keys);
        int removed = 0;
        for (int i = 0; i < snapshot.Count; i++)
        {
            if (_entries.TryGetValue(snapshot[i], out CacheNode? node))
            {
                RemoveNodeLocked(node, isEviction: false, countAsInvalid: true, ref evicted);
                removed++;
            }
        }

        return removed;
    }

    private void ClearEntriesLocked(ref List<(TKey Key, TValue Value)>? evicted)
    {
        foreach (CacheNode node in _entries.Values)
        {
            node.Removed = true;
            node.ListNode = null;
            if (!string.IsNullOrEmpty(node.ProjectKey))
            {
                GetOrCreateProjectCountersLocked(node.ProjectKey).ResidentBytes -= node.SizeBytes;
            }

            if (node.PinCount == 0)
            {
                AddEvictedItem(node, ref evicted);
            }
            else
            {
                node.PendingEvictionCallback = true;
            }
        }

        _entries.Clear();
        _probation.Clear();
        _protected.Clear();
        _bySource.Clear();
        _byProject.Clear();
        _byDependency.Clear();
        _probationBytes = 0;
        _protectedBytes = 0;
    }

    private void RemoveNodeLocked(
        CacheNode node,
        bool isEviction,
        bool countAsInvalid,
        ref List<(TKey Key, TValue Value)>? evicted)
    {
        if (node.Removed)
        {
            return;
        }

        node.Removed = true;
        _entries.Remove(node.Key);
        RemoveReverseIndexesLocked(node);

        if (node.ListNode != null)
        {
            if (node.Segment == Segment.Protected)
            {
                _protected.Remove(node.ListNode);
                _protectedBytes -= node.SizeBytes;
            }
            else
            {
                _probation.Remove(node.ListNode);
                _probationBytes -= node.SizeBytes;
            }

            node.ListNode = null;
        }

        ProjectCounters? projectCounters = !string.IsNullOrEmpty(node.ProjectKey)
            ? GetOrCreateProjectCountersLocked(node.ProjectKey)
            : null;
        if (projectCounters != null)
        {
            projectCounters.ResidentBytes -= node.SizeBytes;
        }

        if (isEviction)
        {
            _evictions++;
            _reclaimedBytes += node.SizeBytes;
            if (projectCounters != null)
            {
                projectCounters.Evictions++;
                projectCounters.ReclaimedBytes += node.SizeBytes;
            }
        }
        else if (countAsInvalid)
        {
            _invalidEntries++;
            _reclaimedBytes += node.SizeBytes;
            if (projectCounters != null)
            {
                projectCounters.InvalidEntries++;
                projectCounters.ReclaimedBytes += node.SizeBytes;
            }
        }

        if (node.PinCount == 0)
        {
            AddEvictedItem(node, ref evicted);
        }
        else
        {
            node.PendingEvictionCallback = true;
        }
    }

    private void ReleasePin(CacheNode node)
    {
        bool invokeCallback = false;
        lock (_gate)
        {
            if (node.PinCount > 0)
            {
                node.PinCount--;
            }

            if (node.PinCount == 0 && node.PendingEvictionCallback)
            {
                node.PendingEvictionCallback = false;
                invokeCallback = true;
            }
        }

        if (invokeCallback && _onEvicted != null)
        {
            _onEvicted(node.Key, node.Value);
        }
    }

    private void AddEvictedItem(CacheNode node, ref List<(TKey Key, TValue Value)>? evicted)
    {
        if (_onEvicted == null)
        {
            return;
        }

        evicted ??= new List<(TKey Key, TValue Value)>();
        evicted.Add((node.Key, node.Value));
    }

    private void InvokeEvictedCallbacks(List<(TKey Key, TValue Value)>? evicted)
    {
        if (_onEvicted == null || evicted == null || evicted.Count == 0)
        {
            return;
        }

        for (int i = 0; i < evicted.Count; i++)
        {
            _onEvicted(evicted[i].Key, evicted[i].Value);
        }
    }

    private void AddReverseIndexesLocked(CacheNode node)
    {
        if (!string.IsNullOrEmpty(node.SourceKey))
        {
            AddIndexKeyLocked(_bySource, node.SourceKey, node.Key);
        }

        if (!string.IsNullOrEmpty(node.ProjectKey))
        {
            AddIndexKeyLocked(_byProject, node.ProjectKey, node.Key);
        }

        for (int i = 0; i < node.Dependencies.Length; i++)
        {
            AddIndexKeyLocked(_byDependency, node.Dependencies[i], node.Key);
        }
    }

    private void RemoveReverseIndexesLocked(CacheNode node)
    {
        if (!string.IsNullOrEmpty(node.SourceKey))
        {
            RemoveIndexKeyLocked(_bySource, node.SourceKey, node.Key);
        }

        if (!string.IsNullOrEmpty(node.ProjectKey))
        {
            RemoveIndexKeyLocked(_byProject, node.ProjectKey, node.Key);
        }

        for (int i = 0; i < node.Dependencies.Length; i++)
        {
            RemoveIndexKeyLocked(_byDependency, node.Dependencies[i], node.Key);
        }
    }

    private void AddIndexKeyLocked(Dictionary<string, HashSet<TKey>> index, string indexKey, TKey entryKey)
    {
        if (!index.TryGetValue(indexKey, out HashSet<TKey>? bucket))
        {
            bucket = new HashSet<TKey>(_comparer);
            index[indexKey] = bucket;
        }

        bucket.Add(entryKey);
    }

    private static void RemoveIndexKeyLocked(Dictionary<string, HashSet<TKey>> index, string indexKey, TKey entryKey)
    {
        if (!index.TryGetValue(indexKey, out HashSet<TKey>? bucket))
        {
            return;
        }

        bucket.Remove(entryKey);
        if (bucket.Count == 0)
        {
            index.Remove(indexKey);
        }
    }

    private ProjectCounters GetOrCreateProjectCountersLocked(string projectKey)
    {
        if (!_projectCounters.TryGetValue(projectKey, out ProjectCounters? counters))
        {
            counters = new ProjectCounters();
            _projectCounters[projectKey] = counters;
        }

        return counters;
    }

    private static string[] NormalizeDependencies(IReadOnlyList<string>? dependencies)
    {
        if (dependencies == null || dependencies.Count == 0)
        {
            return Array.Empty<string>();
        }

        var unique = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < dependencies.Count; i++)
        {
            string? dep = dependencies[i];
            if (!string.IsNullOrEmpty(dep))
            {
                unique.Add(dep);
            }
        }

        if (unique.Count == 0)
        {
            return Array.Empty<string>();
        }

        var result = new string[unique.Count];
        unique.CopyTo(result);
        return result;
    }

    private enum Segment : byte
    {
        Probation = 0,
        Protected = 1
    }

    private sealed class ActiveFlight
    {
        public readonly long StartEpoch;
        public LinkedListNode<ActiveFlight>? OrderNode;

        public ActiveFlight(long startEpoch)
        {
            StartEpoch = startEpoch;
        }
    }

    private sealed class ProjectCounters
    {
        public long Hits;
        public long Misses;
        public long Evictions;
        public long ResidentBytes;
        public long ReclaimedBytes;
        public double EstimatedTimeSavedMs;
        public double TotalRebuildTimeMs;
        public long InvalidEntries;
    }

    private sealed class CacheNode
    {
        public readonly TKey Key;
        public readonly TValue Value;
        public readonly long SizeBytes;
        public readonly double RebuildCostMs;
        public readonly CachePriority Priority;
        public readonly string? ProjectKey;
        public readonly string? SourceKey;
        public readonly string[] Dependencies;

        public Segment Segment;
        public LinkedListNode<CacheNode>? ListNode;
        public long AccessCount = 1;
        public long LastAccessTicks;
        public int PinCount;
        public bool Removed;
        public bool PendingEvictionCallback;

        public CacheNode(
            TKey key,
            TValue value,
            Segment segment,
            long sizeBytes,
            double rebuildCostMs,
            CachePriority priority,
            string? projectKey,
            string? sourceKey,
            string[] dependencies,
            long lastAccessTicks)
        {
            Key = key;
            Value = value;
            Segment = segment;
            SizeBytes = sizeBytes;
            RebuildCostMs = rebuildCostMs;
            Priority = priority;
            ProjectKey = projectKey;
            SourceKey = sourceKey;
            Dependencies = dependencies;
            LastAccessTicks = lastAccessTicks;
        }
    }
}
