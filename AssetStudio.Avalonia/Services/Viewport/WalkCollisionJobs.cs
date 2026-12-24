#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia.Services.Viewport;

using Vector3 = System.Numerics.Vector3;

/// <summary>Single-flight CPU collision jobs with coalesced latest-target bubble queueing,
/// stale-target cancellation/rejection, load-time EMA tracking, and explicit failure/backoff state.</summary>
internal sealed class WalkCollisionJobs : IDisposable
{
    private const float DefaultBubbleLoadTimeEmaSeconds = 0.15f;
    private const float MinBubbleLoadTimeEmaSeconds = 0.01f;
    private const float MaxRetryBackoffSeconds = 4.0f;
    private const float BaseRetryBackoffSeconds = 0.25f;

    private readonly record struct BubbleBuildRequest(
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? OccMap,
        Func<CancellationToken, MeshPreviewControl.Scene3DLazyResolveScope> OpenScope,
        Action OnReady,
        Scene3DColliderIndex TargetIndex,
        Scene3DPreviewSnapshot Snapshot,
        Vector3 TargetCenter,
        float BubbleRadius,
        Vector3? EnvelopeBoundsMin,
        Vector3? EnvelopeBoundsMax,
        Vector3? LookAheadVelocity,
        float LookAheadSeconds,
        Scene3DCullingAccelerator? CullingAccelerator,
        IReadOnlyList<Scene3DLiveTransformOverride>? LiveTransformOverrides,
        bool IncludeInactive,
        uint LayerMask,
        bool InvalidatesGround,
        Func<Vector3>? GetLiveFeetPosition,
        float StaleDistanceTolerance);

    private int _disposed;
    private readonly object _activeTasksLock = new();
    private readonly HashSet<Task> _activeTasks = new();

    private readonly object colliderIndexAsyncLock = new();
    private CancellationTokenSource? colliderIndexBuildCts;
    private int colliderIndexBuildGeneration;
    private bool colliderIndexBuildInFlight;
    private Scene3DPreviewSnapshot? colliderIndexBuildSnapshot;
    private bool colliderIndexBuildWantFullFallback;
    private bool colliderIndexBuildSkipNativeColliders;
    private Scene3DColliderIndex? pendingPreparedColliderIndex;
    private Scene3DPreviewSnapshot? pendingPreparedColliderIndexSnapshot;
    private bool pendingPreparedColliderIndexUsedVisualFallback;
    private bool pendingPreparedColliderIndexSkippedNativeColliders;
    private volatile bool hasPendingPreparedColliderIndex;
    private WalkCollisionResidencyState indexState = WalkCollisionResidencyState.Unloaded;
    private string? lastIndexError;
    private int indexFailureCount;
    private long nextIndexRetryTimestamp;

    private readonly object visualBubbleAsyncLock = new();
    private CancellationTokenSource? visualBubbleBuildCts;
    private PreparedVisualMeshProximityBubble? pendingPreparedVisualBubble;
    private Scene3DColliderIndex? pendingPreparedVisualBubbleTargetIndex;
    private int visualBubbleBuildGeneration;
    private volatile bool visualBubbleBuildInFlight;
    private volatile bool hasPendingPreparedVisualBubble;
    private bool pendingVisualBubbleInvalidatesGround;
    private BubbleBuildRequest? activeBubbleRequest;
    private BubbleBuildRequest? queuedBubbleRequest;
    private WalkCollisionResidencyState bubbleState = WalkCollisionResidencyState.Unloaded;
    private string? lastBubbleError;
    private int bubbleFailureCount;
    private long nextBubbleRetryTimestamp;
    private float bubbleLoadTimeEmaSeconds = DefaultBubbleLoadTimeEmaSeconds;
    private float lastBubbleLoadSeconds;
    private bool hasMeasuredBubbleLoad;

