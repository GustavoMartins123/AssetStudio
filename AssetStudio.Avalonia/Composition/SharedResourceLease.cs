#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using AssetStudio;
using AssetStudio.Modding;

namespace AssetStudio.Avalonia.Composition;

/// <summary>
/// Thread-safe reference-counted wrapper protecting a shared disposable resource (such as a GPU
/// render device scope or shared cache) across multiple tabs or project sessions. The underlying
/// resource is disposed only when the final active lease is disposed, or when explicitly disposed
/// while zero leases are held.
/// </summary>
public sealed class RefCountedSharedResource<T> : IDisposable
    where T : class, IDisposable
{
    private readonly object _gate = new();
    private readonly T _resource;
    private readonly bool _disposeWhenLastLeaseReleased;
    private readonly Action<Exception>? _onDisposalError;
    private int _activeLeaseCount;
    private int _disposeRequested;
    private int _disposed;

    public RefCountedSharedResource(
        T resource,
        bool disposeWhenLastLeaseReleased = true,
        Action<Exception>? onDisposalError = null)
    {
        _resource = resource ?? throw new ArgumentNullException(nameof(resource));
        _disposeWhenLastLeaseReleased = disposeWhenLastLeaseReleased;
        _onDisposalError = onDisposalError;
    }

    public int ActiveLeaseCount => Volatile.Read(ref _activeLeaseCount);

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public T Value
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return _resource;
        }
    }

    public SharedResourceLease<T> AcquireLease(string ownerTag)
    {
        if (!TryAcquireLease(ownerTag, out var lease))
        {
            throw new ObjectDisposedException(nameof(RefCountedSharedResource<T>));
        }

        return lease;
    }

    public bool TryAcquireLease(string ownerTag, [NotNullWhen(true)] out SharedResourceLease<T>? lease)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _disposeRequested) != 0)
            {
                lease = null;
                return false;
            }

            var count = Interlocked.Increment(ref _activeLeaseCount);
            var normalizedTag = string.IsNullOrWhiteSpace(ownerTag)
                ? $"lease-{count}"
                : ownerTag.Trim();
            lease = new SharedResourceLease<T>(this, _resource, normalizedTag);
            return true;
        }
    }

    internal void ReleaseLease()
    {
        var shouldDispose = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _activeLeaseCount) <= 0)
            {
                return;
            }

            var remaining = Interlocked.Decrement(ref _activeLeaseCount);
            if (remaining == 0
                && (_disposeWhenLastLeaseReleased || Volatile.Read(ref _disposeRequested) != 0)
                && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            DisposeUnderlyingSafely();
        }
    }

    public void Dispose()
    {
        var shouldDispose = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            Volatile.Write(ref _disposeRequested, 1);
            if (Volatile.Read(ref _activeLeaseCount) == 0
                && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            DisposeUnderlyingSafely();
        }
    }

    private void DisposeUnderlyingSafely()
    {
        try
        {
            _resource.Dispose();
        }
        catch (Exception ex)
        {
            if (_onDisposalError != null)
            {
                try
                {
                    _onDisposalError(ex);
                }
                catch
                {
                }
            }
        }
    }
}

/// <summary>
/// Idempotent lease handle referencing a <see cref="RefCountedSharedResource{T}"/>. Disposing
/// the lease decrements the shared reference count exactly once.
/// </summary>
public sealed class SharedResourceLease<T> : IDisposable
    where T : class, IDisposable
{
    private readonly RefCountedSharedResource<T> _owner;
    private readonly T _resource;
    private int _disposed;

    internal SharedResourceLease(RefCountedSharedResource<T> owner, T resource, string ownerTag)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _resource = resource ?? throw new ArgumentNullException(nameof(resource));
        OwnerTag = ownerTag;
    }

    public string OwnerTag { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public int ActiveLeaseCount => _owner.ActiveLeaseCount;

    public T Value
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return _resource;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _owner.ReleaseLease();
    }
}

/// <summary>
/// Tracks live <see cref="ProjectSessionScope"/> instances both within an <see cref="ApplicationScope"/>
/// and atomically across the process (via weak references so uncollected test instances are never rooted)
/// so process-wide shared caches are only cleared when no other live project session exists.
/// </summary>
public sealed class ActiveSessionRegistry
{
    private sealed record GlobalEntry(string SessionId, WeakReference<ProjectSessionScope> WeakSession);

    private static readonly ConcurrentDictionary<long, GlobalEntry> s_globalSessions = new();
    private static long s_nextGlobalRegistrationId;

    private readonly object _gate = new();
    private readonly Dictionary<string, (ProjectSessionScope Session, long GlobalId)> _sessions = new(StringComparer.Ordinal);

