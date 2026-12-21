#nullable enable
using AssetStudio.Avalonia.Services.Preview;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private void HideAnimationPlayback() => ApplyAnimationProgressBarState(_animatorAnimationPreviewCoordinator.HideAnimationPlayback(MeshPreview));
    private void ShowAnimationPlayback(int totalFrames) => ApplyAnimationProgressBarState(_animatorAnimationPreviewCoordinator.ShowAnimationPlayback(MeshPreview, totalFrames, GLPreviewControl?.AnimFps ?? 0f));
    private void SetAnimationPlaybackPaused(bool paused) => MeshPreview.IsPlaying = !paused;

    private void UpdateAnimationPlaybackFrame(int currentFrame, int totalFrames, double? exactTimeSeconds = null) =>
        ApplyAnimationProgressBarState(_animatorAnimationPreviewCoordinator.UpdateAnimationPlaybackFrame(
            MeshPreview, PreviewSession, currentFrame, totalFrames, exactTimeSeconds,
            GLPreviewControl?.IsMaterialShaderPreview == true, GLPreviewControl?.AnimTotalFrames ?? 0, GLPreviewControl?.AnimFps ?? 0f));

    private void ApplyAnimationProgressBarState(AnimationProgressBarState state)
    {
        if (AnimationProgressBar == null || !state.ShouldSync) return;
        _animatorAnimationPreviewCoordinator.IsUpdatingAnimationProgress = true;
        try { AnimationProgressBar.Maximum = state.Maximum; AnimationProgressBar.IsEnabled = state.IsEnabled; AnimationProgressBar.Value = state.Value; }
        finally { _animatorAnimationPreviewCoordinator.IsUpdatingAnimationProgress = false; }
    }

    private void SyncAnimationProgressBar(int currentFrame, int totalFrames) => ApplyAnimationProgressBarState(_animatorAnimationPreviewCoordinator.ComputeProgressBarState(currentFrame, totalFrames));
    private void AnimationProgressBar_DragStarted(object? sender, global::Avalonia.Input.VectorEventArgs e) => _animatorAnimationPreviewCoordinator.BeginAnimationDrag();

    private void AnimationProgressBar_DragCompleted(object? sender, global::Avalonia.Input.VectorEventArgs e)
    {
        var targetFrame = _animatorAnimationPreviewCoordinator.CompleteAnimationDrag(AnimationProgressBar?.Value ?? 0, AnimationProgressBar != null && MeshPreview.IsAnimationLoaded);
        if (targetFrame.HasValue) SeekActiveAnimationFrame(targetFrame.Value);
    }

    private void AnimationProgressBar_ValueChanged(object? sender, global::Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (AnimationProgressBar == null) return;
        var targetFrame = _animatorAnimationPreviewCoordinator.EvaluateProgressBarValueChanged(AnimationProgressBar.Value, MeshPreview);
        if (targetFrame.HasValue) SeekActiveAnimationFrame(targetFrame.Value);
    }

    private void SeekActiveAnimationFrame(int frame) =>
        _animatorAnimationPreviewCoordinator.SeekActiveAnimationFrame(
            frame, t => Render2DAnimationFrame(t, forceUpdate: true), SyncAnimationProgressBar,
            GLPreviewControl?.IsVisible == true, GLPreviewControl?.AnimTotalFrames ?? 0, f => GLPreviewControl?.SeekAnimationFrame(f));

    private void ExecuteToggleAnimationPlayPause() =>
        _animatorAnimationPreviewCoordinator.ExecuteToggleAnimationPlayPause(
            MeshPreview, () => _2dAnimTimer?.Start(), () => _2dAnimTimer?.Stop(), t => Render2DAnimationFrame(t, forceUpdate: true),
            GLPreviewControl?.IsVisible == true, GLPreviewControl?.IsPlaying == true, () => GLPreviewControl?.PauseAnimation(), () => GLPreviewControl?.PlayAnimation());

    private void ExecuteStopAnimation() =>
        _animatorAnimationPreviewCoordinator.ExecuteStopAnimation(
            MeshPreview, () => _2dAnimTimer?.Stop(), t => Render2DAnimationFrame(t, forceUpdate: true), SyncAnimationProgressBar,
            GLPreviewControl?.IsVisible == true, GLPreviewControl?.AnimTotalFrames ?? 0, () => GLPreviewControl?.PauseAnimation(), f => GLPreviewControl?.SeekAnimationFrame(f));

    private void ExecuteRestartAnimation() =>
        _animatorAnimationPreviewCoordinator.ExecuteRestartAnimation(
            MeshPreview, () => _2dAnimTimer?.Start(), t => Render2DAnimationFrame(t, forceUpdate: true), SyncAnimationProgressBar,
            GLPreviewControl?.IsVisible == true, GLPreviewControl?.AnimTotalFrames ?? 0, () => GLPreviewControl?.RestartAnimation());

    private void ExecuteStepAnimationFrame(int delta) =>
        _animatorAnimationPreviewCoordinator.ExecuteStepAnimationFrame(
            delta, MeshPreview, () => _2dAnimTimer?.Stop(), t => Render2DAnimationFrame(t, forceUpdate: true), SyncAnimationProgressBar,
            GLPreviewControl?.IsVisible == true, GLPreviewControl?.AnimTotalFrames ?? 0, d => GLPreviewControl?.StepAnimationFrame(d), () => GLPreviewControl?.AnimCurrentFrame ?? 0);

    private void SyncActiveAnimationLoopAndSpeed() =>
        _animatorAnimationPreviewCoordinator.SyncActiveAnimationLoopAndSpeed(
            MeshPreview, GLPreviewControl != null ? (loop, speed) => { GLPreviewControl.IsAnimationLooping = loop; GLPreviewControl.AnimationPlaybackSpeed = speed; } : null);
}
