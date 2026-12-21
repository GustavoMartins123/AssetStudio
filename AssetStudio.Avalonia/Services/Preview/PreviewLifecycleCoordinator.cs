#nullable enable
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia
{
    internal sealed class AsyncPreviewRequestCoordinator : IDisposable
    {
        private readonly GenerationCancellationGate _gate = new();

        public long CurrentRequestId => _gate.CurrentGeneration;
        public long CancelledRequestCount => _gate.CancelledGenerationCount;

        public CancellationToken BeginNewRequest(out long requestId)
        {
            return _gate.BeginNext(out requestId);
        }

        public void CancelCurrent()
        {
            _gate.CancelAll();
        }

        public bool IsCurrent(long requestId)
        {
            return _gate.IsCurrent(requestId);
        }

        public async Task<(bool Applied, long RequestId, T? Result)> RunLatestAsync<T>(
            Func<long, CancellationToken, Task<T>> backgroundWork,
            Action<long, T>? onCompleted = null)
        {
            var token = BeginNewRequest(out var requestId);
            try
            {
                var result = await Task.Run(() => backgroundWork(requestId, token), token).ConfigureAwait(false);
                if (token.IsCancellationRequested || !IsCurrent(requestId))
                {
                    return (false, requestId, default);
                }

                onCompleted?.Invoke(requestId, result);
                return (true, requestId, result);
            }
            catch (OperationCanceledException)
            {
                return (false, requestId, default);
            }
        }

        public void Dispose()
        {
            _gate.Dispose();
        }
    }
}

namespace AssetStudio.Avalonia.Services.Preview
{
    public readonly record struct PreviewSessionCoalesceResult(
        PreviewSession Session,
        bool WasCoalesced,
        bool WasResumedFromSuspension);

    /// <summary>
    /// Pure, UI-independent coordinator for preview request lifecycle, centralized <see cref="PreviewSession"/>
    /// management, single-flight deduplication, generation gating, tab suspension/resumption flags,
    /// active <see cref="PreviewScope"/> tracking, and cache badge state.
    /// </summary>
    public sealed class PreviewLifecycleCoordinator : IDisposable, IAsyncDisposable
    {
        private readonly object _scopeLock = new();
        private readonly SemaphoreSlim _assemblyLoaderGate = new(1, 1);
        private PreviewScope? _activeScope;
        private PreviewSession? _activeSession;
        private long _scopeGeneration;
        private long _sessionGeneration;
        private int _disposed;

        public PreviewLifecycleCoordinator()
        {
        }

        public event Action<PreviewSession?>? ActiveSessionChanged;

        public SemaphoreSlim AssemblyLoaderGate => _assemblyLoaderGate;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public Func<ExecutionContextToken>? ExecutionContextReader { get; set; }

        public string? LastPreviewedAssetUniqueId { get; set; }

        public bool SuppressNextRightTabSelectionPreview { get; set; }

        public bool TwoDAnimWasPlayingBeforeTabSwitch { get; set; }

        public bool Scene3DAnimWasPlayingBeforeTabSwitch { get; set; }

        public long CurrentScopeGeneration => Interlocked.Read(ref _scopeGeneration);

        public long CurrentSessionGeneration => Interlocked.Read(ref _sessionGeneration);

        public PreviewScope? ActiveScope
        {
            get
            {
                lock (_scopeLock)
                {
                    return _activeScope;
                }
            }
        }

        public PreviewSession? ActiveSession
        {
            get
            {
                lock (_scopeLock)
                {
                    return _activeSession;
                }
            }
        }

        public bool IsCurrentSession(long generation)
        {
            return !IsDisposed
                && generation > 0
                && Interlocked.Read(ref _sessionGeneration) == generation;
        }

        public PreviewSession BeginSession(
            PreviewAssetIdentity identity,
            CancellationToken parentCancellationToken = default,
            CancellationToken externalCancellationToken = default,
            IPreviewScopeContextProvider? scopeContextProvider = null,
            PreviewSurfaceKind initialSurfaceKind = PreviewSurfaceKind.None)
        {
            var result = TryCoalesceOrBeginSession(
                identity,
                forceReload: true,
                parentCancellationToken: parentCancellationToken,
                externalCancellationToken: externalCancellationToken,
                scopeContextProvider: scopeContextProvider,
                initialSurfaceKind: initialSurfaceKind);
            return result.Session;
        }