    public static int GlobalActiveSessionCount
    {
        get
        {
            var count = 0;
            foreach (var kv in s_globalSessions)
            {
                if (kv.Value.WeakSession.TryGetTarget(out var session) && !session.IsTearingDownOrDisposed)
                {
                    count++;
                }
                else
                {
                    s_globalSessions.TryRemove(kv.Key, out _);
                }
            }

            return count;
        }
    }

    public static bool HasActiveSessions => GlobalActiveSessionCount > 0;

    public static bool HasOtherActiveSessions(string? excludingSessionId)
    {
        var hasExclusion = !string.IsNullOrWhiteSpace(excludingSessionId);
        foreach (var kv in s_globalSessions)
        {
            if (!kv.Value.WeakSession.TryGetTarget(out var session) || session.IsTearingDownOrDisposed)
            {
                s_globalSessions.TryRemove(kv.Key, out _);
                continue;
            }

            if (!hasExclusion || !string.Equals(kv.Value.SessionId, excludingSessionId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasOtherActiveSessions(ProjectSessionScope? excludingSession)
    {
        foreach (var kv in s_globalSessions)
        {
            if (!kv.Value.WeakSession.TryGetTarget(out var session) || session.IsTearingDownOrDisposed)
            {
                s_globalSessions.TryRemove(kv.Key, out _);
                continue;
            }

            if (excludingSession == null || !ReferenceEquals(session, excludingSession))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HasOtherActiveSessionsForAssetsManager(AssetsManager? excludingAssetsManager)
    {
        foreach (var kv in s_globalSessions)
        {
            if (!kv.Value.WeakSession.TryGetTarget(out var session) || session.IsTearingDownOrDisposed)
            {
                s_globalSessions.TryRemove(kv.Key, out _);
                continue;
            }

            if (excludingAssetsManager == null || !ReferenceEquals(session.AssetsManager, excludingAssetsManager))
            {
                return true;
            }
        }

        return false;
    }

    internal static ModBatchQueueService? TryGetSingleActiveSessionBatchQueue()
    {
        ProjectSessionScope? single = null;
        foreach (var kv in s_globalSessions)
        {
            if (!kv.Value.WeakSession.TryGetTarget(out var session) || session.IsTearingDownOrDisposed)
            {
                s_globalSessions.TryRemove(kv.Key, out _);
                continue;
            }

            if (single == null)
            {
                single = session;
            }
            else if (!ReferenceEquals(single, session))
            {
                return null;
            }
        }

        return single?.ModBatchQueue;
    }

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                var count = 0;
                foreach (var entry in _sessions.Values)
                {
                    if (!entry.Session.IsTearingDownOrDisposed)
                    {
                        count++;
                    }
                }

                return count;
            }
        }
    }

    public bool Register(ProjectSessionScope session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.SessionId) || session.IsTearingDownOrDisposed)
        {
            return false;
        }

        lock (_gate)
        {
            if (_sessions.TryGetValue(session.SessionId, out var existing))
            {
                if (ReferenceEquals(existing.Session, session))
                {
                    return false;
                }

                s_globalSessions.TryRemove(existing.GlobalId, out _);
            }

            var globalId = Interlocked.Increment(ref s_nextGlobalRegistrationId);
            _sessions[session.SessionId] = (session, globalId);
            s_globalSessions[globalId] = new GlobalEntry(session.SessionId, new WeakReference<ProjectSessionScope>(session));
            return true;
        }
    }

    public bool Unregister(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_sessions.Remove(sessionId, out var entry))
            {
                return false;
            }

            s_globalSessions.TryRemove(entry.GlobalId, out _);
            return true;
        }
    }

    public bool Unregister(ProjectSessionScope session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.SessionId))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.SessionId, out var entry)
                || !ReferenceEquals(entry.Session, session))
            {
                return false;
            }

            _sessions.Remove(session.SessionId);
            s_globalSessions.TryRemove(entry.GlobalId, out _);
            return true;
        }
    }

    public bool TryGet(string sessionId, [NotNullWhen(true)] out ProjectSessionScope? session)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            session = null;
            return false;
        }

        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var entry) && !entry.Session.IsTearingDownOrDisposed)
            {
                session = entry.Session;
                return true;
            }

            session = null;
            return false;
        }
    }

    public IReadOnlyList<ProjectSessionScope> GetSnapshot()
    {
        lock (_gate)
        {
            if (_sessions.Count == 0)
            {
                return Array.Empty<ProjectSessionScope>();
            }

            var snapshot = new List<ProjectSessionScope>(_sessions.Count);
            foreach (var entry in _sessions.Values)
            {
                if (!entry.Session.IsTearingDownOrDisposed)
                {
                    snapshot.Add(entry.Session);
                }
            }

            return snapshot;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            foreach (var entry in _sessions.Values)
            {
                s_globalSessions.TryRemove(entry.GlobalId, out _);
            }

            _sessions.Clear();
        }
    }
}
