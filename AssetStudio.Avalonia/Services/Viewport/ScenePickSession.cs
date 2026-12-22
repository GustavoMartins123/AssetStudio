#nullable enable
using System;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Viewport;

/// <summary>One outstanding pick per viewport. The lease, rather than the snapshot alone,
/// distinguishes two clicks on the same scene after a tab, camera or backend transition.</summary>
internal sealed class ScenePickSession : IDisposable
{
    private readonly object _sync = new();
    private CancellationTokenSource? _current;
    private bool _disposed;

    internal readonly record struct Lease(CancellationTokenSource Source, CancellationToken Token);

    internal Lease Begin()
    {
        CancellationTokenSource next;
        CancellationTokenSource? previous;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            next = new CancellationTokenSource();
            previous = _current;
            _current = next;
        }
        SafeCancel(previous);
        return new Lease(next, next.Token);
    }

    internal bool Complete(Lease lease)
    {
        bool wasCurrent;
        lock (_sync)
        {
            wasCurrent = ReferenceEquals(_current, lease.Source);
            if (wasCurrent)
            {
                _current = null;
            }
        }
        lease.Source.Dispose();
        return wasCurrent;
    }

    internal void Cancel()
    {
        CancellationTokenSource? previous;
        lock (_sync)
        {
            previous = _current;
            _current = null;
        }
        SafeCancel(previous);
    }

    public void Dispose()
    {
        CancellationTokenSource? previous;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            previous = _current;
            _current = null;
        }
        SafeCancel(previous);
    }

    private static void SafeCancel(CancellationTokenSource? source)
    {
        if (source == null) return;
        try { source.Cancel(); }
        catch (ObjectDisposedException) { }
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
