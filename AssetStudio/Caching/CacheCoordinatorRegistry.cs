using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Caching;

public sealed class CacheCoordinatorRegistry
{
    private static readonly CacheCategory[] s_allCategories = Enum.GetValues<CacheCategory>();
    private static readonly CacheCoordinatorRegistry s_default = new();

    private readonly object _participantsGate = new();
    private readonly List<RegistrationEntry> _participants = new();
    private readonly AtomicCounters[] _categoryCounters;
    private readonly ConcurrentDictionary<string, AtomicCounters> _projectCounters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(CacheCategory Category, CacheStorageTier Tier), TierByteGauge> _tierGauges = new();
    private long _nextRegistrationId;

    public static CacheCoordinatorRegistry Default => s_default;

    private static readonly int s_categoryShardCount = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(4, Environment.ProcessorCount));
    private const int ProjectShardCount = 4;

    public CacheCoordinatorRegistry()
    {
        _categoryCounters = new AtomicCounters[s_allCategories.Length];
        for (int i = 0; i < _categoryCounters.Length; i++)
        {
            _categoryCounters[i] = new AtomicCounters(s_categoryShardCount);
        }
    }

    public int LiveParticipantCount
    {
        get
        {
            lock (_participantsGate)
            {
                PruneDeadLocked();
                return _participants.Count;
            }
        }
    }

    public IDisposable Register(ICacheParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);

        long id = Interlocked.Increment(ref _nextRegistrationId);
        var entry = new RegistrationEntry(id, new WeakReference<ICacheParticipant>(participant));
        lock (_participantsGate)
        {
            PruneDeadLocked();
            _participants.Add(entry);
        }

        return new UnregisterHandle(this, id);
    }

    public void RecordHit(CacheCategory category, string? projectKey = null, double savedMs = 0)
    {
        AtomicCounters? cat = GetCategoryCounters(category);
        if (cat != null)
        {
            cat.AddHit(savedMs);
        }

        if (!string.IsNullOrWhiteSpace(projectKey))
        {
            GetProjectCounters(projectKey).AddHit(savedMs);
        }
    }

    public void RecordMiss(CacheCategory category, string? projectKey = null)
    {
        AtomicCounters? cat = GetCategoryCounters(category);
        if (cat != null)
        {
            cat.AddMiss();
        }

        if (!string.IsNullOrWhiteSpace(projectKey))
        {
            GetProjectCounters(projectKey).AddMiss();
        }
    }

    public void RecordEviction(CacheCategory category, string? projectKey = null, long reclaimedBytes = 0)
    {
        AtomicCounters? cat = GetCategoryCounters(category);
        if (cat != null)
        {
            cat.AddEviction(reclaimedBytes);
        }

        if (!string.IsNullOrWhiteSpace(projectKey))
        {
            GetProjectCounters(projectKey).AddEviction(reclaimedBytes);
        }
    }

    public void RecordRebuild(CacheCategory category, string? projectKey = null, double rebuildMs = 0)
    {
        AtomicCounters? cat = GetCategoryCounters(category);
        if (cat != null)
        {
            cat.AddRebuild(rebuildMs);
        }

        if (!string.IsNullOrWhiteSpace(projectKey))
        {
            GetProjectCounters(projectKey).AddRebuild(rebuildMs);
        }
    }

    public void RecordInvalidEntry(CacheCategory category, string? projectKey = null, long count = 1)
    {
        if (count <= 0)
        {
            return;
        }

        AtomicCounters? cat = GetCategoryCounters(category);
        if (cat != null)
        {
            cat.AddInvalidEntries(count);
        }

        if (!string.IsNullOrWhiteSpace(projectKey))
        {
            GetProjectCounters(projectKey).AddInvalidEntries(count);
        }
    }

    public void RecordReclaimedBytes(CacheCategory category, string? projectKey = null, long bytes = 0)
    {
        if (bytes <= 0)
        {
            return;
        }

        AtomicCounters? cat = GetCategoryCounters(category);
        if (cat != null)
        {
            cat.AddReclaimedBytes(bytes);
        }

        if (!string.IsNullOrWhiteSpace(projectKey))
        {
            GetProjectCounters(projectKey).AddReclaimedBytes(bytes);
        }
    }

    public void RecordPersistedBytesDelta(CacheCategory category, string? projectKey = null, long deltaBytes = 0)
    {
        if (deltaBytes == 0)
        {
            return;
        }

        AtomicCounters? cat = GetCategoryCounters(category);
        if (cat != null)
        {
            cat.AddPersistedBytesDelta(deltaBytes);
        }

        if (!string.IsNullOrWhiteSpace(projectKey))
        {
            GetProjectCounters(projectKey).AddPersistedBytesDelta(deltaBytes);
        }
    }

    public void RecordResidentBytesDelta(CacheCategory category, string? projectKey = null, long deltaBytes = 0)
    {
        if (deltaBytes == 0)
        {
            return;
        }

        AtomicCounters? cat = GetCategoryCounters(category);
        if (cat != null)
        {
            cat.AddResidentBytesDelta(deltaBytes);
        }

        if (!string.IsNullOrWhiteSpace(projectKey))
        {
            GetProjectCounters(projectKey).AddResidentBytesDelta(deltaBytes);
        }
    }

    public void SetCategoryBytes(CacheCategory category, CacheStorageTier tier, long residentBytes, long persistedBytes)
    {
        long clampedResident = residentBytes > 0 ? residentBytes : 0;
        long clampedPersisted = persistedBytes > 0 ? persistedBytes : 0;
        TierByteGauge gauge = _tierGauges.GetOrAdd((category, tier), static _ => new TierByteGauge());
        gauge.Set(clampedResident, clampedPersisted);
    }

    public int InvalidateBySource(string sourceKey)
    {
        if (string.IsNullOrEmpty(sourceKey))
        {
            return 0;
        }

        int total = 0;
        foreach (ICacheParticipant participant in SnapshotLiveParticipants())
        {
            total += participant.InvalidateBySource(sourceKey);
        }

        return total;
    }

    public int InvalidateByProject(string projectKey)
    {
        if (string.IsNullOrEmpty(projectKey))
        {
            return 0;
        }

        int total = 0;
        foreach (ICacheParticipant participant in SnapshotLiveParticipants())
        {
            total += participant.InvalidateByProject(projectKey);
        }

        return total;
    }

    public long TrimAllToFraction(double retainFraction)
    {
        if (double.IsNaN(retainFraction))
        {
            throw new ArgumentOutOfRangeException(nameof(retainFraction), "Retain fraction must not be NaN.");
        }

        double clamped = Math.Clamp(retainFraction, 0.0, 1.0);
        long totalReclaimed = 0;
        foreach (ICacheParticipant participant in SnapshotLiveParticipants())
        {
            totalReclaimed += participant.TrimToFraction(clamped);
        }

        return totalReclaimed;
    }

    public void ClearProjectMetrics(string projectKey)
    {
        if (string.IsNullOrEmpty(projectKey))
        {
            return;
        }

        _projectCounters.TryRemove(projectKey, out _);
    }

    public GlobalCacheTelemetrySnapshot CaptureGlobalSnapshot()
    {
        var categoryTotals = new CacheMetricsSnapshot[s_allCategories.Length];
        for (int i = 0; i < _categoryCounters.Length; i++)
        {
            categoryTotals[i] = _categoryCounters[i].Snapshot();
        }

        foreach (var (key, gauge) in _tierGauges)
        {
            int index = (int)key.Category;
            if ((uint)index < (uint)categoryTotals.Length)
            {
                (long resident, long persisted) = gauge.Read();
                categoryTotals[index] = categoryTotals[index] with
                {
                    ResidentBytes = categoryTotals[index].ResidentBytes + resident,
                    PersistedBytes = categoryTotals[index].PersistedBytes + persisted
                };
            }
        }

        var projectTotals = new Dictionary<string, CacheMetricsSnapshot>(StringComparer.Ordinal);
        foreach (var (projectKey, counters) in _projectCounters)
        {
            projectTotals[projectKey] = counters.Snapshot();
        }

        foreach (ICacheParticipant participant in SnapshotLiveParticipants())
        {
            CacheMetricsSnapshot metrics = participant.CaptureMetrics();
            int index = (int)participant.Category;
            if ((uint)index < (uint)categoryTotals.Length)
            {
                categoryTotals[index] = categoryTotals[index].Add(metrics);
            }

            if (participant is ICacheProjectMetricsProvider projectProvider)
            {
                IReadOnlyDictionary<string, CacheProjectMetricsSnapshot> perProject = projectProvider.CaptureProjectMetrics();
                foreach (var (projectKey, pm) in perProject)
                {
                    var converted = new CacheMetricsSnapshot(
                        Hits: pm.Hits,
                        Misses: pm.Misses,
                        Evictions: pm.Evictions,
                        ResidentBytes: pm.ResidentBytes,
                        PersistedBytes: pm.PersistedBytes,
                        ReclaimedBytes: pm.ReclaimedBytes,
                        EstimatedTimeSavedMs: pm.EstimatedTimeSavedMs,
                        TotalRebuildTimeMs: pm.TotalRebuildTimeMs,
                        InvalidEntries: pm.InvalidEntries);
                    projectTotals[projectKey] = projectTotals.TryGetValue(projectKey, out CacheMetricsSnapshot existing)
                        ? existing.Add(converted)
                        : converted;
                }
            }
        }

        var byCategory = new Dictionary<CacheCategory, CacheCategoryMetricsSnapshot>(s_allCategories.Length);
        CacheMetricsSnapshot global = default;
        for (int i = 0; i < s_allCategories.Length; i++)
        {
            CacheCategory category = s_allCategories[i];
            CacheMetricsSnapshot m = categoryTotals[i];
            global = global.Add(m);
            byCategory[category] = new CacheCategoryMetricsSnapshot(
                Category: category,
                Hits: m.Hits,
                Misses: m.Misses,
                Evictions: m.Evictions,
                ResidentBytes: m.ResidentBytes,
                PersistedBytes: m.PersistedBytes,
                ReclaimedBytes: m.ReclaimedBytes,
                EstimatedTimeSavedMs: m.EstimatedTimeSavedMs,
                TotalRebuildTimeMs: m.TotalRebuildTimeMs,
                InvalidEntries: m.InvalidEntries);
        }

        var byProject = new Dictionary<string, CacheProjectMetricsSnapshot>(projectTotals.Count, StringComparer.Ordinal);
        foreach (var (projectKey, m) in projectTotals)
        {
            byProject[projectKey] = new CacheProjectMetricsSnapshot(
                ProjectKey: projectKey,
                Hits: m.Hits,
                Misses: m.Misses,
                Evictions: m.Evictions,
                ResidentBytes: m.ResidentBytes,
                PersistedBytes: m.PersistedBytes,
                ReclaimedBytes: m.ReclaimedBytes,
                EstimatedTimeSavedMs: m.EstimatedTimeSavedMs,
                TotalRebuildTimeMs: m.TotalRebuildTimeMs,
                InvalidEntries: m.InvalidEntries);
        }

        return new GlobalCacheTelemetrySnapshot(
            Hits: global.Hits,
            Misses: global.Misses,
            Evictions: global.Evictions,
            ResidentBytes: global.ResidentBytes,
            PersistedBytes: global.PersistedBytes,
            ReclaimedBytes: global.ReclaimedBytes,
            EstimatedTimeSavedMs: global.EstimatedTimeSavedMs,
            TotalRebuildTimeMs: global.TotalRebuildTimeMs,
            InvalidEntries: global.InvalidEntries,
            ByCategory: byCategory,
            ByProject: byProject);
    }

    private AtomicCounters? GetCategoryCounters(CacheCategory category)
    {
        int index = (int)category;
        return (uint)index < (uint)_categoryCounters.Length ? _categoryCounters[index] : null;
    }

    private AtomicCounters GetProjectCounters(string projectKey)
        => _projectCounters.GetOrAdd(projectKey, static _ => new AtomicCounters(ProjectShardCount));

    private void Unregister(long id)
    {
        lock (_participantsGate)
        {
            for (int i = _participants.Count - 1; i >= 0; i--)
            {
                if (_participants[i].Id == id || !_participants[i].Target.TryGetTarget(out _))
                {
                    _participants.RemoveAt(i);
                }
            }
        }
    }

    private List<ICacheParticipant> SnapshotLiveParticipants()
    {
        lock (_participantsGate)
        {
            var live = new List<ICacheParticipant>(_participants.Count);
            for (int i = _participants.Count - 1; i >= 0; i--)
            {
                if (_participants[i].Target.TryGetTarget(out ICacheParticipant? participant))
                {
                    live.Add(participant);
                }
                else
                {
                    _participants.RemoveAt(i);
                }
            }

            return live;
        }
    }

    private void PruneDeadLocked()
    {
        for (int i = _participants.Count - 1; i >= 0; i--)
        {
            if (!_participants[i].Target.TryGetTarget(out _))
            {
                _participants.RemoveAt(i);
            }
        }
    }

    private sealed class RegistrationEntry
    {
        public readonly long Id;
        public readonly WeakReference<ICacheParticipant> Target;

        public RegistrationEntry(long id, WeakReference<ICacheParticipant> target)
        {
            Id = id;
            Target = target;
        }
    }

    private sealed class UnregisterHandle : IDisposable
    {
        private CacheCoordinatorRegistry? _owner;
        private readonly long _id;

        public UnregisterHandle(CacheCoordinatorRegistry owner, long id)
        {
            _owner = owner;
            _id = id;
        }

        public void Dispose()
        {
            CacheCoordinatorRegistry? owner = Interlocked.Exchange(ref _owner, null);
            owner?.Unregister(_id);
        }
    }

    private sealed class TierByteGauge
    {
        private long _residentBytes;
        private long _persistedBytes;

        public void Set(long residentBytes, long persistedBytes)
        {
            Interlocked.Exchange(ref _residentBytes, residentBytes);
            Interlocked.Exchange(ref _persistedBytes, persistedBytes);
        }

        public (long ResidentBytes, long PersistedBytes) Read()
            => (Interlocked.Read(ref _residentBytes), Interlocked.Read(ref _persistedBytes));
    }

    [StructLayout(LayoutKind.Explicit, Size = 192)]
    private sealed class CounterShard
    {
        [FieldOffset(64)]
        public long Hits;
        [FieldOffset(72)]
        public long Misses;
        [FieldOffset(80)]
        public long Evictions;
        [FieldOffset(88)]
        public long ResidentBytes;
        [FieldOffset(96)]
        public long PersistedBytes;
        [FieldOffset(104)]
        public long ReclaimedBytes;
        [FieldOffset(112)]
        public long InvalidEntries;
        [FieldOffset(120)]
        public double EstimatedTimeSavedMs;
        [FieldOffset(128)]
        public double TotalRebuildTimeMs;
    }

    private sealed class AtomicCounters
    {
        private readonly CounterShard[] _shards;
        private readonly int _mask;

        public AtomicCounters(int shardCount)
        {
            int count = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, shardCount));
            _shards = new CounterShard[count];
            for (int i = 0; i < count; i++)
            {
                _shards[i] = new CounterShard();
            }

            _mask = count - 1;
        }

        private CounterShard CurrentShard => _shards[Environment.CurrentManagedThreadId & _mask];

        public void AddHit(double savedMs)
        {
            CounterShard shard = CurrentShard;
            Interlocked.Increment(ref shard.Hits);
            if (double.IsFinite(savedMs) && savedMs > 0)
            {
                AddDouble(ref shard.EstimatedTimeSavedMs, savedMs);
            }
        }

        public void AddMiss() => Interlocked.Increment(ref CurrentShard.Misses);

        public void AddEviction(long reclaimedBytes)
        {
            CounterShard shard = CurrentShard;
            Interlocked.Increment(ref shard.Evictions);
            if (reclaimedBytes > 0)
            {
                Interlocked.Add(ref shard.ReclaimedBytes, reclaimedBytes);
            }
        }

        public void AddRebuild(double rebuildMs)
        {
            if (double.IsFinite(rebuildMs) && rebuildMs > 0)
            {
                AddDouble(ref CurrentShard.TotalRebuildTimeMs, rebuildMs);
            }
        }

        public void AddInvalidEntries(long count) => Interlocked.Add(ref CurrentShard.InvalidEntries, count);

        public void AddReclaimedBytes(long bytes) => Interlocked.Add(ref CurrentShard.ReclaimedBytes, bytes);

        public void AddPersistedBytesDelta(long deltaBytes) => Interlocked.Add(ref CurrentShard.PersistedBytes, deltaBytes);

        public void AddResidentBytesDelta(long deltaBytes) => Interlocked.Add(ref CurrentShard.ResidentBytes, deltaBytes);

        public CacheMetricsSnapshot Snapshot()
        {
            long hits = 0;
            long misses = 0;
            long evictions = 0;
            long resident = 0;
            long persisted = 0;
            long reclaimed = 0;
            long invalid = 0;
            double savedMs = 0;
            double rebuildMs = 0;

            CounterShard[] shards = _shards;
            for (int i = 0; i < shards.Length; i++)
            {
                CounterShard shard = shards[i];
                hits += Interlocked.Read(ref shard.Hits);
                misses += Interlocked.Read(ref shard.Misses);
                evictions += Interlocked.Read(ref shard.Evictions);
                resident += Interlocked.Read(ref shard.ResidentBytes);
                persisted += Interlocked.Read(ref shard.PersistedBytes);
                reclaimed += Interlocked.Read(ref shard.ReclaimedBytes);
                invalid += Interlocked.Read(ref shard.InvalidEntries);
                savedMs += Volatile.Read(ref shard.EstimatedTimeSavedMs);
                rebuildMs += Volatile.Read(ref shard.TotalRebuildTimeMs);
            }

            return new CacheMetricsSnapshot(
                Hits: hits,
                Misses: misses,
                Evictions: evictions,
                ResidentBytes: resident > 0 ? resident : 0,
                PersistedBytes: persisted > 0 ? persisted : 0,
                ReclaimedBytes: reclaimed,
                EstimatedTimeSavedMs: savedMs,
                TotalRebuildTimeMs: rebuildMs,
                InvalidEntries: invalid);
        }

        private static void AddDouble(ref double target, double delta)
        {
            double current = Volatile.Read(ref target);
            while (true)
            {
                double updated = current + delta;
                double observed = Interlocked.CompareExchange(ref target, updated, current);
                if (observed == current)
                {
                    return;
                }

                current = observed;
            }
        }
    }
}
