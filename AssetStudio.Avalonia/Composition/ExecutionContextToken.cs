#nullable enable
using System;
using System.Threading;

namespace AssetStudio.Avalonia.Composition;

/// <summary>
/// Immutable execution context token uniquely identifying the project session, workspace tab,
/// request generation, and operation identity under which an asynchronous task was launched.
/// </summary>
public readonly record struct ExecutionContextToken(
    string SessionId,
    long SessionGeneration,
    string TabId,
    long TabGeneration,
    long RequestGeneration,
    string OperationId)
{
    public static ExecutionContextToken Empty => new(string.Empty, 0L, string.Empty, 0L, 0L, string.Empty);

    public bool IsEmpty =>
        string.IsNullOrEmpty(SessionId)
        && SessionGeneration == 0L
        && string.IsNullOrEmpty(TabId)
        && TabGeneration == 0L
        && RequestGeneration == 0L
        && string.IsNullOrEmpty(OperationId);

    public bool HasSession => !string.IsNullOrEmpty(SessionId) || SessionGeneration != 0L;

    public bool HasTab => !string.IsNullOrEmpty(TabId) || TabGeneration != 0L;

    public bool HasRequest => RequestGeneration != 0L;

    public bool HasOperation => !string.IsNullOrEmpty(OperationId);

    public static ExecutionContextToken CreateSession(
        string sessionId,
        long sessionGeneration,
        string operationId = "")
        => new(
            sessionId ?? string.Empty,
            sessionGeneration,
            string.Empty,
            0L,
            0L,
            operationId ?? string.Empty);

    public ExecutionContextToken WithTab(string tabId, long tabGeneration)
        => this with
        {
            TabId = tabId ?? string.Empty,
            TabGeneration = tabGeneration
        };

    public ExecutionContextToken WithRequest(long requestGeneration, string? operationId = null)
        => this with
        {
            RequestGeneration = requestGeneration,
            OperationId = operationId ?? OperationId ?? string.Empty
        };

    public ExecutionContextToken WithOperation(string operationId)
        => this with
        {
            OperationId = operationId ?? string.Empty
        };

    public ExecutionContextToken WithOperationIfEmpty(string operationId)
        => string.IsNullOrEmpty(OperationId)
            ? this with { OperationId = operationId ?? string.Empty }
            : this;

    public bool MatchesSession(ExecutionContextToken current)
        => HasSession
            && current.HasSession
            && SessionGeneration == current.SessionGeneration
            && string.Equals(SessionId ?? string.Empty, current.SessionId ?? string.Empty, StringComparison.Ordinal);

    public bool MatchesTab(ExecutionContextToken current)
        => MatchesSession(current)
            && HasTab
            && current.HasTab
            && TabGeneration == current.TabGeneration
            && string.Equals(TabId ?? string.Empty, current.TabId ?? string.Empty, StringComparison.Ordinal);

    public bool MatchesExact(ExecutionContextToken current)
        => !IsEmpty
            && !current.IsEmpty
            && MatchesSession(current)
            && TabGeneration == current.TabGeneration
            && string.Equals(TabId ?? string.Empty, current.TabId ?? string.Empty, StringComparison.Ordinal)
            && RequestGeneration == current.RequestGeneration
            && string.Equals(OperationId ?? string.Empty, current.OperationId ?? string.Empty, StringComparison.Ordinal);
}

/// <summary>
/// Stateless validator enforcing deterministic stale-result rejection across project sessions,
/// workspace tabs, request generations, and cancellation boundaries.
/// </summary>
public static class ExecutionContextValidator
{
    public static bool IsSessionCurrent(
        ExecutionContextToken token,
        ExecutionContextToken current,
        CancellationToken cancellationToken = default)
        => !cancellationToken.IsCancellationRequested && token.MatchesSession(current);

    public static bool IsSessionCurrent(
        ExecutionContextToken token,
        Func<ExecutionContextToken> readCurrent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readCurrent);
        if (cancellationToken.IsCancellationRequested || token.IsEmpty)
        {
            return false;
        }

