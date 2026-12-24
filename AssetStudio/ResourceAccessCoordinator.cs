#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio;

/// <summary>
/// Keyed asynchronous and synchronous reader-writer lock coordinator supporting
/// deadlock-free sorted multi-key acquisition with zero retained idle entries.
/// </summary>
public sealed class ResourceAccessCoordinator
{
    public static ResourceAccessCoordinator Shared { get; } = new();

    public static StringComparer KeyComparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private const int ShardCount = 64;
    private const int ShardMask = ShardCount - 1;

    private readonly Shard[] _shards;
    private readonly AsyncLocal<HeldKeyNode?> _ownedKeys = new();

    public ResourceAccessCoordinator()
    {
        _shards = new Shard[ShardCount];
        for (var i = 0; i < ShardCount; i++)
        {
            _shards[i] = new Shard();
        }
    }

    public int TrackedKeyCount
    {
        get
        {
            var total = 0;
            for (var i = 0; i < _shards.Length; i++)
            {
                var shard = _shards[i];
                lock (shard.Gate)
                {
                    total += shard.Entries.Count;
                }
            }

            return total;
        }
    }

    public static string FileKey(string path) => "file:" + NormalizePathKey(path);

    public static string ProjectIndexKey(string projectKeyOrDbPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKeyOrDbPath);
        var trimmed = projectKeyOrDbPath.Trim();
        var looksLikePath = trimmed.Contains(Path.DirectorySeparatorChar)
            || trimmed.Contains(Path.AltDirectorySeparatorChar)
            || Path.IsPathRooted(trimmed);
        return "project-index:" + (looksLikePath ? NormalizePathKey(trimmed) : NormalizeTokenKey(trimmed));
    }

    public static string ExportFileKey(string path) => "export-file:" + NormalizePathKey(path);

    public static string ExportDirectoryKey(string path) => "export-dir:" + NormalizePathKey(path);

    public static string TypeTreeKey(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return "typetree:" + sessionId.Trim();
    }

    public ValueTask<IDisposable> AcquireReadAsync(string key, CancellationToken cancellationToken = default)
        => AcquireCoreAsync(key, exclusive: false, cancellationToken);

    public ValueTask<IDisposable> AcquireWriteAsync(string key, CancellationToken cancellationToken = default)
        => AcquireCoreAsync(key, exclusive: true, cancellationToken);

    public IDisposable AcquireRead(string key, CancellationToken cancellationToken = default)
        => AcquireCoreSync(key, exclusive: false, cancellationToken);

    public IDisposable AcquireWrite(string key, CancellationToken cancellationToken = default)
        => AcquireCoreSync(key, exclusive: true, cancellationToken);

    public bool TryAcquireRead(string key, [NotNullWhen(true)] out IDisposable? lease)
        => TryAcquireCore(key, exclusive: false, out lease);

    public bool TryAcquireWrite(string key, [NotNullWhen(true)] out IDisposable? lease)
        => TryAcquireCore(key, exclusive: true, out lease);

    public IDisposable PushOwnedKeyScope(string key)
    {
        ValidateKey(key);
        var previous = _ownedKeys.Value;
        var node = new HeldKeyNode(this, key, previous);
        _ownedKeys.Value = node;
        return new OwnedKeyScope(this, node, previous);
    }

    public IDisposable PushOwnedKeyScope(IEnumerable<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var previous = _ownedKeys.Value;
        var current = previous;
        List<HeldKeyNode>? added = null;
        foreach (var key in keys)
        {
            ValidateKey(key);
            var node = new HeldKeyNode(this, key, current);
            added ??= new List<HeldKeyNode>();
            added.Add(node);
            current = node;
        }

        if (added == null)
        {
            return NoOpLease.Instance;
        }

        _ownedKeys.Value = current;
        return new OwnedKeyScope(this, added, current!, previous);
    }

    public bool IsKeyOwnedInCurrentFlow(string key)
    {
        ValidateKey(key);
        var node = _ownedKeys.Value;
        while (node != null)
        {
            if (Volatile.Read(ref node.Released) == 0
                && ReferenceEquals(node.Owner, this)
                && KeyComparer.Equals(node.Key, key))
            {
                return true;
            }

            node = node.Parent;
        }

        return false;
    }

    public IDisposable AcquireReadIfNotOwnedInFlow(string key, CancellationToken cancellationToken = default)
    {
        ValidateKey(key);
        if (IsKeyOwnedInCurrentFlow(key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return NoOpLease.Instance;
        }

        return AcquireRead(key, cancellationToken);
    }

    public async ValueTask<IDisposable> AcquireManyAsync(
        IReadOnlyList<(string Key, bool Exclusive)> keys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();

        if (keys.Count == 0)
        {
            return NoOpLease.Instance;
        }

        if (keys.Count == 1)
        {
            var single = keys[0];
            ValidateKey(single.Key);
            return await AcquireCoreAsync(single.Key, single.Exclusive, cancellationToken).ConfigureAwait(false);
        }

        var merged = new Dictionary<string, bool>(keys.Count, KeyComparer);
        for (var i = 0; i < keys.Count; i++)
        {
            var (key, exclusive) = keys[i];
            ValidateKey(key);
            if (merged.TryGetValue(key, out var existingExclusive))
            {
                merged[key] = existingExclusive || exclusive;
            }
            else
            {
                merged[key] = exclusive;
            }
        }

        var ordered = new KeyValuePair<string, bool>[merged.Count];
        var index = 0;
        foreach (var kvp in merged)
        {
            ordered[index++] = kvp;
        }

        Array.Sort(ordered, static (a, b) => KeyComparer.Compare(a.Key, b.Key));

        var acquired = new IDisposable[ordered.Length];
        var acquiredCount = 0;
        try
        {
            for (var i = 0; i < ordered.Length; i++)
            {
                acquired[i] = await AcquireCoreAsync(ordered[i].Key, ordered[i].Value, cancellationToken).ConfigureAwait(false);
                acquiredCount++;
            }

            return new MultiLease(acquired);
        }
        catch
        {
            for (var i = acquiredCount - 1; i >= 0; i--)
            {
                acquired[i].Dispose();
            }

            throw;
        }
    }

    private ValueTask<IDisposable> AcquireCoreAsync(string key, bool exclusive, CancellationToken cancellationToken)
    {
        ValidateKey(key);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<IDisposable>(cancellationToken);
        }

        Waiter waiter;
        KeyEntry entry;
        var shard = GetShard(key);
        lock (shard.Gate)
        {
            entry = GetOrCreateEntryLocked(shard, key);
            if (CanGrantImmediatelyLocked(entry, exclusive))
            {
                GrantHolderLocked(entry, exclusive);
                return ValueTask.FromResult<IDisposable>(new Lease(this, entry, exclusive));
            }

            waiter = new Waiter(entry, exclusive, isAsync: true);
            waiter.Node = entry.Waiters.AddLast(waiter);
            entry.RefCount++;
        }

        AttachCancellationRegistration(waiter, cancellationToken);
        return new ValueTask<IDisposable>(waiter.AsyncTcs!.Task);
    }

    private bool TryAcquireCore(string key, bool exclusive, out IDisposable? lease)
    {
        ValidateKey(key);

        var shard = GetShard(key);
        lock (shard.Gate)
        {
            if (shard.Entries.TryGetValue(key, out var entry))
            {
                if (!CanGrantImmediatelyLocked(entry, exclusive))
                {
                    lease = null;
                    return false;
                }
            }
            else
            {
                entry = new KeyEntry(shard, key);
                shard.Entries[key] = entry;
            }

            GrantHolderLocked(entry, exclusive);
            lease = new Lease(this, entry, exclusive);
            return true;
        }
    }

    private IDisposable AcquireCoreSync(string key, bool exclusive, CancellationToken cancellationToken)
    {
        ValidateKey(key);
        cancellationToken.ThrowIfCancellationRequested();

        Waiter waiter;
        KeyEntry entry;
        var shard = GetShard(key);
        lock (shard.Gate)
        {
            entry = GetOrCreateEntryLocked(shard, key);
            if (CanGrantImmediatelyLocked(entry, exclusive))
            {
                GrantHolderLocked(entry, exclusive);
                return new Lease(this, entry, exclusive);
            }

            waiter = new Waiter(entry, exclusive, isAsync: false);
            waiter.Node = entry.Waiters.AddLast(waiter);
            entry.RefCount++;
        }

        AttachCancellationRegistration(waiter, cancellationToken);

        lock (waiter)
        {
            while (!waiter.SyncSignaled)
            {
                Monitor.Wait(waiter);
            }
        }

        DisposeRegistrationIfPresent(waiter);

        if (waiter.WasCancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return new Lease(this, entry, exclusive);
    }

    private void AttachCancellationRegistration(Waiter waiter, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return;
        }

        var registration = cancellationToken.Register(static state =>
        {
            var (coordinator, targetWaiter, token) = ((ResourceAccessCoordinator, Waiter, CancellationToken))state!;
            coordinator.CancelWaiter(targetWaiter, token);
        }, (this, waiter, cancellationToken));

        var disposeImmediately = false;
        lock (waiter.Entry.Shard.Gate)
        {
            if (waiter.Completed)
            {
                disposeImmediately = true;
            }
            else
            {
                waiter.CancellationRegistration = registration;
                waiter.HasRegistration = true;
            }
        }

        if (disposeImmediately)
        {
            registration.Dispose();
        }
    }

    private void CancelWaiter(Waiter waiter, CancellationToken cancellationToken)
    {
        List<Waiter>? toWake = null;
        var cancelled = false;
        var shard = waiter.Entry.Shard;

        lock (shard.Gate)
        {
            if (!waiter.Completed)
            {
                var entry = waiter.Entry;
                if (waiter.Node != null)
                {
                    entry.Waiters.Remove(waiter.Node);
                    waiter.Node = null;
                }

                waiter.Completed = true;
                waiter.WasCancelled = true;
                waiter.CancelledToken = cancellationToken;
                entry.RefCount--;
                cancelled = true;

                toWake = DrainEligibleWaitersLocked(entry);
                if (entry.RefCount == 0)
                {
                    shard.Entries.Remove(entry.Key);
                }
            }
        }

        if (toWake != null)
        {
            CompleteWaiters(toWake);
        }

        if (cancelled)
        {
            CompleteCancelledWaiter(waiter);
        }
    }

    private void Release(KeyEntry entry, bool exclusive)
    {
        List<Waiter>? toWake;
        var shard = entry.Shard;
        lock (shard.Gate)
        {
            if (exclusive)
            {
                entry.HasWriter = false;
            }
            else
            {
                entry.ActiveReaders--;
            }

            entry.RefCount--;
            toWake = DrainEligibleWaitersLocked(entry);
            if (entry.RefCount == 0)
            {
                shard.Entries.Remove(entry.Key);
            }
        }

        if (toWake != null)
        {
            CompleteWaiters(toWake);
        }
    }

    private Shard GetShard(string key) => _shards[KeyComparer.GetHashCode(key) & ShardMask];

    private static KeyEntry GetOrCreateEntryLocked(Shard shard, string key)
    {
        if (!shard.Entries.TryGetValue(key, out var entry))
        {
            entry = new KeyEntry(shard, key);
            shard.Entries[key] = entry;
        }

        return entry;
    }

    private static bool CanGrantImmediatelyLocked(KeyEntry entry, bool exclusive)
    {
        if (entry.Waiters.Count > 0)
        {
            return false;
        }

        return exclusive
            ? !entry.HasWriter && entry.ActiveReaders == 0
            : !entry.HasWriter;
    }

    private static void GrantHolderLocked(KeyEntry entry, bool exclusive)
    {
        if (exclusive)
        {
            entry.HasWriter = true;
        }
        else
        {
            entry.ActiveReaders++;
        }

        entry.RefCount++;
    }

    private static List<Waiter>? DrainEligibleWaitersLocked(KeyEntry entry)
    {
        List<Waiter>? toWake = null;

        while (entry.Waiters.Count > 0)
        {
            var head = entry.Waiters.First!.Value;
            if (head.Exclusive)
            {
                if (entry.HasWriter || entry.ActiveReaders > 0)
                {
                    break;
                }

                entry.Waiters.RemoveFirst();
                head.Node = null;
                head.Completed = true;
                entry.HasWriter = true;
                toWake ??= new List<Waiter>(1);
                toWake.Add(head);
                break;
            }

            if (entry.HasWriter)
            {
                break;
            }

            entry.Waiters.RemoveFirst();
            head.Node = null;
            head.Completed = true;
            entry.ActiveReaders++;
            toWake ??= new List<Waiter>(4);
            toWake.Add(head);
        }

        return toWake;
    }

    private void CompleteWaiters(List<Waiter> toWake)
    {
        for (var i = 0; i < toWake.Count; i++)
        {
            var waiter = toWake[i];
            if (waiter.AsyncTcs != null)
            {
                DisposeRegistrationIfPresent(waiter);
                waiter.AsyncTcs.TrySetResult(new Lease(this, waiter.Entry, waiter.Exclusive));
            }
            else
            {
                lock (waiter)
                {
                    waiter.SyncSignaled = true;
                    Monitor.PulseAll(waiter);
                }
            }
        }
    }

    private void CompleteCancelledWaiter(Waiter waiter)
    {
        if (waiter.AsyncTcs != null)
        {
            DisposeRegistrationIfPresent(waiter);
            waiter.AsyncTcs.TrySetCanceled(waiter.CancelledToken);
        }
        else
        {
            lock (waiter)
            {
                waiter.SyncSignaled = true;
                Monitor.PulseAll(waiter);
            }
        }
    }

    private void DisposeRegistrationIfPresent(Waiter waiter)
    {
        CancellationTokenRegistration registration = default;
        var hasRegistration = false;
        lock (waiter.Entry.Shard.Gate)
        {
            if (waiter.HasRegistration)
            {
                registration = waiter.CancellationRegistration;
                waiter.CancellationRegistration = default;
                waiter.HasRegistration = false;
                hasRegistration = true;
            }
        }

        if (hasRegistration)
        {
            registration.Dispose();
        }
    }

    private static void ValidateKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
    }

    private static string NormalizePathKey(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var trimmed = path.Trim();
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            fullPath = trimmed;
        }

        var root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root) && fullPath.Length > root.Length)
        {
            fullPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return fullPath;
    }

    private static string NormalizeTokenKey(string value)
    {
        return value.Trim();
    }

    private sealed class Shard
    {
        public readonly object Gate = new();
        public readonly Dictionary<string, KeyEntry> Entries = new(KeyComparer);
    }

    private sealed class KeyEntry
    {
        public KeyEntry(Shard shard, string key)
        {
            Shard = shard;
            Key = key;
        }

        public Shard Shard { get; }
        public string Key { get; }
        public int ActiveReaders { get; set; }
        public bool HasWriter { get; set; }
        public int RefCount { get; set; }
        public LinkedList<Waiter> Waiters { get; } = new();
    }

    private sealed class Waiter
    {
        public Waiter(KeyEntry entry, bool exclusive, bool isAsync)
        {
            Entry = entry;
            Exclusive = exclusive;
            if (isAsync)
            {
                AsyncTcs = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public KeyEntry Entry { get; }
        public bool Exclusive { get; }
        public TaskCompletionSource<IDisposable>? AsyncTcs { get; }
        public LinkedListNode<Waiter>? Node { get; set; }
        public CancellationTokenRegistration CancellationRegistration { get; set; }
        public bool HasRegistration { get; set; }
        public bool Completed { get; set; }
        public bool WasCancelled { get; set; }
        public bool SyncSignaled { get; set; }
        public CancellationToken CancelledToken { get; set; }
    }

    private sealed class Lease : IDisposable
    {
        private ResourceAccessCoordinator? _owner;
        private readonly KeyEntry _entry;
        private readonly bool _exclusive;

        public Lease(ResourceAccessCoordinator owner, KeyEntry entry, bool exclusive)
        {
            _owner = owner;
            _entry = entry;
            _exclusive = exclusive;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release(_entry, _exclusive);
        }
    }

    private sealed class MultiLease : IDisposable
    {
        private IDisposable[]? _leases;

        public MultiLease(IDisposable[] leases)
        {
            _leases = leases;
        }

        public void Dispose()
        {
            var leases = Interlocked.Exchange(ref _leases, null);
            if (leases == null)
            {
                return;
            }

            for (var i = leases.Length - 1; i >= 0; i--)
            {
                leases[i].Dispose();
            }
        }
    }

    private sealed class HeldKeyNode
    {
        public HeldKeyNode(ResourceAccessCoordinator owner, string key, HeldKeyNode? parent)
        {
            Owner = owner;
            Key = key;
            Parent = parent;
        }

        public ResourceAccessCoordinator Owner { get; }
        public string Key { get; }
        public HeldKeyNode? Parent { get; }
        public int Released;
    }

    private sealed class OwnedKeyScope : IDisposable
    {
        private ResourceAccessCoordinator? _owner;
        private readonly HeldKeyNode? _singleNode;
        private readonly List<HeldKeyNode>? _nodes;
        private readonly HeldKeyNode _head;
        private readonly HeldKeyNode? _previous;

        public OwnedKeyScope(ResourceAccessCoordinator owner, HeldKeyNode node, HeldKeyNode? previous)
        {
            _owner = owner;
            _singleNode = node;
            _head = node;
            _previous = previous;
        }

        public OwnedKeyScope(ResourceAccessCoordinator owner, List<HeldKeyNode> nodes, HeldKeyNode head, HeldKeyNode? previous)
        {
            _owner = owner;
            _nodes = nodes;
            _head = head;
            _previous = previous;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner == null)
            {
                return;
            }

            if (_singleNode != null)
            {
                Volatile.Write(ref _singleNode.Released, 1);
            }
            else if (_nodes != null)
            {
                for (var i = _nodes.Count - 1; i >= 0; i--)
                {
                    Volatile.Write(ref _nodes[i].Released, 1);
                }
            }

            if (ReferenceEquals(owner._ownedKeys.Value, _head))
            {
                owner._ownedKeys.Value = _previous;
            }
        }
    }

    private sealed class NoOpLease : IDisposable
    {
        public static NoOpLease Instance { get; } = new();

        public void Dispose()
        {
        }
    }
}