    internal bool IndexPending
    {
        get { lock (colliderIndexAsyncLock) return colliderIndexBuildInFlight || hasPendingPreparedColliderIndex; }
    }
    internal bool BubblePending
    {
        get
        {
            lock (visualBubbleAsyncLock)
                return visualBubbleBuildInFlight || hasPendingPreparedVisualBubble || queuedBubbleRequest != null;
        }
    }
    internal bool HasIndex => hasPendingPreparedColliderIndex;
    internal bool HasBubble => hasPendingPreparedVisualBubble;
    internal bool IsBuildingIndex
    {
        get { lock (colliderIndexAsyncLock) return colliderIndexBuildInFlight; }
    }
    internal bool IsBuildingBubble => visualBubbleBuildInFlight;
    internal bool HasQueuedBubble
    {
        get { lock (visualBubbleAsyncLock) return queuedBubbleRequest != null; }
    }
    internal WalkCollisionResidencyState IndexState
    {
        get { lock (colliderIndexAsyncLock) return indexState; }
    }
    internal WalkCollisionResidencyState BubbleState
    {
        get { lock (visualBubbleAsyncLock) return bubbleState; }
    }
    internal string? LastIndexError
    {
        get { lock (colliderIndexAsyncLock) return lastIndexError; }
    }
    internal string? LastBubbleError
    {
        get { lock (visualBubbleAsyncLock) return lastBubbleError; }
    }
    internal int IndexFailureCount
    {
        get { lock (colliderIndexAsyncLock) return indexFailureCount; }
    }
    internal int BubbleFailureCount
    {
        get { lock (visualBubbleAsyncLock) return bubbleFailureCount; }
    }
    internal bool CanRetryIndexNow
    {
        get
        {
            lock (colliderIndexAsyncLock)
                return indexState != WalkCollisionResidencyState.Failed || Stopwatch.GetTimestamp() >= nextIndexRetryTimestamp;
        }
    }
    internal bool CanRetryBubbleNow
    {
        get
        {
            lock (visualBubbleAsyncLock)
                return bubbleState != WalkCollisionResidencyState.Failed || Stopwatch.GetTimestamp() >= nextBubbleRetryTimestamp;
        }
    }
    internal int GetRetryDelayMs()
    {
        long now = Stopwatch.GetTimestamp();
        long waitTicks = 0;
        lock (colliderIndexAsyncLock)
        {
            if (indexState == WalkCollisionResidencyState.Failed && nextIndexRetryTimestamp > now)
            {
                waitTicks = Math.Max(waitTicks, nextIndexRetryTimestamp - now);
            }
        }
        lock (visualBubbleAsyncLock)
        {
            if (bubbleState == WalkCollisionResidencyState.Failed && nextBubbleRetryTimestamp > now)
            {
                waitTicks = Math.Max(waitTicks, nextBubbleRetryTimestamp - now);
            }
        }
        if (waitTicks <= 0)
        {
            return 0;
        }
        double ms = waitTicks * 1000.0 / Stopwatch.Frequency;
        return Math.Clamp((int)Math.Ceiling(ms), 16, 250);
    }
    internal float BubbleLoadTimeEmaSeconds
    {
        get { lock (visualBubbleAsyncLock) return bubbleLoadTimeEmaSeconds; }
    }
    internal float LastBubbleLoadSeconds
    {
        get { lock (visualBubbleAsyncLock) return lastBubbleLoadSeconds; }
    }

    internal Scene3DColliderIndex? TakeIndex(out Scene3DPreviewSnapshot? preparedSnapshot,
        out bool preparedFallback, out bool preparedSkipNative)
    {
        Scene3DColliderIndex? prepared;
        lock (colliderIndexAsyncLock)
        {
            prepared = pendingPreparedColliderIndex;
            preparedSnapshot = pendingPreparedColliderIndexSnapshot;
            preparedFallback = pendingPreparedColliderIndexUsedVisualFallback;
            preparedSkipNative = pendingPreparedColliderIndexSkippedNativeColliders;
            pendingPreparedColliderIndex = null;
            pendingPreparedColliderIndexSnapshot = null;
            hasPendingPreparedColliderIndex = false;
            if (prepared != null)
            {
                indexState = WalkCollisionResidencyState.Resident;
            }
        }
        return prepared;
    }

