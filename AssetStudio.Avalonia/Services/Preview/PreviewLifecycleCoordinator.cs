#nullable enable
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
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
    /// <summary>
    /// Pure, UI-independent coordinator for preview request lifecycle, generation gating,
    /// tab suspension/resumption flags, active <see cref="PreviewScope"/> tracking, and cache badge state.
    /// </summary>
    public sealed class PreviewLifecycleCoordinator : IDisposable
    {
        private readonly object _scopeLock = new();
        private readonly SemaphoreSlim _assemblyLoaderGate = new(1, 1);
        private PreviewScope? _activeScope;
        private long _scopeGeneration;
        private int _disposed;

        public SemaphoreSlim AssemblyLoaderGate => _assemblyLoaderGate;

        public string? LastPreviewedAssetUniqueId { get; set; }

        public bool SuppressNextRightTabSelectionPreview { get; set; }

        public bool TwoDAnimWasPlayingBeforeTabSwitch { get; set; }

        public bool Scene3DAnimWasPlayingBeforeTabSwitch { get; set; }

        public long CurrentScopeGeneration => Interlocked.Read(ref _scopeGeneration);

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

        public PreviewScope BeginPreviewScope(
            string previewIdentity,
            string assetKey,
            PreviewSurfaceKind surfaceKind = PreviewSurfaceKind.None)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var nextGen = Interlocked.Increment(ref _scopeGeneration);
            var scope = new PreviewScope(previewIdentity, assetKey, nextGen, surfaceKind);

            PreviewScope? previous;
            lock (_scopeLock)
            {
                previous = _activeScope;
                _activeScope = scope;
            }

            DisposeScopeSafely(previous);
            return scope;
        }

        public void ReleaseActiveScope()
        {
            PreviewScope? previous;
            lock (_scopeLock)
            {
                previous = _activeScope;
                _activeScope = null;
            }

            DisposeScopeSafely(previous);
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

            ReleaseActiveScope();
            _assemblyLoaderGate.Dispose();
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
            catch
            {
            }
        }
    }
}
