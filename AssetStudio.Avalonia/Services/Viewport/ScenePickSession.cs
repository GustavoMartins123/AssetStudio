#nullable enable
using System;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Viewport;

/// <summary>One outstanding pick per viewport. The lease, rather than the snapshot alone,
/// distinguishes two clicks on the same scene after a tab, camera or backend transition.</summary>
internal sealed class ScenePickSession
{
    private CancellationTokenSource? _current;

    internal readonly record struct Lease(CancellationTokenSource Source, CancellationToken Token);

    internal Lease Begin()
    {
        Cancel();
        var next = new CancellationTokenSource();
        var lease = new Lease(next, next.Token);
        Volatile.Write(ref _current, next);
        return lease;
    }

    internal bool Complete(Lease lease)
    {
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _current, null, lease.Source), lease.Source)) return false;
        lease.Source.Dispose();
        return true;
    }

    internal void Cancel()
    {
        if (Volatile.Read(ref _current) == null) return;
        var previous = Interlocked.Exchange(ref _current, null);
        if (previous == null) return;
        try { previous.Cancel(); }
        finally { previous.Dispose(); }
    }

    internal static uint[]? CaptureLodMasks(Scene3DPreviewSnapshot snapshot,
        in System.Numerics.Matrix4x4 projection, System.Numerics.Vector3 eye, bool enableLod)
    {
        var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);
        if (!accelerator.HasLodGroups) return null;
        // Picking outlives the draw pass, so this array must not share either render scratch set.
        var masks = new uint[accelerator.LodGroupCount];
        SceneVisibilityScratch.EvaluateSceneActiveLodMasks(accelerator, in projection, eye, enableLod, ref masks);
        return masks;
    }
}
