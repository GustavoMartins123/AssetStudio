#nullable enable
using System;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal sealed class SceneAnimationState : IDisposable
{
    public Scene3DAnimationClipSet? AnimationClipSet { get; set; }
    public Scene3DAnimationRig? AnimationRig { get; set; }
    public Scene3DAnimationPlayback? AnimationPlayback { get; set; }
    public FrameTimelineClock AnimationClock { get; } = new();
    public float? AnimationPendingTime { get; set; }
    public bool AnimationEvaluating { get; set; }
    public bool AnimationResumeAfterScrub { get; set; }
    public int AnimationGeneration { get; set; }

    public void Dispose()
    {
        AnimationGeneration++;
        AnimationClock.Stop();
        AnimationPendingTime = null;
        AnimationResumeAfterScrub = false;
        AnimationPlayback = null;
        AnimationClipSet = null;
        AnimationRig = null;
    }
}