        public PreviewSessionCoalesceResult TryCoalesceOrBeginSession(
            PreviewAssetIdentity identity,
            bool forceReload = false,
            CancellationToken parentCancellationToken = default,
            CancellationToken externalCancellationToken = default,
            IPreviewScopeContextProvider? scopeContextProvider = null,
            PreviewSurfaceKind initialSurfaceKind = PreviewSurfaceKind.None)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            var effectiveParentToken = parentCancellationToken.CanBeCanceled
                ? parentCancellationToken
                : scopeContextProvider?.ParentCancellationToken ?? CancellationToken.None;

            PreviewSession? existingToResume = null;
            PreviewSession? previousSession = null;
            PreviewScope? previousScope = null;
            PreviewSession? createdSession = null;

            lock (_scopeLock)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);

                if (!forceReload
                    && _activeSession != null
                    && !_activeSession.IsDisposed
                    && !_activeSession.CancellationToken.IsCancellationRequested
                    && _activeSession.Identity.MatchesSingleFlight(identity))
                {
                    var state = _activeSession.State;
                    if (state == PreviewSessionState.Suspended)
                    {
                        existingToResume = _activeSession;
                    }
                    else if (state is (>= PreviewSessionState.Resolving and <= PreviewSessionState.Updating)
                        or PreviewSessionState.DegradedFallback
                        or PreviewSessionState.Idle)
                    {
                        return new PreviewSessionCoalesceResult(
                            _activeSession,
                            WasCoalesced: true,
                            WasResumedFromSuspension: false);
                    }
                }

