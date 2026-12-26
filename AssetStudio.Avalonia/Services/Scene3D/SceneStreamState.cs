#nullable enable
using System;
using System.Threading;
using AssetStudio;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal sealed class SceneStreamState
{
    // A cancelled worker can still be unwinding while the new scene completes.
    // Its finally block must only change its own generation's counters.
    internal sealed class Activity(long generation, CancellationTokenSource? source)
    {
        internal readonly long Generation = generation;
        internal CancellationTokenSource? Source = source;
        internal int Assets;
        internal int Meshes;
    }

    private Activity _current = new(0, null);
    private volatile bool _isSuspendedForHiddenTab;
    private Func<Scene3DPreviewSnapshot, Scene3DUniqueMesh, GpuResidencySignals>? _meshResidencySignalSelector;
    private Func<Scene3DPreviewSnapshot, Scene3DTextureRef, GpuResidencySignals>? _textureResidencySignalSelector;
    private Func<CancellationToken, CancellationTokenSource>? _linkedBatchCtsFactory;
    private Func<long>? _priorityEpochProvider;
    private Func<Scene3DPreviewSnapshot, Scene3DTextureRef, bool>? _shouldUpgradeTextureToFullRes;
    internal Activity Current => Volatile.Read(ref _current);
    public long Generation => Current.Generation;
    public bool HasStreamingPriority => Volatile.Read(ref _meshResidencySignalSelector) != null;
    public long PriorityEpoch => Volatile.Read(ref _priorityEpochProvider)?.Invoke() ?? 0L;

    public void BindStreamingPriority(SceneStreamingPriorityController? controller)
    {
        if (controller == null)
        {
            ClearStreamingPriority();
            return;
        }

        Volatile.Write(ref _meshResidencySignalSelector, controller.BuildMeshResidencySignals);
        Volatile.Write(ref _textureResidencySignalSelector, controller.BuildTextureResidencySignals);
        Volatile.Write(ref _linkedBatchCtsFactory, controller.CreateLinkedBatchCts);
        Volatile.Write(ref _priorityEpochProvider, () => controller.PriorityEpoch);
        Volatile.Write(ref _shouldUpgradeTextureToFullRes, (snap, tex) =>
        {
            var key = controller.EvaluateTexturePriority(snap, tex);
            return key.IsWalkProtected || key.IsVisibleInFrustum || key.IsSelected || key.IsNearOrLookAhead || key.IsActiveRegionResource;
        });
    }

    public void ClearStreamingPriority()
    {
        Volatile.Write(ref _meshResidencySignalSelector, null);
        Volatile.Write(ref _textureResidencySignalSelector, null);
        Volatile.Write(ref _linkedBatchCtsFactory, null);
        Volatile.Write(ref _priorityEpochProvider, null);
        Volatile.Write(ref _shouldUpgradeTextureToFullRes, null);
    }

    public Func<Scene3DUniqueMesh, GpuResidencySignals>? CreateMeshResidencySelector(Scene3DPreviewSnapshot snapshot)
    {
        var selector = Volatile.Read(ref _meshResidencySignalSelector);
        return selector != null ? mesh => selector(snapshot, mesh) : null;
    }

    public Func<Scene3DTextureRef, GpuResidencySignals>? CreateTextureResidencySelector(Scene3DPreviewSnapshot snapshot)
    {
        var selector = Volatile.Read(ref _textureResidencySignalSelector);
        return selector != null ? tex => selector(snapshot, tex) : null;
    }

    public Func<Scene3DTextureRef, bool>? CreateFullResTextureUpgradeFilter(Scene3DPreviewSnapshot snapshot)
    {
        var filter = Volatile.Read(ref _shouldUpgradeTextureToFullRes);
        return filter != null ? tex => filter(snapshot, tex) : null;
    }

    public CancellationTokenSource CreateLinkedBatchCts(CancellationToken sessionToken)
    {
        var factory = Volatile.Read(ref _linkedBatchCtsFactory);
        return factory != null
            ? factory(sessionToken)
            : CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
    }
    public bool IsAssetStreamingActive => Volatile.Read(ref Current.Assets) > 0;
    public bool IsMeshStreamingActive => Volatile.Read(ref Current.Meshes) > 0;
    public bool IsSuspendedForHiddenTab
    {
        get => _isSuspendedForHiddenTab;
        set => _isSuspendedForHiddenTab = value;
    }
    public bool IsAnyStreamingActive =>
        IsAssetStreamingActive
        || IsMeshStreamingActive
        || MeshSync.IsActive
        || TextureSync.IsActive;

    public bool IsCurrent(long generation, CancellationToken token) =>
        generation == Generation && !token.IsCancellationRequested && !_isSuspendedForHiddenTab;

    internal GlSyncSlot MeshSync { get; } = new();
    internal GlSyncSlot TextureSync { get; } = new();

    public CancellationTokenSource? ReplacePreviewCts(CancellationTokenSource? next)
    {
        Activity previous;
        do
        {
            previous = Current;
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref _current,
            new Activity(previous.Generation + 1, next), previous), previous));

        var old = Interlocked.Exchange(ref previous.Source, null);
        if (old != null)
        {
            try { old.Cancel(); }
            catch (ObjectDisposedException) { }
            finally { old.Dispose(); }
        }
        return next;
    }

    public void CancelPendingPreview()
    {
        ReplacePreviewCts(null);
        MeshSync.Cancel();
        TextureSync.Cancel();
    }

    public void ReleasePreviewCtsIfCurrent(CancellationTokenSource ownedCts)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref Current.Source, null, ownedCts), ownedCts))
            ownedCts.Dispose();
    }

    // Cancel must return the viewport's in-flight flag before the old scene can
    // resume, even if the thread pool never started the job. Only the slot owner
    // may signal completion, including when reloading the same snapshot.
    internal sealed class GlSyncSlot
    {
        internal sealed class Request
        {
            private readonly CancellationTokenSource _cts = new();
            private readonly Action<bool> _notify;
            private int _refs = 1;
            private int _finished;
            internal Scene3DPreviewSnapshot Snapshot { get; }
            internal CancellationToken Token { get; }

            internal Request(Scene3DPreviewSnapshot snapshot, Action<bool> notify)
            {
                Snapshot = snapshot;
                Token = _cts.Token;
                _notify = notify;
            }

            internal bool TryAddWorkerRef()
            {
                while (true)
                {
                    int current = Volatile.Read(ref _refs);
                    if (current <= 0)
                    {
                        return false;
                    }
                    if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current)
                    {
                        return true;
                    }
                }
            }

            internal void ReleaseWorkerRef()
            {
                if (Interlocked.Decrement(ref _refs) == 0)
                {
                    _cts.Dispose();
                }
            }

            internal void Finish(bool completed, bool superseded = false)
            {
                if (Interlocked.Exchange(ref _finished, 1) != 0)
                {
                    return;
                }
                try
                {
                    if (!completed)
                    {
                        try { _cts.Cancel(); }
                        catch (ObjectDisposedException) { }
                    }
                }
                finally
                {
                    if (!superseded) _notify(completed);
                    ReleaseWorkerRef();
                }
            }
        }

        private Request? _pending;
        internal bool IsActive => Volatile.Read(ref _pending) != null;

        internal Request Begin(Scene3DPreviewSnapshot snapshot, Action<bool> notify)
        {
            var next = new Request(snapshot, notify);
            var previous = Interlocked.Exchange(ref _pending, next);
            previous?.Finish(false, ReferenceEquals(previous.Snapshot, snapshot));
            return next;
        }

        internal void Complete(Request owner, bool success)
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _pending, null, owner), owner))
                owner.Finish(success);
        }

        internal void Cancel() => Interlocked.Exchange(ref _pending, null)?.Finish(false);
    }
}