        return token.MatchesSession(readCurrent());
    }

    public static bool IsTabCurrent(
        ExecutionContextToken token,
        ExecutionContextToken current,
        CancellationToken cancellationToken = default)
        => !cancellationToken.IsCancellationRequested && token.MatchesTab(current);

    public static bool IsTabCurrent(
        ExecutionContextToken token,
        Func<ExecutionContextToken> readCurrent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readCurrent);
        if (cancellationToken.IsCancellationRequested || token.IsEmpty)
        {
            return false;
        }

        return token.MatchesTab(readCurrent());
    }

    public static bool IsCurrent(
        ExecutionContextToken token,
        ExecutionContextToken current,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || token.IsEmpty || current.IsEmpty)
        {
            return false;
        }

        if (!token.MatchesSession(current))
        {
            return false;
        }

        if (token.HasTab && !token.MatchesTab(current))
        {
            return false;
        }

        if ((token.RequestGeneration != 0L || current.RequestGeneration != 0L)
            && token.RequestGeneration != current.RequestGeneration)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(token.OperationId)
            && !string.Equals(token.OperationId, current.OperationId ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    public static bool IsCurrent(
        ExecutionContextToken token,
        Func<ExecutionContextToken> readCurrent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readCurrent);
        if (cancellationToken.IsCancellationRequested || token.IsEmpty)
        {
            return false;
        }

        return IsCurrent(token, readCurrent(), cancellationToken);
    }

    public static bool Validate(
        ExecutionContextToken token,
        Func<ExecutionContextToken> readCurrent,
        CancellationToken cancellationToken = default)
        => IsCurrent(token, readCurrent, cancellationToken);

    public static void ValidateOrCancel(
        ExecutionContextToken token,
        ExecutionContextToken current,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCurrent(token, current, cancellationToken))
        {
            throw new OperationCanceledException("Execution context is no longer current.");
        }
    }

    public static void ValidateOrCancel(
        ExecutionContextToken token,
        Func<ExecutionContextToken> readCurrent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readCurrent);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCurrent(token, readCurrent(), cancellationToken))
        {
            throw new OperationCanceledException("Execution context is no longer current.");
        }
    }
}

/// <summary>
/// Thread-safe monotonic request generator linked to parent project session and workspace tab
/// cancellation tokens. Starting a new request cancels and disposes the prior request token
/// outside of the internal synchronization lock.
/// </summary>
public sealed class ScopedAsyncGate : IDisposable
{
    private readonly object _lock = new();
    private readonly string _defaultOperationPrefix;
    private CancellationTokenSource? _activeCts;
    private ExecutionContextToken _currentToken = ExecutionContextToken.Empty;
    private long _requestGeneration;
    private long _cancelledRequestCount;
    private int _disposed;

    public ScopedAsyncGate(string? defaultOperationPrefix = null)
    {
        _defaultOperationPrefix = string.IsNullOrWhiteSpace(defaultOperationPrefix)
            ? "op"
            : defaultOperationPrefix.Trim();
    }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public long CurrentRequestGeneration => Interlocked.Read(ref _requestGeneration);

    public long CancelledRequestCount => Interlocked.Read(ref _cancelledRequestCount);

    public ExecutionContextToken CurrentToken
    {
        get
        {
            lock (_lock)
            {
                return _currentToken;
            }
        }
    }

    public (ExecutionContextToken Token, CancellationToken CancellationToken) BeginNext(
        string sessionId,
        long sessionGeneration,
        string tabId = "",
        long tabGeneration = 0L,
        string? operationId = null,
        CancellationToken sessionCancellationToken = default,
        CancellationToken tabCancellationToken = default,
        CancellationToken externalCancellationToken = default)
    {
        TryBeginNext(
            sessionId: sessionId,
            sessionGeneration: sessionGeneration,
            tabId: tabId,
            tabGeneration: tabGeneration,
            operationId: operationId,
            sessionCancellationToken: sessionCancellationToken,
            tabCancellationToken: tabCancellationToken,
            externalCancellationToken: externalCancellationToken,
            out var token,
            out var cancellationToken);
        return (token, cancellationToken);
    }

    public (ExecutionContextToken Token, CancellationToken CancellationToken) BeginNext(
        ExecutionContextToken scopeBaseToken,
        string? operationId = null,
        CancellationToken parentCancellationToken = default,
        CancellationToken externalCancellationToken = default)
    {
        return BeginNext(
            sessionId: scopeBaseToken.SessionId ?? string.Empty,
            sessionGeneration: scopeBaseToken.SessionGeneration,
            tabId: scopeBaseToken.TabId ?? string.Empty,
            tabGeneration: scopeBaseToken.TabGeneration,
            operationId: operationId,
            sessionCancellationToken: parentCancellationToken,
            tabCancellationToken: default,
            externalCancellationToken: externalCancellationToken);
    }

