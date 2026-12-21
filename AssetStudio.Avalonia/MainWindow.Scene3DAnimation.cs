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

    private Scene3DAnimationPlayback? _scene3DAnimationPlayback =>
        _scene3DCoordinator?.State.AnimationPlayback;

    private FrameTimelineClock _scene3DAnimationClock =>
        Scene3D.State.AnimationClock;

    private void InitializeScene3DAnimationHooks()
    {
        var scene = ViewModel.Scene3DPreview;
        scene.AnimateRequested += item => _ = Scene3D.PrepareAnimationAsync(item);
        scene.AnimationChoiceSelected += choice => _ = Scene3D.PlayAnimationChoiceAsync(choice);
        scene.AnimationPauseToggled += () => Scene3D.ToggleAnimationPause();
        scene.AnimationSeekRequested += seconds => ApplyScene3DAnimationTime(Scene3D.State.AnimationClock.SeekTime(seconds));
        scene.AnimationStepRequested += direction => Scene3D.StepAnimation(direction);
        scene.AnimationSpeedChanged += speed => Scene3D.State.AnimationClock.SetPlaybackSpeed(speed);
        scene.AnimationLoopChanged += looping => Scene3D.OnAnimationLoopChanged(looping);
        scene.StopAnimationRequested += () => StopScene3DAnimation();

        Scene3DAnimationScrubber.AddHandler(
            Thumb.DragStartedEvent,
            (_, _) => Scene3D.OnAnimationScrubStarted(),
            handledEventsToo: true);
        Scene3DAnimationScrubber.AddHandler(
            Thumb.DragCompletedEvent,
            (_, _) => Scene3D.OnAnimationScrubCompleted(),
            handledEventsToo: true);
    }

    private DispatcherTimer CreateScene3DAnimationTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Scene3DCoordinator.AnimationFrameIntervalMs) };
        timer.Tick += (_, _) => ApplyScene3DAnimationTime(Scene3D.State.AnimationClock.Advance());
        return timer;
    }

    private void ApplyScene3DAnimationTime(FrameTimelineSnapshot timeline, bool render = true) =>
        Scene3D.ApplyAnimationTime(timeline, render);

    private void StopScene3DAnimation(bool keepChoices = false) =>
        _scene3DCoordinator?.StopAnimation(keepChoices);
}