    internal PreparedVisualMeshProximityBubble? TakeBubble(out Scene3DColliderIndex? targetIndex,
        out bool invalidatesGround)
    {
        PreparedVisualMeshProximityBubble? prepared;
        lock (visualBubbleAsyncLock)
        {
            prepared = pendingPreparedVisualBubble;
            targetIndex = pendingPreparedVisualBubbleTargetIndex;
            invalidatesGround = pendingVisualBubbleInvalidatesGround;
            pendingPreparedVisualBubble = null;
            pendingPreparedVisualBubbleTargetIndex = null;
            hasPendingPreparedVisualBubble = false;
            pendingVisualBubbleInvalidatesGround = false;
            if (prepared != null && !visualBubbleBuildInFlight && prepared.FailedTerrainCount == 0)
            {
                bubbleState = WalkCollisionResidencyState.Resident;
            }
        }
        return prepared;
    }

    internal void ResetFailureBackoff()
    {
        lock (colliderIndexAsyncLock)
        {
            if (indexState == WalkCollisionResidencyState.Failed)
            {
                indexState = WalkCollisionResidencyState.Unloaded;
            }
            lastIndexError = null;
            indexFailureCount = 0;
            nextIndexRetryTimestamp = 0;
        }
        lock (visualBubbleAsyncLock)
        {
            if (bubbleState == WalkCollisionResidencyState.Failed)
            {
                bubbleState = WalkCollisionResidencyState.Unloaded;
            }
            lastBubbleError = null;
            bubbleFailureCount = 0;
            nextBubbleRetryTimestamp = 0;
        }
    }

    internal void CancelAllForTeleport()
    {
        CancelBubble();
        lock (visualBubbleAsyncLock)
        {
            lastBubbleError = null;
            bubbleFailureCount = 0;
            nextBubbleRetryTimestamp = 0;
            bubbleState = WalkCollisionResidencyState.Unloaded;
        }
    }