    public (ExecutionContextToken Token, CancellationToken CancellationToken) BeginNext(
        ProjectSessionScope session,
        WorkspaceTabScope? tab = null,
        string? operationId = null,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return BeginNext(
            sessionId: session.SessionId,
            sessionGeneration: session.SessionGeneration,
            tabId: tab?.TabId ?? string.Empty,
            tabGeneration: tab?.TabGeneration ?? 0L,
            operationId: operationId,
            sessionCancellationToken: session.CancellationToken,
            tabCancellationToken: tab?.CancellationToken ?? default,
            externalCancellationToken: externalCancellationToken);
    }

    public bool TryBeginNext(
        string sessionId,
        long sessionGeneration,
        string tabId,
        long tabGeneration,
        string? operationId,
        CancellationToken sessionCancellationToken,
        CancellationToken tabCancellationToken,
        CancellationToken externalCancellationToken,
        out ExecutionContextToken token,
        out CancellationToken cancellationToken)
    {
        CancellationTokenSource? previousCts;
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                token = ExecutionContextToken.Empty;
                cancellationToken = new CancellationToken(canceled: true);
                return false;
            }

            var nextGeneration = Interlocked.Increment(ref _requestGeneration);
            var resolvedOperationId = string.IsNullOrWhiteSpace(operationId)
                ? $"{_defaultOperationPrefix}-{nextGeneration}"
                : operationId.Trim();

            var nextCts = CreateLinkedCts(
                sessionCancellationToken,
                tabCancellationToken,
                externalCancellationToken);

            previousCts = _activeCts;
            _activeCts = nextCts;
            token = new ExecutionContextToken(
                sessionId ?? string.Empty,
                sessionGeneration,
                tabId ?? string.Empty,
                tabGeneration,
                nextGeneration,
                resolvedOperationId);
            _currentToken = token;
            cancellationToken = nextCts.Token;
        }

        CancelAndDisposeSafely(previousCts);
        return true;
    }

    public bool IsCurrent(ExecutionContextToken token, CancellationToken cancellationToken = default)
    {
        if (IsDisposed || cancellationToken.IsCancellationRequested || token.IsEmpty)
        {
            return false;
        }

        return ExecutionContextValidator.IsCurrent(token, CurrentToken, cancellationToken);
    }

    public void CancelCurrent()
    {
        CancellationTokenSource? previousCts;
        lock (_lock)
        {
            Interlocked.Increment(ref _requestGeneration);
            _currentToken = ExecutionContextToken.Empty;
            previousCts = _activeCts;
            _activeCts = null;
        }

        CancelAndDisposeSafely(previousCts);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancellationTokenSource? previousCts;
        lock (_lock)
        {
            Interlocked.Increment(ref _requestGeneration);
            _currentToken = ExecutionContextToken.Empty;
            previousCts = _activeCts;
            _activeCts = null;
        }

        CancelAndDisposeSafely(previousCts);
    }

    private static CancellationTokenSource CreateLinkedCts(
        CancellationToken first,
        CancellationToken second,
        CancellationToken third)
    {
        var firstCanCancel = first.CanBeCanceled;
        var secondCanCancel = second.CanBeCanceled;
        var thirdCanCancel = third.CanBeCanceled;

        if (firstCanCancel && secondCanCancel && thirdCanCancel)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(first, second, third);
        }

        if (firstCanCancel && secondCanCancel)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(first, second);
        }

        if (firstCanCancel && thirdCanCancel)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(first, third);
        }

        if (secondCanCancel && thirdCanCancel)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(second, third);
        }

        if (firstCanCancel)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(first);
        }

        if (secondCanCancel)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(second);
        }

        if (thirdCanCancel)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(third);
        }

        return new CancellationTokenSource();
    }

    private void CancelAndDisposeSafely(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try
        {
            if (!cts.IsCancellationRequested)
            {
                Interlocked.Increment(ref _cancelledRequestCount);
                cts.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException)
        {
        }
        finally
        {
            try
            {
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
