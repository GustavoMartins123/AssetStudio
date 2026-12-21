#nullable enable
using System;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal sealed class Scene3DSessionState : IDisposable
{
    private int _disposed;

    public CancellationTokenSource? PreviewCts;
    public CancellationTokenSource? GlMeshFallbackSyncCts;
    public CancellationTokenSource? GlTextureFallbackSyncCts;
    public int ActiveStreamCount;
    public int ActiveMeshStreamCount;

    public bool IsAssetStreamingActive => Volatile.Read(ref ActiveStreamCount) > 0;
    public bool IsMeshStreamingActive => Volatile.Read(ref ActiveMeshStreamCount) > 0;

    public AssetItem? InspectOverrideTarget { get; set; }

    public Scene3DSessionEditStore SessionEdits { get; } = new();
    public bool SuppressSessionCommit { get; set; }
    public bool LeavePromptActive { get; set; }
    public Scene3DTransformSessionEdit? DockedTransformSessionEdit { get; set; }
    public Scene3DMaterialSessionEdit? DockedMaterialSessionEdit { get; set; }
    public int TransformEditRequestVersion { get; set; }

    public Scene3DAnimationClipSet? AnimationClipSet { get; set; }
    public Scene3DAnimationRig? AnimationRig { get; set; }
    public Scene3DAnimationPlayback? AnimationPlayback { get; set; }
    public FrameTimelineClock AnimationClock { get; } = new();
    public float? AnimationPendingTime { get; set; }
    public bool AnimationEvaluating { get; set; }
    public bool AnimationResumeAfterScrub { get; set; }
    public int AnimationGeneration { get; set; }

    public CancellationTokenSource? ReplacePreviewCts(CancellationTokenSource? next)
    {
        var previous = Interlocked.Exchange(ref PreviewCts, next);
        DisposeCtsSafe(previous);
        return next;
    }

    public CancellationTokenSource? ReplaceGlMeshFallbackSyncCts(CancellationTokenSource? next)
    {
        var previous = Interlocked.Exchange(ref GlMeshFallbackSyncCts, next);
        DisposeCtsSafe(previous);
        return next;
    }

    public CancellationTokenSource? ReplaceGlTextureFallbackSyncCts(CancellationTokenSource? next)
    {
        var previous = Interlocked.Exchange(ref GlTextureFallbackSyncCts, next);
        DisposeCtsSafe(previous);
        return next;
    }

    public void CancelPendingPreview()
    {
        ReplacePreviewCts(null);
        ReplaceGlMeshFallbackSyncCts(null);
        ReplaceGlTextureFallbackSyncCts(null);
    }

    public void ReleasePreviewCtsIfCurrent(CancellationTokenSource ownedCts)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref PreviewCts, null, ownedCts), ownedCts))
        {
            ownedCts.Dispose();
        }
    }

    public void ReleaseGlMeshFallbackSyncCtsIfCurrent(CancellationTokenSource ownedCts)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref GlMeshFallbackSyncCts, null, ownedCts), ownedCts))
        {
            ownedCts.Dispose();
        }
    }

    public void ReleaseGlTextureFallbackSyncCtsIfCurrent(CancellationTokenSource ownedCts)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref GlTextureFallbackSyncCts, null, ownedCts), ownedCts))
        {
            ownedCts.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelPendingPreview();
        AnimationGeneration++;
        AnimationClock.Stop();
        AnimationPendingTime = null;
        AnimationResumeAfterScrub = false;
        AnimationPlayback = null;
        AnimationClipSet = null;
        AnimationRig = null;
        InspectOverrideTarget = null;
        DockedTransformSessionEdit = null;
        DockedMaterialSessionEdit = null;
        SessionEdits.Clear();
    }

    private static void DisposeCtsSafe(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }
}
