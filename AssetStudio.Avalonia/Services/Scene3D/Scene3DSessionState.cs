#nullable enable
using System;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal sealed class Scene3DSessionState : IDisposable
{
    private int _disposed;

    public SceneAnimationState Animation { get; } = new();
    public SceneStreamState Streams { get; } = new();

    public CancellationTokenSource? ReplacePreviewCts(CancellationTokenSource? next) => Streams.ReplacePreviewCts(next);

    public AssetItem? InspectOverrideTarget { get; set; }

    public Scene3DSessionEditStore SessionEdits { get; } = new();
    public bool SuppressSessionCommit { get; set; }
    public bool LeavePromptActive { get; set; }
    public Scene3DTransformSessionEdit? DockedTransformSessionEdit { get; set; }
    public Scene3DMaterialSessionEdit? DockedMaterialSessionEdit { get; set; }
    public int TransformEditRequestVersion { get; set; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Streams.CancelPendingPreview();
        Animation.Dispose();
        InspectOverrideTarget = null;
        DockedTransformSessionEdit = null;
        DockedMaterialSessionEdit = null;
        SessionEdits.Clear();
    }
}
