#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Preview.Pipeline
{
    public sealed class PreviewSession : IDisposable, IAsyncDisposable
    {
        private static readonly CancellationToken CancelledToken = new(canceled: true);

        private readonly object _stateLock = new();
        private readonly object _progressLock = new();
        private readonly object _metricsLock = new();
        private readonly object _diagnosticsLock = new();
        private readonly object _resourceLock = new();
        private readonly object _asyncCleanupLock = new();

        private readonly Func<long, bool>? _isGenerationCurrent;
        private readonly PreviewScope? _attachedPreviewScope;
        private readonly bool _ownsAttachedScope;
        private readonly OwnedResourceScope? _ownedResources;
        private readonly List<Func<ValueTask>> _asyncCleanups = new();
        private readonly List<PreviewDiagnostic> _diagnostics = new();
        private readonly CancellationTokenSource _cts;
        private readonly CancellationToken _token;
        private readonly IOperationProgressSink _progressSink;
        private readonly TaskCompletionSource<PreviewExecutionResult> _completionTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _state = (int)PreviewSessionState.Idle;
        private int _disposed;
        private int _deferCompletionToHost;
        private PreviewProgressSnapshot _progress = PreviewProgressSnapshot.Empty;
        private PreviewMemorySnapshot _memoryMetrics = PreviewMemorySnapshot.Zero;
        private PreviewExecutionResult? _result;
        private IPreviewActiveHandle? _activeHandle;
        private IPreviewProvider? _activeProvider;
        private string? _activeProviderId;
        private PreviewPipelineContext? _activePipelineContext;

        public PreviewSession(
            PreviewAssetIdentity identity,
            long sessionGeneration,
            Func<long, bool>? isGenerationCurrent = null,
            PreviewScope? attachedPreviewScope = null,
            bool ownsAttachedScope = true,
            CancellationToken parentCancellationToken = default,
            CancellationToken externalCancellationToken = default,
            Action<Exception>? onDisposalError = null)
        {
            Identity = identity;
            SessionGeneration = sessionGeneration;
            SessionId = $"preview-session-{sessionGeneration}";
            _isGenerationCurrent = isGenerationCurrent;
            _attachedPreviewScope = attachedPreviewScope;
            _ownsAttachedScope = ownsAttachedScope;
            _ownedResources = attachedPreviewScope == null ? new OwnedResourceScope(onDisposalError) : null;

            _cts = CreateLinkedCts(
                attachedPreviewScope?.CancellationToken ?? CancellationToken.None,
                parentCancellationToken,
                externalCancellationToken);
            _token = _cts.Token;
            _progressSink = new SessionProgressSinkAdapter(this);
        }

        public event Action<PreviewSession, PreviewSessionState, PreviewSessionState>? StateChanged;
        public event Action<PreviewSession, PreviewProgressSnapshot>? ProgressChanged;

        public string SessionId { get; }
        public PreviewAssetIdentity Identity { get; }
        public long SessionGeneration { get; }
        public PreviewScope? AttachedPreviewScope => _attachedPreviewScope;
        public IOperationProgressSink ProgressSink => _progressSink;

        public PreviewSessionState State => (PreviewSessionState)Volatile.Read(ref _state);

        public PreviewProgressSnapshot Progress
        {
            get
            {
                lock (_progressLock)
                {
                    return _progress;
                }
            }
        }

        public CancellationToken CancellationToken => IsDisposed ? CancelledToken : _token;

        public PreviewMemorySnapshot MemoryMetrics
        {
            get
            {
                lock (_metricsLock)
                {
                    return _memoryMetrics;
                }
            }
        }

        public IReadOnlyList<PreviewDiagnostic> Diagnostics
        {
            get
            {
                lock (_diagnosticsLock)
                {
                    return _diagnostics.Count == 0 ? Array.Empty<PreviewDiagnostic>() : _diagnostics.ToArray();
                }
            }
        }

        public int DiagnosticCount
        {
            get
            {
                lock (_diagnosticsLock)
                {
                    return _diagnostics.Count;
                }
            }
        }

        public PreviewExecutionResult? Result => Volatile.Read(ref _result);

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public bool IsCurrentAndUsable =>
            !IsDisposed
            && !_token.IsCancellationRequested
            && (_attachedPreviewScope == null || !_attachedPreviewScope.IsDisposed)
            && (_isGenerationCurrent == null || _isGenerationCurrent(SessionGeneration));

        public int AcquiredResourceCount =>
            _attachedPreviewScope != null
                ? _attachedPreviewScope.AcquiredResourceCount
                : _ownedResources?.ResourceCount ?? 0;

        public IPreviewActiveHandle? ActiveHandle
        {
            get
            {
                lock (_resourceLock)
                {
                    return _activeHandle;
                }
            }
        }

        public IPreviewProvider? ActiveProvider => Volatile.Read(ref _activeProvider);

        public string? ActiveProviderId => Volatile.Read(ref _activeProviderId);

        public PreviewPipelineContext? ActivePipelineContext => Volatile.Read(ref _activePipelineContext);

        public bool IsCompletionDeferredToHost => Volatile.Read(ref _deferCompletionToHost) != 0;

        public Task<PreviewExecutionResult> CompletionTask => _completionTcs.Task;

        public bool TryTransitionState(PreviewSessionState nextState)
        {
            PreviewSessionState previous;
            lock (_stateLock)
            {
                previous = (PreviewSessionState)_state;
                if (previous == PreviewSessionState.Disposed)
                {
                    return false;
                }

                if (previous == nextState)
                {
                    return true;
                }

                if (!IsValidTransition(previous, nextState))
                {
                    return false;
                }

                Volatile.Write(ref _state, (int)nextState);
            }

            StateChanged?.Invoke(this, previous, nextState);
            return true;
        }

        public void ReportProgress(int completedSteps, int totalSteps, string stage, string? detail = null)
        {
            if (IsDisposed)
            {
                return;
            }

            var snapshot = PreviewProgressSnapshot.Create(completedSteps, totalSteps, stage, detail);
            lock (_progressLock)
            {
                if (IsDisposed)
                {
                    return;
                }

                _progress = snapshot;
            }

            ProgressChanged?.Invoke(this, snapshot);
        }

        public void Cancel()
        {
            if (IsDisposed)
            {
                return;
            }

            TryTransitionState(PreviewSessionState.Cancelling);
            CancelTokenSourceSafely(_cts);
            if (_attachedPreviewScope != null)
            {
                try
                {
                    _attachedPreviewScope.Cancel();
                }
                catch
                {
                }
            }
        }

        public T AcquireResource<T>(T resource, long estimatedManagedBytes = 0, long estimatedGpuBytes = 0)
            where T : class, IDisposable
        {
            ArgumentNullException.ThrowIfNull(resource);

            if (!TryAcquireResource(resource, estimatedManagedBytes, estimatedGpuBytes))
            {
                throw new ObjectDisposedException(nameof(PreviewSession), "Preview session has been cancelled or disposed.");
            }

            return resource;
        }

        public bool TryAcquireResource<T>(T? resource, long estimatedManagedBytes = 0, long estimatedGpuBytes = 0)
            where T : class, IDisposable
        {
            if (resource == null)
            {
                return false;
            }

            bool acquired;
            bool delegatedToTracker = false;
            lock (_resourceLock)
            {
                if (!CanAcceptResourcesLocked())
                {
                    acquired = false;
                }
                else if (_attachedPreviewScope != null)
                {
                    delegatedToTracker = true;
                    acquired = _attachedPreviewScope.TryAcquireResource(resource, estimatedManagedBytes, estimatedGpuBytes);
                }
                else
                {
                    delegatedToTracker = true;
                    acquired = _ownedResources!.TryTrack(resource);
                }
            }

            if (!acquired)
            {
                if (!delegatedToTracker)
                {
                    DisposeSafely(resource);
                }

                return false;
            }

            if (estimatedManagedBytes > 0 || estimatedGpuBytes > 0)
            {
                AddMemoryMetrics(new PreviewMemorySnapshot(
                    ManagedBytes: Math.Max(0L, estimatedManagedBytes),
                    UnmanagedBitmapBytes: 0,
                    GpuBufferBytes: Math.Max(0L, estimatedGpuBytes),
                    GpuTextureBytes: 0,
                    StagingBytes: 0,
                    TempFileBytes: 0),
                    syncScope: false);
            }

            return true;
        }

        public void TrackCleanup(Action cleanup)
        {
            ArgumentNullException.ThrowIfNull(cleanup);

            if (!TryTrackCleanup(cleanup))
            {
                throw new ObjectDisposedException(nameof(PreviewSession), "Preview session has been cancelled or disposed.");
            }
        }

        public bool TryTrackCleanup(Action? cleanup)
        {
            if (cleanup == null)
            {
                return false;
            }

            lock (_resourceLock)
            {
                if (!CanAcceptResourcesLocked())
                {
                    return false;
                }

                if (_attachedPreviewScope != null)
                {
                    return _attachedPreviewScope.Resources.TryTrackCleanup(cleanup);
                }

                return _ownedResources!.TryTrackCleanup(cleanup);
            }
        }

        public void TrackAsyncCleanup(Func<ValueTask> cleanup)
        {
            ArgumentNullException.ThrowIfNull(cleanup);

            lock (_asyncCleanupLock)
            {
                if (IsDisposed || _token.IsCancellationRequested)
                {
                    throw new ObjectDisposedException(nameof(PreviewSession), "Preview session has been cancelled or disposed.");
                }

                _asyncCleanups.Add(cleanup);
            }
        }

        public bool AttachActiveHandle(IPreviewActiveHandle? handle)
        {
            if (handle == null)
            {
                return false;
            }

            IPreviewActiveHandle? previous = null;
            bool attached;
            lock (_resourceLock)
            {
                if (!CanAcceptResourcesLocked())
                {
                    attached = false;
                }
                else
                {
                    previous = _activeHandle;
                    _activeHandle = handle;
                    if (_attachedPreviewScope != null)
                    {
                        _attachedPreviewScope.SurfaceKind = handle.SurfaceKind;
                    }

                    attached = true;
                }
            }

            if (!attached)
            {
                DisposeSafely(handle);
                return false;
            }

            if (previous != null && !ReferenceEquals(previous, handle))
            {
                DisposeSafely(previous);
            }

            return true;
        }

        public void RecordMemoryMetrics(PreviewMemorySnapshot snapshot)
        {
            if (IsDisposed)
            {
                return;
            }

            var sanitized = new PreviewMemorySnapshot(
                Math.Max(0L, snapshot.ManagedBytes),
                Math.Max(0L, snapshot.UnmanagedBitmapBytes),
                Math.Max(0L, snapshot.GpuBufferBytes),
                Math.Max(0L, snapshot.GpuTextureBytes),
                Math.Max(0L, snapshot.StagingBytes),
                Math.Max(0L, snapshot.TempFileBytes));

            lock (_metricsLock)
            {
                if (IsDisposed)
                {
                    return;
                }

                _memoryMetrics = sanitized;
            }

            SyncPreviewScopeMemory(sanitized);
        }

        public void AddMemoryMetrics(PreviewMemorySnapshot delta)
        {
            AddMemoryMetrics(delta, syncScope: true);
        }

        public void AddDiagnostic(PreviewDiagnostic diagnostic)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            lock (_diagnosticsLock)
            {
                _diagnostics.Add(diagnostic);
            }
        }

        public void AddDiagnostics(IEnumerable<PreviewDiagnostic>? diagnostics)
        {
            if (diagnostics == null)
            {
                return;
            }

            lock (_diagnosticsLock)
            {
                foreach (var diagnostic in diagnostics)
                {
                    if (diagnostic != null)
                    {
                        _diagnostics.Add(diagnostic);
                    }
                }
            }
        }

        public bool TrySetResult(PreviewExecutionResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            var won = Interlocked.CompareExchange(ref _result, result, null) == null;
            if (won)
            {
                _completionTcs.TrySetResult(result);
            }

            return won;
        }

        public void SetResult(PreviewExecutionResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            Volatile.Write(ref _result, result);
            _completionTcs.TrySetResult(result);
        }

        internal void SetActiveProvider(IPreviewProvider? provider)
        {
            Volatile.Write(ref _activeProvider, provider);
            Volatile.Write(ref _activeProviderId, provider?.Descriptor.ProviderId);
        }

        internal void SetActivePipelineContext(PreviewPipelineContext? context)
        {
            Volatile.Write(ref _activePipelineContext, context);
        }

        public void SetCompletionDeferredToHost(bool deferred = true)
        {
            Volatile.Write(ref _deferCompletionToHost, deferred ? 1 : 0);
        }

        internal void TryCompleteExecution(PreviewExecutionResult fallbackResult)
        {
            ArgumentNullException.ThrowIfNull(fallbackResult);
            Interlocked.CompareExchange(ref _result, fallbackResult, null);
            _completionTcs.TrySetResult(Volatile.Read(ref _result) ?? fallbackResult);
        }

        public bool Suspend()
        {
            if (IsDisposed)
            {
                return false;
            }

            var current = State;
            if (current != PreviewSessionState.Active
                && current != PreviewSessionState.Updating
                && current != PreviewSessionState.DegradedFallback)
            {
                return false;
            }

            if (!TryTransitionState(PreviewSessionState.Suspended))
            {
                return false;
            }

            IPreviewActiveHandle? handle;
            lock (_resourceLock)
            {
                handle = _activeHandle;
            }

            try
            {
                handle?.Suspend();
            }
            catch (Exception ex)
            {
                AddDiagnostic(new PreviewDiagnostic(
                    Code: "PREVIEW_SUSPEND_FAILED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "Suspension",
                    ProviderId: handle?.ProviderId ?? ActiveProviderId ?? string.Empty,
                    Message: ex.Message,
                    Detail: ex.GetType().Name));
            }

            return true;
        }

        public bool Resume()
        {
            if (IsDisposed || State != PreviewSessionState.Suspended)
            {
                return false;
            }

            if (!TryTransitionState(PreviewSessionState.Active))
            {
                return false;
            }

            IPreviewActiveHandle? handle;
            lock (_resourceLock)
            {
                handle = _activeHandle;
            }

            try
            {
                handle?.Resume();
            }
            catch (Exception ex)
            {
                AddDiagnostic(new PreviewDiagnostic(
                    Code: "PREVIEW_RESUME_FAILED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "Resumption",
                    ProviderId: handle?.ProviderId ?? ActiveProviderId ?? string.Empty,
                    Message: ex.Message,
                    Detail: ex.GetType().Name));
            }

            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            TransitionToDisposed();
            CancelTokenSourceSafely(_cts);
            Volatile.Write(ref _activePipelineContext, null);

            var handle = DetachActiveHandle();
            DisposeSafely(handle);

            var asyncCleanups = DrainAsyncCleanups();
            if (asyncCleanups.Count > 0)
            {
                bool hasSyncContext = SynchronizationContext.Current != null;
                for (int i = asyncCleanups.Count - 1; i >= 0; i--)
                {
                    var cleanup = asyncCleanups[i];
                    try
                    {
                        if (hasSyncContext)
                        {
                            Task.Run(async () => await cleanup().ConfigureAwait(false)).GetAwaiter().GetResult();
                        }
                        else
                        {
                            var vt = cleanup();
                            if (!vt.IsCompletedSuccessfully)
                            {
                                vt.AsTask().GetAwaiter().GetResult();
                            }
                            else
                            {
                                vt.GetAwaiter().GetResult();
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }

            _ownedResources?.Dispose();

            if (_attachedPreviewScope != null && _ownsAttachedScope)
            {
                try
                {
                    _attachedPreviewScope.Cancel();
                    _attachedPreviewScope.Dispose();
                }
                catch
                {
                }
            }

            ResetMemoryMetrics();
            DisposeCtsSafely(_cts);
            CompleteIfPendingOnDispose();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            TransitionToDisposed();
            CancelTokenSourceSafely(_cts);
            Volatile.Write(ref _activePipelineContext, null);

            var handle = DetachActiveHandle();
            if (handle != null)
            {
                try
                {
                    await handle.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            var asyncCleanups = DrainAsyncCleanups();
            for (int i = asyncCleanups.Count - 1; i >= 0; i--)
            {
                try
                {
                    await asyncCleanups[i]().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            _ownedResources?.Dispose();

            if (_attachedPreviewScope != null && _ownsAttachedScope)
            {
                try
                {
                    _attachedPreviewScope.Cancel();
                    await _attachedPreviewScope.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            ResetMemoryMetrics();
            DisposeCtsSafely(_cts);
            CompleteIfPendingOnDispose();
        }

        private void AddMemoryMetrics(PreviewMemorySnapshot delta, bool syncScope)
        {
            if (IsDisposed)
            {
                return;
            }

            PreviewMemorySnapshot updated;
            lock (_metricsLock)
            {
                if (IsDisposed)
                {
                    return;
                }

                updated = _memoryMetrics.Add(delta);
                _memoryMetrics = updated;
            }

            if (syncScope)
            {
                SyncPreviewScopeMemory(updated);
            }
        }

        private void SyncPreviewScopeMemory(PreviewMemorySnapshot snapshot)
        {
            if (_attachedPreviewScope == null || _attachedPreviewScope.IsDisposed)
            {
                return;
            }

            try
            {
                long managedAndHost = Math.Max(0L, snapshot.ManagedBytes)
                    + Math.Max(0L, snapshot.UnmanagedBitmapBytes)
                    + Math.Max(0L, snapshot.TempFileBytes);
                _attachedPreviewScope.RecordMemoryMetrics(managedAndHost, snapshot.TotalGpuBytes);
            }
            catch
            {
            }
        }

        private void ResetMemoryMetrics()
        {
            lock (_metricsLock)
            {
                _memoryMetrics = PreviewMemorySnapshot.Zero;
            }
        }

        private bool CanAcceptResourcesLocked() =>
            Volatile.Read(ref _disposed) == 0
            && !_token.IsCancellationRequested
            && (_attachedPreviewScope == null || !_attachedPreviewScope.IsDisposed);

        private IPreviewActiveHandle? DetachActiveHandle()
        {
            lock (_resourceLock)
            {
                var handle = _activeHandle;
                _activeHandle = null;
                return handle;
            }
        }

        private List<Func<ValueTask>> DrainAsyncCleanups()
        {
            lock (_asyncCleanupLock)
            {
                var copy = new List<Func<ValueTask>>(_asyncCleanups);
                _asyncCleanups.Clear();
                return copy;
            }
        }

        private void TransitionToDisposed()
        {
            PreviewSessionState previous;
            lock (_stateLock)
            {
                previous = (PreviewSessionState)_state;
                if (previous == PreviewSessionState.Disposed)
                {
                    return;
                }

                Volatile.Write(ref _state, (int)PreviewSessionState.Disposed);
            }

            StateChanged?.Invoke(this, previous, PreviewSessionState.Disposed);
        }

        private void CompleteIfPendingOnDispose()
        {
            var cancelled = new PreviewExecutionResult(
                PreviewExecutionStatus.Cancelled,
                ActiveProviderId ?? string.Empty,
                PreviewSurfaceKind.None,
                TimeSpan.Zero,
                FromCache: false,
                SourceKind: null,
                Diagnostics: Diagnostics);
            Interlocked.CompareExchange(ref _result, cancelled, null);
            _completionTcs.TrySetResult(Volatile.Read(ref _result) ?? cancelled);
        }

        private static bool IsValidTransition(PreviewSessionState from, PreviewSessionState to)
        {
            if (from == PreviewSessionState.Disposed)
            {
                return false;
            }

            if (to == PreviewSessionState.Disposed)
            {
                return true;
            }

            if (from == PreviewSessionState.Failed)
            {
                return false;
            }

            if (from == PreviewSessionState.Cancelling)
            {
                return to == PreviewSessionState.Failed;
            }

            if (from == PreviewSessionState.Suspended)
            {
                return to is PreviewSessionState.Active
                    or PreviewSessionState.Updating
                    or PreviewSessionState.DegradedFallback
                    or PreviewSessionState.Cancelling
                    or PreviewSessionState.Failed;
            }

            return true;
        }

        private static CancellationTokenSource CreateLinkedCts(
            CancellationToken scopeToken,
            CancellationToken parentToken,
            CancellationToken externalToken)
        {
            var tokens = new List<CancellationToken>(3);
            if (scopeToken.CanBeCanceled)
            {
                tokens.Add(scopeToken);
            }

            if (parentToken.CanBeCanceled && parentToken != scopeToken)
            {
                tokens.Add(parentToken);
            }

            if (externalToken.CanBeCanceled && externalToken != scopeToken && externalToken != parentToken)
            {
                tokens.Add(externalToken);
            }

            return tokens.Count switch
            {
                0 => new CancellationTokenSource(),
                1 => CancellationTokenSource.CreateLinkedTokenSource(tokens[0]),
                2 => CancellationTokenSource.CreateLinkedTokenSource(tokens[0], tokens[1]),
                _ => CancellationTokenSource.CreateLinkedTokenSource(tokens.ToArray())
            };
        }

        private static void CancelTokenSourceSafely(CancellationTokenSource cts)
        {
            try
            {
                if (!cts.IsCancellationRequested)
                {
                    cts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException)
            {
            }
        }

        private static void DisposeCtsSafely(CancellationTokenSource cts)
        {
            try
            {
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static void DisposeSafely(IDisposable? disposable)
        {
            if (disposable == null)
            {
                return;
            }

            try
            {
                disposable.Dispose();
            }
            catch
            {
            }
        }

        private sealed class SessionProgressSinkAdapter : IOperationProgressSink
        {
            private readonly PreviewSession _session;

            public SessionProgressSinkAdapter(PreviewSession session)
            {
                _session = session;
            }

            public void Report(OperationProgressSnapshot snapshot)
            {
                ArgumentNullException.ThrowIfNull(snapshot);
                _session.ReportProgress(snapshot.Completed, snapshot.Total, snapshot.Stage, snapshot.Detail);
            }
        }
    }
}