    private void TrackTask(Task task)
    {
        lock (_activeTasksLock)
        {
            _activeTasks.Add(task);
        }
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                var owner = (WalkCollisionJobs)state!;
                lock (owner._activeTasksLock)
                {
                    owner._activeTasks.Remove(completed);
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal Task DrainAsync()
    {
        CancelIndex();
        CancelBubble();
        Task[] pending;
        lock (_activeTasksLock)
        {
            if (_activeTasks.Count == 0)
            {
                return Task.CompletedTask;
            }
            pending = new Task[_activeTasks.Count];
            _activeTasks.CopyTo(pending);
        }
        return Task.WhenAll(pending);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelIndex();
        CancelBubble();
    }

    internal void CancelIndex()
    {
        CancellationTokenSource? ctsToCancel;
        Scene3DColliderIndex? stalePrepared;
        lock (colliderIndexAsyncLock)
        {
            colliderIndexBuildGeneration++;
            ctsToCancel = colliderIndexBuildCts;
            colliderIndexBuildCts = null;
            colliderIndexBuildInFlight = false;
            colliderIndexBuildSnapshot = null;
            stalePrepared = pendingPreparedColliderIndex;
            pendingPreparedColliderIndex = null;
            pendingPreparedColliderIndexSnapshot = null;
            hasPendingPreparedColliderIndex = false;
            if (indexState == WalkCollisionResidencyState.Loading)
            {
                indexState = WalkCollisionResidencyState.Unloaded;
            }
        }

        SafeCancel(ctsToCancel);
        stalePrepared?.Dispose();
    }

    internal void CancelBubble()
    {
        CancellationTokenSource? ctsToCancel;
        PreparedVisualMeshProximityBubble? stalePrepared;
        lock (visualBubbleAsyncLock)
        {
            visualBubbleBuildGeneration++;
            ctsToCancel = visualBubbleBuildCts;
            visualBubbleBuildCts = null;
            visualBubbleBuildInFlight = false;
            activeBubbleRequest = null;
            queuedBubbleRequest = null;
            stalePrepared = pendingPreparedVisualBubble;
            pendingPreparedVisualBubble = null;
            pendingPreparedVisualBubbleTargetIndex = null;
            hasPendingPreparedVisualBubble = false;
            pendingVisualBubbleInvalidatesGround = false;
            if (bubbleState == WalkCollisionResidencyState.Loading)
            {
                bubbleState = WalkCollisionResidencyState.Unloaded;
            }
        }

        SafeCancel(ctsToCancel);
        stalePrepared?.Dispose();
    }

    private static void SafeCancel(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static long ComputeNextRetryTimestamp(int failureCount)
    {
        float backoffSeconds = MathF.Min(MaxRetryBackoffSeconds, BaseRetryBackoffSeconds * MathF.Pow(2f, Math.Max(0, failureCount - 1)));
        return Stopwatch.GetTimestamp() + (long)(backoffSeconds * Stopwatch.Frequency);
    }

    private void RecordBubbleLoadDuration(long startTimestamp)
    {
        double elapsed = (Stopwatch.GetTimestamp() - startTimestamp) / (double)Stopwatch.Frequency;
        if (!double.IsFinite(elapsed) || elapsed < 0d)
        {
            return;
        }

        float measured = MathF.Max(MinBubbleLoadTimeEmaSeconds, (float)elapsed);
        lock (visualBubbleAsyncLock)
        {
            lastBubbleLoadSeconds = measured;
            bubbleLoadTimeEmaSeconds = hasMeasuredBubbleLoad
                ? bubbleLoadTimeEmaSeconds * 0.75f + measured * 0.25f
                : measured;
            hasMeasuredBubbleLoad = true;
        }
    }

    internal void StartIndex(
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? occMap,
        Func<CancellationToken, MeshPreviewControl.Scene3DLazyResolveScope> openScope,
        Action onReady,
        Scene3DPreviewSnapshot snapshot,
        bool wantFullFallback,
        bool skipNativeColliders,
        bool wantInitialVisualBubble,
        Vector3 initialBubbleCenter,
        bool includeInactive,
        uint layerMask,
        float bubbleRadius = Scene3DColliderIndex.DefaultVisualMeshBubbleRadius,
        Vector3? envelopeBoundsMin = null,
        Vector3? envelopeBoundsMax = null,
        Vector3? lookAheadVelocity = null,
        float lookAheadSeconds = 0f,
        Scene3DCullingAccelerator? cullingAccelerator = null,
        IReadOnlyList<Scene3DLiveTransformOverride>? liveTransformOverrides = null,
        bool forceRetry = false)
    {
        CancellationTokenSource cts;
        int buildGen;
        lock (colliderIndexAsyncLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (colliderIndexBuildInFlight
                && ReferenceEquals(colliderIndexBuildSnapshot, snapshot)
                && colliderIndexBuildWantFullFallback == wantFullFallback
                && colliderIndexBuildSkipNativeColliders == skipNativeColliders)
            {
                return;
            }

            bool sameFailedTarget = indexState == WalkCollisionResidencyState.Failed
                && ReferenceEquals(colliderIndexBuildSnapshot, snapshot)
                && colliderIndexBuildWantFullFallback == wantFullFallback
                && colliderIndexBuildSkipNativeColliders == skipNativeColliders;
            if (sameFailedTarget && !forceRetry && Stopwatch.GetTimestamp() < nextIndexRetryTimestamp)
            {
                return;
            }
        }

        CancelIndex();
        lock (colliderIndexAsyncLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            colliderIndexBuildInFlight = true;
            colliderIndexBuildSnapshot = snapshot;
            colliderIndexBuildWantFullFallback = wantFullFallback;
            colliderIndexBuildSkipNativeColliders = skipNativeColliders;
            indexState = WalkCollisionResidencyState.Loading;
            lastIndexError = null;
            buildGen = ++colliderIndexBuildGeneration;
            cts = new CancellationTokenSource();
            colliderIndexBuildCts = cts;
        }

        var task = Task.Run(() =>
        {
            Scene3DColliderIndex? built = null;
            string? failureMessage = null;
            int initialBubbleFailedTerrainCount = 0;
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                using var resolveScope = openScope(cts.Token);
                built = Scene3DColliderIndex.BuildFromSnapshot(
                    snapshot,
                    includeVisualMeshFallbackWhenNoColliders: wantFullFallback,
                    occluderMeshes: occMap,
                    resolveTerrainData: resolveScope.ResolveTerrainData,
                    skipNativeColliders: skipNativeColliders,
                    resolveMesh: resolveScope.ResolveMesh,
                    liveTransformOverrides: liveTransformOverrides,
                    resolveTerrainDataWithPath: resolveScope.ResolveTerrainDataWithPath);

                cts.Token.ThrowIfCancellationRequested();

                if (wantInitialVisualBubble)
                {
                    long bubbleStartTs = Stopwatch.GetTimestamp();
                    PreparedVisualMeshProximityBubble? preparedBubble = built.PrepareVisualMeshProximityBubble(
                        snapshot,
                        initialBubbleCenter,
                        bubbleRadius,
                        occMap,
                        resolveMesh: resolveScope.ResolveMesh,
                        includeInactive: includeInactive,
                        layerMask: layerMask,
                        resolveTerrainData: resolveScope.ResolveTerrainData,
                        cancellationToken: cts.Token,
                        envelopeBoundsMin: envelopeBoundsMin,
                        envelopeBoundsMax: envelopeBoundsMax,
                        lookAheadVelocity: lookAheadVelocity,
                        lookAheadSeconds: lookAheadSeconds,
                        cullingAccelerator: cullingAccelerator,
                        liveTransformOverrides: liveTransformOverrides,
                        resolveTerrainDataWithPath: resolveScope.ResolveTerrainDataWithPath);
                    if (preparedBubble != null)
                    {
                        bool applied = false;
                        try
                        {
                            applied = built.ApplyPreparedVisualMeshProximityBubble(preparedBubble);
                        }
                        finally
                        {
                            if (!applied)
                            {
                                preparedBubble.Dispose();
                            }
                        }
                        if (applied)
                        {
                            RecordBubbleLoadDuration(bubbleStartTs);
                            initialBubbleFailedTerrainCount = preparedBubble.FailedTerrainCount;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                built?.Dispose();
                built = null;
            }
            catch (Exception ex)
            {
                failureMessage = ex.Message;
                Logger.Warning($"Walk collider index build failed for scene '{snapshot.SceneTitle}': {ex.Message}");
                built?.Dispose();
                built = null;
            }
            finally
            {
                Scene3DColliderIndex? toDispose = null;
                bool indexPublished = false;
                bool shouldNotifyUi = false;
                bool wasCanceled = cts.IsCancellationRequested;
                lock (colliderIndexAsyncLock)
                {
                    if (ReferenceEquals(colliderIndexBuildCts, cts))
                    {
                        colliderIndexBuildCts = null;
                        colliderIndexBuildInFlight = false;
                    }

                    if (built != null && buildGen == colliderIndexBuildGeneration && !wasCanceled)
                    {
                        toDispose = pendingPreparedColliderIndex;
                        pendingPreparedColliderIndex = built;
                        pendingPreparedColliderIndexSnapshot = snapshot;
                        pendingPreparedColliderIndexUsedVisualFallback = wantFullFallback;
                        pendingPreparedColliderIndexSkippedNativeColliders = skipNativeColliders;
                        hasPendingPreparedColliderIndex = true;
                        colliderIndexBuildSnapshot = null;
                        indexState = WalkCollisionResidencyState.Resident;
                        lastIndexError = null;
                        indexFailureCount = 0;
                        nextIndexRetryTimestamp = 0;
                        built = null;
                        indexPublished = true;
                        shouldNotifyUi = true;
                    }
                    else if (failureMessage != null && buildGen == colliderIndexBuildGeneration && !wasCanceled)
                    {
                        indexFailureCount++;
                        lastIndexError = failureMessage;
                        indexState = WalkCollisionResidencyState.Failed;
                        nextIndexRetryTimestamp = ComputeNextRetryTimestamp(indexFailureCount);
                        shouldNotifyUi = true;
                    }
                    else
                    {
                        toDispose = built;
                        built = null;
                        if (buildGen == colliderIndexBuildGeneration && indexState == WalkCollisionResidencyState.Loading && !hasPendingPreparedColliderIndex)
                        {
                            indexState = WalkCollisionResidencyState.Unloaded;
                        }
                    }
                }

                if (indexPublished && initialBubbleFailedTerrainCount > 0)
                {
                    lock (visualBubbleAsyncLock)
                    {
                        if (!visualBubbleBuildInFlight && !hasPendingPreparedVisualBubble)
                        {
                            bubbleFailureCount++;
                            lastBubbleError = $"{initialBubbleFailedTerrainCount} terrain tile(s) failed to decode";
                            bubbleState = WalkCollisionResidencyState.Failed;
                            nextBubbleRetryTimestamp = ComputeNextRetryTimestamp(bubbleFailureCount);
                        }
                    }
                }

                toDispose?.Dispose();
                cts.Dispose();
                if (shouldNotifyUi && Volatile.Read(ref colliderIndexBuildGeneration) == buildGen)
                {
                    onReady();
                }
            }
        });
        TrackTask(task);
    }

    private static bool IsEquivalentBubbleRequest(in BubbleBuildRequest a, in BubbleBuildRequest b)
    {
        if (!ReferenceEquals(a.TargetIndex, b.TargetIndex)
            || !ReferenceEquals(a.Snapshot, b.Snapshot)
            || a.IncludeInactive != b.IncludeInactive
            || a.LayerMask != b.LayerMask)
        {
            return false;
        }

        if (MathF.Abs(a.BubbleRadius - b.BubbleRadius) > 0.5f)
        {
            return false;
        }

        return Vector3.DistanceSquared(a.TargetCenter, b.TargetCenter) <= 0.25f * 0.25f;
    }

    internal void StartBubble(
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? occMap,
        Func<CancellationToken, MeshPreviewControl.Scene3DLazyResolveScope> openScope,
        Action onReady,
        Scene3DColliderIndex targetIndex,
        Scene3DPreviewSnapshot snapshot,
        Vector3 targetCenter,
        bool includeInactive,
        uint layerMask,
        bool invalidatesGround,
        float bubbleRadius = Scene3DColliderIndex.DefaultVisualMeshBubbleRadius,
        Vector3? envelopeBoundsMin = null,
        Vector3? envelopeBoundsMax = null,
        Vector3? lookAheadVelocity = null,
        float lookAheadSeconds = 0f,
        Scene3DCullingAccelerator? cullingAccelerator = null,
        IReadOnlyList<Scene3DLiveTransformOverride>? liveTransformOverrides = null,
        Func<Vector3>? getLiveFeetPosition = null,
        float staleDistanceTolerance = 0f,
        bool forceSupersede = false)
    {
        var request = new BubbleBuildRequest(
            occMap,
            openScope,
            onReady,
            targetIndex,
            snapshot,
            targetCenter,
            bubbleRadius,
            envelopeBoundsMin,
            envelopeBoundsMax,
            lookAheadVelocity,
            lookAheadSeconds,
            cullingAccelerator,
            liveTransformOverrides,
            includeInactive,
            layerMask,
            invalidatesGround,
            getLiveFeetPosition,
            staleDistanceTolerance);

        CancellationTokenSource? ctsToCancel = null;
        lock (visualBubbleAsyncLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (visualBubbleBuildInFlight)
            {
                if (!forceSupersede
                    && activeBubbleRequest is { } activeExisting
                    && IsEquivalentBubbleRequest(in activeExisting, in request))
                {
                    return;
                }

                if (!forceSupersede
                    && queuedBubbleRequest is { } queuedExisting
                    && IsEquivalentBubbleRequest(in queuedExisting, in request))
                {
                    return;
                }

                queuedBubbleRequest = request;
                bool shouldSupersede = forceSupersede
                    || activeBubbleRequest is not { } active
                    || !ReferenceEquals(active.TargetIndex, request.TargetIndex)
                    || !ReferenceEquals(active.Snapshot, request.Snapshot)
                    || active.IncludeInactive != request.IncludeInactive
                    || active.LayerMask != request.LayerMask
                    || request.BubbleRadius > active.BubbleRadius * 1.25f;

                if (!shouldSupersede && activeBubbleRequest is { } activeCenterCheck)
                {
                    float supersedeTol = MathF.Max(8f, MathF.Min(activeCenterCheck.BubbleRadius, request.BubbleRadius) * 0.35f);
                    if (Vector3.DistanceSquared(activeCenterCheck.TargetCenter, request.TargetCenter) > supersedeTol * supersedeTol)
                    {
                        shouldSupersede = true;
                    }
                }

                if (shouldSupersede)
                {
                    ctsToCancel = visualBubbleBuildCts;
                }
            }
            else
            {
                if (!forceSupersede
                    && bubbleState == WalkCollisionResidencyState.Failed
                    && Stopwatch.GetTimestamp() < nextBubbleRetryTimestamp)
                {
                    return;
                }

                LaunchBubbleBuildLocked(request);
            }
        }

        SafeCancel(ctsToCancel);
    }

    private void LaunchBubbleBuildLocked(BubbleBuildRequest request)
    {
        visualBubbleBuildInFlight = true;
        activeBubbleRequest = request;
        bubbleState = WalkCollisionResidencyState.Loading;
        lastBubbleError = null;
        int buildGen = ++visualBubbleBuildGeneration;
        var cts = new CancellationTokenSource();
        visualBubbleBuildCts = cts;

        var task = Task.Run(() =>
        {
            PreparedVisualMeshProximityBubble? prepared = null;
            string? failureMessage = null;
            long startTs = Stopwatch.GetTimestamp();
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                using var resolveScope = request.OpenScope(cts.Token);
                prepared = request.TargetIndex.PrepareVisualMeshProximityBubble(
                    request.Snapshot,
                    request.TargetCenter,
                    request.BubbleRadius,
                    request.OccMap,
                    resolveMesh: resolveScope.ResolveMesh,
                    includeInactive: request.IncludeInactive,
                    layerMask: request.LayerMask,
                    resolveTerrainData: resolveScope.ResolveTerrainData,
                    cancellationToken: cts.Token,
                    envelopeBoundsMin: request.EnvelopeBoundsMin,
                    envelopeBoundsMax: request.EnvelopeBoundsMax,
                    lookAheadVelocity: request.LookAheadVelocity,
                    lookAheadSeconds: request.LookAheadSeconds,
                    cullingAccelerator: request.CullingAccelerator,
                    liveTransformOverrides: request.LiveTransformOverrides,
                    resolveTerrainDataWithPath: resolveScope.ResolveTerrainDataWithPath);
            }
            catch (OperationCanceledException)
            {
                prepared?.Dispose();
                prepared = null;
            }
            catch (Exception ex)
            {
                failureMessage = ex.Message;
                Logger.Warning($"Walk visual-mesh bubble build failed at {request.TargetCenter} for scene '{request.Snapshot.SceneTitle}': {ex.Message}");
                prepared?.Dispose();
                prepared = null;
            }
            finally
            {
                PreparedVisualMeshProximityBubble? toDispose = null;
                bool shouldNotifyUi = false;
                bool wasCanceled = cts.IsCancellationRequested;
                if (prepared != null && !wasCanceled && failureMessage == null)
                {
                    RecordBubbleLoadDuration(startTs);
                }

                bool isStaleRelativeToLiveFeet = false;
                if (prepared != null && !wasCanceled && request.GetLiveFeetPosition != null && request.StaleDistanceTolerance > 0f)
                {
                    var liveFeet = request.GetLiveFeetPosition();
                    float dx = liveFeet.X - prepared.Center.X;
                    float dz = liveFeet.Z - prepared.Center.Z;
                    float horizDistSq = dx * dx + dz * dz;
                    float tol = MathF.Max(8f, request.StaleDistanceTolerance);
                    if (horizDistSq > tol * tol)
                    {
                        isStaleRelativeToLiveFeet = true;
                    }
                }

                lock (visualBubbleAsyncLock)
                {
                    if (ReferenceEquals(visualBubbleBuildCts, cts))
                    {
                        visualBubbleBuildCts = null;
                        visualBubbleBuildInFlight = false;
                        activeBubbleRequest = null;
                    }

                    bool hasIncompatibleQueued = queuedBubbleRequest is { } qCheck
                        && (!ReferenceEquals(qCheck.TargetIndex, request.TargetIndex)
                            || !ReferenceEquals(qCheck.Snapshot, request.Snapshot)
                            || qCheck.IncludeInactive != request.IncludeInactive
                            || qCheck.LayerMask != request.LayerMask);

                    bool failedThisRun = false;
                    if (prepared != null
                        && buildGen == visualBubbleBuildGeneration
                        && !wasCanceled
                        && !isStaleRelativeToLiveFeet
                        && !hasIncompatibleQueued)
                    {
                        int failedTerrains = prepared.FailedTerrainCount;
                        toDispose = pendingPreparedVisualBubble;
                        pendingPreparedVisualBubble = prepared;
                        pendingPreparedVisualBubbleTargetIndex = request.TargetIndex;
                        pendingVisualBubbleInvalidatesGround = request.InvalidatesGround;
                        hasPendingPreparedVisualBubble = true;
                        if (failedTerrains > 0)
                        {
                            bubbleFailureCount++;
                            lastBubbleError = $"{failedTerrains} terrain tile(s) failed to decode";
                            bubbleState = WalkCollisionResidencyState.Failed;
                            nextBubbleRetryTimestamp = ComputeNextRetryTimestamp(bubbleFailureCount);
                            failedThisRun = true;
                        }
                        else
                        {
                            bubbleState = WalkCollisionResidencyState.Resident;
                            lastBubbleError = null;
                            bubbleFailureCount = 0;
                            nextBubbleRetryTimestamp = 0;
                        }
                        prepared = null;
                        shouldNotifyUi = true;
                    }
                    else if (failureMessage != null && buildGen == visualBubbleBuildGeneration && !wasCanceled)
                    {
                        bubbleFailureCount++;
                        lastBubbleError = failureMessage;
                        bubbleState = WalkCollisionResidencyState.Failed;
                        nextBubbleRetryTimestamp = ComputeNextRetryTimestamp(bubbleFailureCount);
                        failedThisRun = true;
                        shouldNotifyUi = true;
                    }
                    else
                    {
                        toDispose = prepared;
                        prepared = null;
                        if (buildGen == visualBubbleBuildGeneration
                            && bubbleState == WalkCollisionResidencyState.Loading
                            && !hasPendingPreparedVisualBubble)
                        {
                            bubbleState = WalkCollisionResidencyState.Unloaded;
                        }
                    }

                    if (!visualBubbleBuildInFlight && queuedBubbleRequest is { } next && Volatile.Read(ref _disposed) == 0)
                    {
                        queuedBubbleRequest = null;
                        // Respect exponential retry backoff when the queued request targets the same failed bubble.
                        if (!(failedThisRun && IsEquivalentBubbleRequest(in next, in request)))
                        {
                            LaunchBubbleBuildLocked(next);
                        }
                    }
                }

                toDispose?.Dispose();
                cts.Dispose();
                if (shouldNotifyUi)
                {
                    request.OnReady();
                }
            }
        });
        TrackTask(task);
    }
}
