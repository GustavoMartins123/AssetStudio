#nullable enable
using System;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private DispatcherTimer? _scene3DAnimationTimer;
    private bool _scene3DAnimationHooksAttached;

    private Scene3DAnimationPlayback? _scene3DAnimationPlayback =>
        _scene3DCoordinator?.State.Animation.AnimationPlayback;

    private FrameTimelineClock _scene3DAnimationClock =>
        Scene3D.State.Animation.AnimationClock;

    private void InitializeScene3DAnimationHooks()
    {
        if (_scene3DAnimationHooksAttached)
        {
            return;
        }

        _scene3DAnimationHooksAttached = true;
        var scene = ViewModel.Scene3DPreview;
        scene.AnimateRequested += OnScene3DAnimateRequested;
        scene.AnimationChoiceSelected += OnScene3DAnimationChoiceSelected;
        scene.AnimationPauseToggled += OnScene3DAnimationPauseToggled;
        scene.AnimationSeekRequested += OnScene3DAnimationSeekRequested;
        scene.AnimationStepRequested += OnScene3DAnimationStepRequested;
        scene.AnimationSpeedChanged += OnScene3DAnimationSpeedChanged;
        scene.AnimationLoopChanged += OnScene3DAnimationLoopChanged;
        scene.StopAnimationRequested += OnScene3DStopAnimationRequested;

        Scene3DAnimationScrubber.AddHandler(
            Thumb.DragStartedEvent,
            OnScene3DAnimationScrubDragStarted,
            handledEventsToo: true);
        Scene3DAnimationScrubber.AddHandler(
            Thumb.DragCompletedEvent,
            OnScene3DAnimationScrubDragCompleted,
            handledEventsToo: true);
    }

    private void UnwireScene3DAnimationHooks()
    {
        if (_scene3DAnimationHooksAttached)
        {
            _scene3DAnimationHooksAttached = false;
            var scene = ViewModel.Scene3DPreview;
            scene.AnimateRequested -= OnScene3DAnimateRequested;
            scene.AnimationChoiceSelected -= OnScene3DAnimationChoiceSelected;
            scene.AnimationPauseToggled -= OnScene3DAnimationPauseToggled;
            scene.AnimationSeekRequested -= OnScene3DAnimationSeekRequested;
            scene.AnimationStepRequested -= OnScene3DAnimationStepRequested;
            scene.AnimationSpeedChanged -= OnScene3DAnimationSpeedChanged;
            scene.AnimationLoopChanged -= OnScene3DAnimationLoopChanged;
            scene.StopAnimationRequested -= OnScene3DStopAnimationRequested;

            Scene3DAnimationScrubber?.RemoveHandler(Thumb.DragStartedEvent, OnScene3DAnimationScrubDragStarted);
            Scene3DAnimationScrubber?.RemoveHandler(Thumb.DragCompletedEvent, OnScene3DAnimationScrubDragCompleted);
        }

        StopAndDetachScene3DAnimationTimer();
    }

    private void StopAndDetachScene3DAnimationTimer()
    {
        if (_scene3DAnimationTimer != null)
        {
            _scene3DAnimationTimer.Stop();
            _scene3DAnimationTimer.Tick -= OnScene3DAnimationTimerTick;
            _scene3DAnimationTimer = null;
        }
    }

    private void OnScene3DAnimateRequested(Scene3DRenderItem item)
    {
        if (!IsWindowClosingOrClosed && _scene3DCoordinator is { } coordinator)
        {
            TrackWindowInFlightTask(coordinator.Animation.PrepareAnimationAsync(item), "scene3d-prepare-animation");
        }
    }

    private void OnScene3DAnimationChoiceSelected(Scene3DAnimationChoice choice)
    {
        if (!IsWindowClosingOrClosed && _scene3DCoordinator is { } coordinator)
        {
            TrackWindowInFlightTask(coordinator.Animation.PlayAnimationChoiceAsync(choice), "scene3d-play-animation-choice");
        }
    }
    private void OnScene3DAnimationPauseToggled() => Scene3D.Animation.ToggleAnimationPause();
    private void OnScene3DAnimationSeekRequested(double seconds) => ApplyScene3DAnimationTime(Scene3D.State.Animation.AnimationClock.SeekTime(seconds));
    private void OnScene3DAnimationStepRequested(int direction) => Scene3D.Animation.StepAnimation(direction);
    private void OnScene3DAnimationSpeedChanged(double speed) => Scene3D.State.Animation.AnimationClock.SetPlaybackSpeed(speed);
    private void OnScene3DAnimationLoopChanged(bool looping) => Scene3D.Animation.OnAnimationLoopChanged(looping);
    private void OnScene3DStopAnimationRequested() => StopScene3DAnimation();
    private void OnScene3DAnimationScrubDragStarted(object? sender, global::Avalonia.Input.VectorEventArgs e) => Scene3D.Animation.OnAnimationScrubStarted();
    private void OnScene3DAnimationScrubDragCompleted(object? sender, global::Avalonia.Input.VectorEventArgs e) => Scene3D.Animation.OnAnimationScrubCompleted();
    private void OnScene3DAnimationTimerTick(object? sender, EventArgs e)
    {
        if (IsWindowClosingOrClosed
            || _tabSuspensionCoordinator.IsSuspended
            || WindowState == global::Avalonia.Controls.WindowState.Minimized
            || !IsVisible
            || GLPreviewControl is { IsEffectivelyVisible: false })
        {
            _scene3DAnimationTimer?.Stop();
            return;
        }

        ApplyScene3DAnimationTime(Scene3D.State.Animation.AnimationClock.Advance());
    }

    private DispatcherTimer CreateScene3DAnimationTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SceneAnimationController.AnimationFrameIntervalMs) };
        timer.Tick += OnScene3DAnimationTimerTick;
        return timer;
    }

    private void ApplyScene3DAnimationTime(FrameTimelineSnapshot timeline, bool render = true) =>
        Scene3D.Animation.ApplyAnimationTime(timeline, render);

    private void StopScene3DAnimation(bool keepChoices = false) =>
        _scene3DCoordinator?.Animation.StopAnimation(keepChoices);
}