                if (existingToResume == null)
                {
                    var nextSessionGen = Interlocked.Increment(ref _sessionGeneration);
                    var nextScopeGen = Interlocked.Increment(ref _scopeGeneration);

                    var scopeIdentity = !string.IsNullOrWhiteSpace(identity.DisplayName)
                        ? identity.DisplayName
                        : identity.AssetUniqueId;
                    var attachedScope = scopeContextProvider?.CreatePreviewScope(
                            scopeIdentity,
                            identity.AssetUniqueId,
                            initialSurfaceKind)
                        ?? new PreviewScope(
                            scopeIdentity,
                            identity.AssetUniqueId,
                            nextScopeGen,
                            initialSurfaceKind,
                            effectiveParentToken);

                    createdSession = new PreviewSession(
                        identity: identity,
                        sessionGeneration: nextSessionGen,
                        isGenerationCurrent: IsCurrentSession,
                        attachedPreviewScope: attachedScope,
                        ownsAttachedScope: true,
                        parentCancellationToken: effectiveParentToken,
                        externalCancellationToken: externalCancellationToken);

                    previousSession = _activeSession;
                    previousScope = _activeScope;
                    _activeSession = createdSession;
                    _activeScope = attachedScope;
                    if (!string.IsNullOrEmpty(identity.AssetUniqueId))
                    {
                        LastPreviewedAssetUniqueId = identity.AssetUniqueId;
                    }
                }
            }

            if (existingToResume != null)
            {
                var resumed = existingToResume.Resume();
                return new PreviewSessionCoalesceResult(
                    existingToResume,
                    WasCoalesced: true,
                    WasResumedFromSuspension: resumed);
            }

            DisposePreviousSafely(previousSession, previousScope);
            ActiveSessionChanged?.Invoke(createdSession);

            return new PreviewSessionCoalesceResult(
                createdSession!,
                WasCoalesced: false,
                WasResumedFromSuspension: false);
        }

        public bool SuspendActiveSession()
        {
            if (IsDisposed)
            {
                return false;
            }

            PreviewSession? current;
            lock (_scopeLock)
            {
                current = _activeSession;
            }

            return current != null && current.Suspend();
        }

        public bool ResumeActiveSession()
        {
            if (IsDisposed)
            {
                return false;
            }

            PreviewSession? current;
            lock (_scopeLock)
            {
                current = _activeSession;
            }

            return current != null && current.Resume();
        }

        public void CancelActiveSession()
        {
            PreviewSession? current;
            lock (_scopeLock)
            {
                current = _activeSession;
            }

            current?.Cancel();
        }

        public void ReleaseActiveSession()
        {
            PreviewSession? previousSession;
            PreviewScope? previousScope;

            lock (_scopeLock)
            {
                previousSession = _activeSession;
                previousScope = _activeScope;
                _activeSession = null;
                if (previousSession != null && ReferenceEquals(previousScope, previousSession.AttachedPreviewScope))
                {
                    _activeScope = null;
                }
                else
                {
                    previousScope = null;
                }

                if (previousSession != null)
                {
                    Interlocked.Increment(ref _sessionGeneration);
                }
            }

            if (previousSession != null)
            {
                DisposePreviousSafely(previousSession, previousScope);
                ActiveSessionChanged?.Invoke(null);
            }
        }

        public PreviewScope BeginPreviewScope(
            string previewIdentity,
            string assetKey,
            PreviewSurfaceKind surfaceKind = PreviewSurfaceKind.None)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            var nextGen = Interlocked.Increment(ref _scopeGeneration);
            var scope = new PreviewScope(previewIdentity, assetKey, nextGen, surfaceKind);

            PreviewScope? previousScope;
            PreviewSession? previousSession;
            lock (_scopeLock)
            {
                previousScope = _activeScope;
                previousSession = _activeSession;
                _activeScope = scope;
                _activeSession = null;
                if (previousSession != null)
                {
                    Interlocked.Increment(ref _sessionGeneration);
                }
            }

            DisposePreviousSafely(previousSession, previousScope);
            if (previousSession != null)
            {
                ActiveSessionChanged?.Invoke(null);
            }

            return scope;
        }

        public void ReleaseActiveScope()
        {
            PreviewScope? previousScope;
            PreviewSession? previousSession;
            lock (_scopeLock)
            {
                previousScope = _activeScope;
                previousSession = _activeSession;
                _activeScope = null;
                _activeSession = null;
                if (previousSession != null)
                {
                    Interlocked.Increment(ref _sessionGeneration);
                }
            }

            DisposePreviousSafely(previousSession, previousScope);
            if (previousSession != null)
            {
                ActiveSessionChanged?.Invoke(null);
            }
        }

        internal CancellationToken BeginAsyncPreviewRequest(
            PreviewSessionViewModel previewSession,
            Func<long> readPreviewVersion,
            out long requestId,
            out long previewVersion)
        {
            ArgumentNullException.ThrowIfNull(previewSession);
            ArgumentNullException.ThrowIfNull(readPreviewVersion);

            previewVersion = readPreviewVersion();
            previewSession.SyncPreviewVersion(previewVersion);
            return previewSession.PreviewCoordinator.BeginNewRequest(out requestId);
        }

        internal bool IsPreviewRequestCurrent(
            PreviewSessionViewModel previewSession,
            long requestId,
            long previewVersion,
            Func<long> readPreviewVersion,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(previewSession);
            ArgumentNullException.ThrowIfNull(readPreviewVersion);

            return !token.IsCancellationRequested
                && previewSession.PreviewCoordinator.IsCurrent(requestId)
                && readPreviewVersion() == previewVersion;
        }

        internal long CancelPendingPreview(
            PreviewResolutionCoordinatorService resolutionCoordinator,
            PreviewSessionViewModel previewSession,
            Action cancelVideoPreviewLoad,
            Func<long> incrementPreviewVersion)
        {
            ArgumentNullException.ThrowIfNull(resolutionCoordinator);
            ArgumentNullException.ThrowIfNull(previewSession);
            ArgumentNullException.ThrowIfNull(cancelVideoPreviewLoad);
            ArgumentNullException.ThrowIfNull(incrementPreviewVersion);

            ReleaseActiveScope();
            resolutionCoordinator.ClearActivePreview();
            cancelVideoPreviewLoad();
            previewSession.CancelPendingPreview();
            var nextVersion = incrementPreviewVersion();
            previewSession.SyncPreviewVersion(nextVersion);
            return nextVersion;
        }

        public bool TryConsumeSuppressedRightTabSelection()
        {
            if (!SuppressNextRightTabSelectionPreview)
            {
                return false;
            }

            SuppressNextRightTabSelectionPreview = false;
            return true;
        }

        public void ResetTabResumeFlags()
        {
            TwoDAnimWasPlayingBeforeTabSwitch = false;
            Scene3DAnimWasPlayingBeforeTabSwitch = false;
        }

        public bool CanResumeCurrentPreviewAsset(string? currentlySelectedUniqueId)
        {
            return !string.IsNullOrEmpty(currentlySelectedUniqueId)
                && string.Equals(LastPreviewedAssetUniqueId, currentlySelectedUniqueId, StringComparison.Ordinal);
        }

        public static string FormatPreviewCacheBadge(
            bool fromCache,
            string? sourceKind,
            bool materialsLoading = false)
        {
            return PreviewCacheBadgeFormatter.Format(fromCache, sourceKind, materialsLoading);
        }

        public static bool ShouldShowPreviewCacheBadge(bool fromCache, bool materialsLoading = false)
        {
            return PreviewCacheBadgeFormatter.ShouldShow(fromCache, materialsLoading);
        }

        public static void UpdatePreviewCacheBadge(
            PreviewSessionViewModel previewSession,
            bool fromCache,
            string? sourceKind = null,
            bool materialsLoading = false)
        {
            ArgumentNullException.ThrowIfNull(previewSession);
            previewSession.UpdateCacheBadge(fromCache, sourceKind, materialsLoading);
        }

        public static void ClearPreviewCacheBadge(PreviewSessionViewModel previewSession)
        {
            ArgumentNullException.ThrowIfNull(previewSession);
            previewSession.ClearCacheBadge();
        }

        public static string FormatMediaTime(long currentMs, long totalMs)
        {
            return MediaPlaybackViewModel.FormatTimeRange(currentMs, totalMs);
        }

        public static string GetPreviewAssetId(AssetStudio.Object asset)
        {
            ArgumentNullException.ThrowIfNull(asset);
            var source = asset.assetsFile?.fullName ?? asset.assetsFile?.fileName ?? string.Empty;
            return string.Concat(source, "\u001f", asset.m_PathID.ToString(CultureInfo.InvariantCulture));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            PreviewSession? previousSession;
            PreviewScope? previousScope;
            lock (_scopeLock)
            {
                previousSession = _activeSession;
                previousScope = _activeScope;
                _activeSession = null;
                _activeScope = null;
                Interlocked.Increment(ref _sessionGeneration);
            }

            DisposePreviousSafely(previousSession, previousScope);
            _assemblyLoaderGate.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            PreviewSession? previousSession;
            PreviewScope? previousScope;
            lock (_scopeLock)
            {
                previousSession = _activeSession;
                previousScope = _activeScope;
                _activeSession = null;
                _activeScope = null;
                Interlocked.Increment(ref _sessionGeneration);
            }

            if (previousSession != null)
            {
                try
                {
                    previousSession.Cancel();
                    await previousSession.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not ObjectDisposedException and not OperationCanceledException)
                {
                    Logger.Warning($"Failed to dispose preview session asynchronously: {ex.Message}");
                }
            }

            if (previousScope != null && !ReferenceEquals(previousScope, previousSession?.AttachedPreviewScope))
            {
                try
                {
                    previousScope.Cancel();
                    await previousScope.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not ObjectDisposedException and not OperationCanceledException)
                {
                    Logger.Warning($"Failed to dispose preview scope asynchronously: {ex.Message}");
                }
            }

            _assemblyLoaderGate.Dispose();
        }

        private static void DisposePreviousSafely(PreviewSession? session, PreviewScope? scope)
        {
            if (session != null)
            {
                try
                {
                    session.Cancel();
                    session.Dispose();
                }
                catch (Exception ex) when (ex is not ObjectDisposedException and not OperationCanceledException)
                {
                    Logger.Warning($"Failed to dispose preview session: {ex.Message}");
                }
            }

            if (scope != null && !ReferenceEquals(scope, session?.AttachedPreviewScope))
            {
                DisposeScopeSafely(scope);
            }
        }

        private static void DisposeScopeSafely(PreviewScope? scope)
        {
            if (scope == null)
            {
                return;
            }

            try
            {
                scope.Cancel();
                scope.Dispose();
            }
            catch (Exception ex) when (ex is not ObjectDisposedException and not OperationCanceledException)
            {
                Logger.Warning($"Failed to dispose preview scope: {ex.Message}");
            }
        }
    }
}
