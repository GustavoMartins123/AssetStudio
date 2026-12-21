#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Viewport;

/// <summary>Single-flight CPU jobs. Each producer owns its cancellation source and its
/// prepared data until publication. The UI either takes ownership or cancels the generation.
/// No dispatcher, UI state, or OpenGL work is involved in these jobs.</summary>
internal sealed class WalkCollisionJobs
{
    private readonly object colliderIndexAsyncLock = new();
    private System.Threading.CancellationTokenSource? colliderIndexBuildCts;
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
    private readonly object visualBubbleAsyncLock = new();
    private System.Threading.CancellationTokenSource? visualBubbleBuildCts;
    private PreparedVisualMeshProximityBubble? pendingPreparedVisualBubble;
    private Scene3DColliderIndex? pendingPreparedVisualBubbleTargetIndex;
    private int visualBubbleBuildGeneration;
    private volatile bool visualBubbleBuildInFlight;
    private volatile bool hasPendingPreparedVisualBubble;
    private bool pendingVisualBubbleInvalidatesGround;

    internal bool IndexPending
    {
        get { lock (colliderIndexAsyncLock) return colliderIndexBuildInFlight || hasPendingPreparedColliderIndex; }
    }
    internal bool BubblePending
    {
        get { lock (visualBubbleAsyncLock) return visualBubbleBuildInFlight || hasPendingPreparedVisualBubble; }
    }
    internal bool HasIndex => hasPendingPreparedColliderIndex;
    internal bool HasBubble => hasPendingPreparedVisualBubble;
    internal bool IsBuildingIndex
    {
        get { lock (colliderIndexAsyncLock) return colliderIndexBuildInFlight; }
    }
    internal bool IsBuildingBubble => visualBubbleBuildInFlight;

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
        }
        return prepared;
    }

    internal void CancelIndex()
    {
        System.Threading.CancellationTokenSource? ctsToCancel;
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
        }

        if (ctsToCancel != null)
        {
            try { ctsToCancel.Cancel(); } catch { }
        }
        stalePrepared?.Dispose();
    }
    internal void CancelBubble()
    {
        System.Threading.CancellationTokenSource? ctsToCancel;
        PreparedVisualMeshProximityBubble? stalePrepared;
        lock (visualBubbleAsyncLock)
        {
            visualBubbleBuildGeneration++;
            ctsToCancel = visualBubbleBuildCts;
            visualBubbleBuildCts = null;
            visualBubbleBuildInFlight = false;
            stalePrepared = pendingPreparedVisualBubble;
            pendingPreparedVisualBubble = null;
            pendingPreparedVisualBubbleTargetIndex = null;
            hasPendingPreparedVisualBubble = false;
            pendingVisualBubbleInvalidatesGround = false;
        }

        if (ctsToCancel != null)
        {
            try { ctsToCancel.Cancel(); } catch { }
        }
        stalePrepared?.Dispose();
    }
    internal void StartIndex(
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? occMap,
        Func<System.Threading.CancellationToken, MeshPreviewControl.Scene3DLazyResolveScope> openScope,
        Action onReady,
        Scene3DPreviewSnapshot snapshot,
        bool wantFullFallback,
        bool skipNativeColliders,
        bool wantInitialVisualBubble,
        System.Numerics.Vector3 initialBubbleCenter,
        bool includeInactive,
        uint layerMask)
    {
        System.Threading.CancellationTokenSource cts;
        int buildGen;
        lock (colliderIndexAsyncLock)
        {
            if (colliderIndexBuildInFlight
                && ReferenceEquals(colliderIndexBuildSnapshot, snapshot)
                && colliderIndexBuildWantFullFallback == wantFullFallback
                && colliderIndexBuildSkipNativeColliders == skipNativeColliders)
            {
                return;
            }
        }

        CancelIndex();
        lock (colliderIndexAsyncLock)
        {
            colliderIndexBuildInFlight = true;
            colliderIndexBuildSnapshot = snapshot;
            colliderIndexBuildWantFullFallback = wantFullFallback;
            colliderIndexBuildSkipNativeColliders = skipNativeColliders;
            buildGen = ++colliderIndexBuildGeneration;
            cts = new System.Threading.CancellationTokenSource();
            colliderIndexBuildCts = cts;
        }
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            Scene3DColliderIndex? built = null;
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
                    resolveMesh: resolveScope.ResolveMesh);

                cts.Token.ThrowIfCancellationRequested();

                if (wantInitialVisualBubble)
                {
                    var preparedBubble = built.PrepareVisualMeshProximityBubble(
                        snapshot,
                        initialBubbleCenter,
                        Scene3DColliderIndex.DefaultVisualMeshBubbleRadius,
                        occMap,
                        resolveMesh: resolveScope.ResolveMesh,
                        includeInactive: includeInactive,
                        layerMask: layerMask,
                        resolveTerrainData: resolveScope.ResolveTerrainData,
                        cancellationToken: cts.Token);
                    if (preparedBubble != null)
                    {
                        if (!built.ApplyPreparedVisualMeshProximityBubble(preparedBubble))
                        {
                            preparedBubble.Dispose();
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                built?.Dispose();
                built = null;
            }
            catch
            {
                built?.Dispose();
                built = null;
            }
            finally
            {
                Scene3DColliderIndex? toDispose = null;
                bool shouldNotifyUi = false;
                lock (colliderIndexAsyncLock)
                {
                    if (ReferenceEquals(colliderIndexBuildCts, cts))
                    {
                        colliderIndexBuildCts = null;
                        colliderIndexBuildInFlight = false;
                        colliderIndexBuildSnapshot = null;
                    }

                    if (built != null && buildGen == colliderIndexBuildGeneration && !cts.IsCancellationRequested)
                    {
                        toDispose = pendingPreparedColliderIndex;
                        pendingPreparedColliderIndex = built;
                        pendingPreparedColliderIndexSnapshot = snapshot;
                        pendingPreparedColliderIndexUsedVisualFallback = wantFullFallback;
                        pendingPreparedColliderIndexSkippedNativeColliders = skipNativeColliders;
                        hasPendingPreparedColliderIndex = true;
                        built = null;
                        shouldNotifyUi = true;
                    }
                    else
                    {
                        toDispose = built;
                        built = null;
                    }
                }

                toDispose?.Dispose();
                cts.Dispose();
                if (shouldNotifyUi) onReady();
            }
        });
    }

    internal void StartBubble(
        IReadOnlyDictionary<int, Scene3DOccluderMesh>? occMap,
        Func<System.Threading.CancellationToken, MeshPreviewControl.Scene3DLazyResolveScope> openScope,
        Action onReady,
        Scene3DColliderIndex targetIndex,
        Scene3DPreviewSnapshot snapshot,
        System.Numerics.Vector3 targetCenter,
        bool includeInactive,
        uint layerMask,
        bool invalidatesGround)
    {
        System.Threading.CancellationTokenSource cts;
        int buildGen;
        lock (visualBubbleAsyncLock)
        {
            if (visualBubbleBuildInFlight)
            {
                return;
            }
            visualBubbleBuildInFlight = true;
            buildGen = ++visualBubbleBuildGeneration;
            cts = new System.Threading.CancellationTokenSource();
            visualBubbleBuildCts = cts;
        }
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            PreparedVisualMeshProximityBubble? prepared = null;
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                using var resolveScope = openScope(cts.Token);
                prepared = targetIndex.PrepareVisualMeshProximityBubble(
                    snapshot,
                    targetCenter,
                    Scene3DColliderIndex.DefaultVisualMeshBubbleRadius,
                    occMap,
                    resolveMesh: resolveScope.ResolveMesh,
                    includeInactive: includeInactive,
                    layerMask: layerMask,
                    resolveTerrainData: resolveScope.ResolveTerrainData,
                    cancellationToken: cts.Token);
            }
            catch (OperationCanceledException)
            {
                prepared?.Dispose();
                prepared = null;
            }
            catch
            {
                prepared?.Dispose();
                prepared = null;
            }
            finally
            {
                PreparedVisualMeshProximityBubble? toDispose = null;
                bool shouldNotifyUi = false;
                lock (visualBubbleAsyncLock)
                {
                    if (ReferenceEquals(visualBubbleBuildCts, cts))
                    {
                        visualBubbleBuildCts = null;
                        visualBubbleBuildInFlight = false;
                    }

                    if (prepared != null && buildGen == visualBubbleBuildGeneration && !cts.IsCancellationRequested)
                    {
                        toDispose = pendingPreparedVisualBubble;
                        pendingPreparedVisualBubble = prepared;
                        pendingPreparedVisualBubbleTargetIndex = targetIndex;
                        pendingVisualBubbleInvalidatesGround = invalidatesGround;
                        hasPendingPreparedVisualBubble = true;
                        prepared = null;
                        shouldNotifyUi = true;
                    }
                    else
                    {
                        toDispose = prepared;
                        prepared = null;
                    }
                }

                toDispose?.Dispose();
                cts.Dispose();
                if (shouldNotifyUi) onReady();
            }
        });
    }
}
