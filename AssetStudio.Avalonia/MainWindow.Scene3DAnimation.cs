#nullable enable
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private const int Scene3DAnimationFrameIntervalMs = 33;

    private Scene3DAnimationClipSet? _scene3DAnimationClipSet;
    private Scene3DAnimationRig? _scene3DAnimationRig;
    private Scene3DAnimationPlayback? _scene3DAnimationPlayback;
    private DispatcherTimer? _scene3DAnimationTimer;
    private readonly FrameTimelineClock _scene3DAnimationClock = new();
    private float? _scene3DAnimationPendingTime;
    private bool _scene3DAnimationEvaluating;
    private bool _scene3DAnimationResumeAfterScrub;
    private int _scene3DAnimationGeneration;

    private void InitializeScene3DAnimationHooks()
    {
        var scene = ViewModel.Scene3DPreview;
        scene.AnimateRequested += item => _ = PrepareScene3DAnimationAsync(item);
        scene.AnimationChoiceSelected += choice => _ = PlayScene3DAnimationChoiceAsync(choice);
        scene.AnimationPauseToggled += ToggleScene3DAnimationPause;
        scene.AnimationSeekRequested += seconds => ApplyScene3DAnimationTime(_scene3DAnimationClock.SeekTime(seconds));
        scene.AnimationStepRequested += StepScene3DAnimation;
        scene.AnimationSpeedChanged += speed => _scene3DAnimationClock.SetPlaybackSpeed(speed);
        scene.AnimationLoopChanged += looping =>
        {
            _scene3DAnimationClock.SetLooping(looping);
            if (_scene3DAnimationPlayback is { } playback && _scene3DAnimationClock.CurrentTimeSeconds >= playback.Duration)
            {
                ApplyScene3DAnimationTime(_scene3DAnimationClock.SeekTime(playback.Duration));
            }
        };
        scene.StopAnimationRequested += () => StopScene3DAnimation();
        Scene3DAnimationScrubber.AddHandler(Thumb.DragStartedEvent, (_, _) =>
        {
            _scene3DAnimationResumeAfterScrub = _scene3DAnimationClock.IsPlaying;
            if (_scene3DAnimationResumeAfterScrub)
            {
                _scene3DAnimationClock.Pause();
                _scene3DAnimationTimer?.Stop();
            }
        }, handledEventsToo: true);
        Scene3DAnimationScrubber.AddHandler(Thumb.DragCompletedEvent, (_, _) =>
        {
            if (_scene3DAnimationResumeAfterScrub && !_scene3DAnimationClock.IsCompleted)
            {
                ApplyScene3DAnimationTime(_scene3DAnimationClock.Play());
            }

            _scene3DAnimationResumeAfterScrub = false;
        }, handledEventsToo: true);
    }

    private async Task PrepareScene3DAnimationAsync(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null || item.GameObjectPathId == 0)
        {
            return;
        }

        int generation = ++_scene3DAnimationGeneration;
        var snapshot = ViewModel.Scene3DPreview.CurrentSnapshot;
        StatusStripUpdate($"Looking for animations on '{item.Name}'...");
        var goItem = await ResolveScene3DAssetItemAsync(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
        if (IsWindowClosingOrClosed || generation != _scene3DAnimationGeneration
            || !ReferenceEquals(snapshot, ViewModel.Scene3DPreview.CurrentSnapshot))
        {
            return;
        }

        var go = goItem == null ? null : goItem.Asset as GameObject ?? ResolveAssetForPreview(goItem) as GameObject;
        if (go == null)
        {
            StatusStripUpdate($"Could not load GameObject '{item.Name}' to look for animations.");
            return;
        }

        var clipSet = await Task.Run(() =>
        {
            try
            {
                return Scene3DAnimationClipSet.Find(go, candidate =>
                {
                    EnsureLocalHierarchyObjectsLoadedForFile(candidate.assetsFile);
                    SceneGlbExportService.EnsureGameObjectComponentsLinked(candidate);
                });
            }
            catch (Exception ex)
            {
                Logger.Warning($"Scene 3D animation lookup failed: {ex.Message}");
                return null;
            }
        });
        if (IsWindowClosingOrClosed || generation != _scene3DAnimationGeneration
            || !ReferenceEquals(snapshot, ViewModel.Scene3DPreview.CurrentSnapshot))
        {
            return;
        }

        if (clipSet == null)
        {
            StatusStripUpdate($"'{item.Name}' and its parents have no Animator or Animation clips.");
            return;
        }

        if (!ReferenceEquals(_scene3DAnimationClipSet?.Root, clipSet.Root))
        {
            _scene3DAnimationRig = null;
        }

        _scene3DAnimationClipSet = clipSet;
        var choices = clipSet.Clips
            .Select((clip, index) => new Scene3DAnimationChoice(
                string.IsNullOrWhiteSpace(clip.m_Name) ? $"Clip {index + 1}" : clip.m_Name,
                index))
            .ToList();
        ViewModel.Scene3DPreview.SetAnimationChoices(choices, choices.Count == 1 ? choices[0] : null);
        StatusStripUpdate(choices.Count == 1
            ? $"Playing the only clip of '{clipSet.OwnerName}'."
            : $"'{clipSet.OwnerName}' has {choices.Count} clips. Pick one in the list next to Animate.");
        if (choices.Count == 1)
        {
            await PlayScene3DAnimationChoiceAsync(choices[0]);
        }
    }

    private async Task PlayScene3DAnimationChoiceAsync(Scene3DAnimationChoice choice)
    {
        var clipSet = _scene3DAnimationClipSet;
        var snapshot = ViewModel.Scene3DPreview.CurrentSnapshot;
        if (IsWindowClosingOrClosed || choice == null || clipSet == null || snapshot == null
            || (uint)choice.Index >= (uint)clipSet.Clips.Count)
        {
            return;
        }

        int generation = ++_scene3DAnimationGeneration;
        var clip = clipSet.Clips[choice.Index];
        var existingRig = _scene3DAnimationRig;
        StatusStripUpdate($"Preparing clip '{choice.Name}'...");
        var prepared = await Task.Run(() =>
        {
            try
            {
                var rig = existingRig ?? Scene3DAnimationRig.Build(clipSet.Root);
                var playback = Scene3DAnimationPlayback.Create(rig, clip, clipSet.Avatar, snapshot, out string reason);
                return (Rig: rig, Playback: playback, FirstFrame: playback?.Evaluate(0f), Reason: reason);
            }
            catch (Exception ex)
            {
                return (Rig: existingRig, Playback: (Scene3DAnimationPlayback?)null, FirstFrame: (Scene3DAnimationFrame?)null, Reason: ex.Message);
            }
        });
        if (IsWindowClosingOrClosed || generation != _scene3DAnimationGeneration
            || !ReferenceEquals(snapshot, ViewModel.Scene3DPreview.CurrentSnapshot))
        {
            return;
        }

        _scene3DAnimationRig = prepared.Rig;
        if (prepared.Playback == null || prepared.FirstFrame == null)
        {
            StatusStripUpdate($"Could not play '{choice.Name}': {prepared.Reason}");
            return;
        }

        StopScene3DAnimation(keepChoices: true);
        var scene = ViewModel.Scene3DPreview;
        scene.AnimationClipName = prepared.Playback.ClipName;
        scene.AnimationDuration = prepared.Playback.Duration;
        scene.AnimationFrameCount = prepared.Playback.FrameCount;
        double scrubRate = prepared.Playback.SampleRate > 0.0
            ? prepared.Playback.SampleRate
            : FrameTimelineClock.DefaultFps;
        Scene3DAnimationScrubber.SmallChange = 1.0 / scrubRate;
        _scene3DAnimationPlayback = prepared.Playback;
        _scene3DAnimationClock.Configure(
            prepared.Playback.FrameCount,
            prepared.Playback.SampleRate,
            prepared.Playback.Duration,
            scene.AnimationLooping,
            scene.AnimationSpeed);
        _scene3DAnimationTimer ??= CreateScene3DAnimationTimer();
        scene.IsAnimationPlaying = true;
        GLPreviewControl?.SetScene3DAnimationFrame(prepared.FirstFrame);
        ApplyScene3DAnimationTime(_scene3DAnimationClock.Play(), render: false);
        StatusStripUpdate($"Playing '{prepared.Playback.ClipName}' on {prepared.Playback.AnimatedObjectCount} object(s).");
    }

    private DispatcherTimer CreateScene3DAnimationTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Scene3DAnimationFrameIntervalMs) };
        timer.Tick += (_, _) => ApplyScene3DAnimationTime(_scene3DAnimationClock.Advance());
        return timer;
    }

    private void ApplyScene3DAnimationTime(FrameTimelineSnapshot timeline, bool render = true)
    {
        var playback = _scene3DAnimationPlayback;
        if (playback == null || IsWindowClosingOrClosed)
        {
            return;
        }

        var scene = ViewModel.Scene3DPreview;
        scene.IsAnimationPaused = !timeline.IsPlaying;
        scene.SetAnimationPosition(timeline.CurrentTimeSeconds);
        scene.AnimationStatusText = string.Create(
            CultureInfo.InvariantCulture,
            $"{timeline.CurrentTimeSeconds:0.00} / {playback.Duration:0.00} s{(timeline.IsCompleted ? " (end)" : "")}");
        if (timeline.IsPlaying)
        {
            _scene3DAnimationTimer?.Start();
        }
        else
        {
            _scene3DAnimationTimer?.Stop();
        }

        if (render)
        {
            _scene3DAnimationPendingTime = (float)timeline.CurrentTimeSeconds;
            _ = RenderScene3DAnimationFramesAsync();
        }
    }

    private async Task RenderScene3DAnimationFramesAsync()
    {
        if (_scene3DAnimationEvaluating)
        {
            return;
        }

        _scene3DAnimationEvaluating = true;
        try
        {
            while (_scene3DAnimationPendingTime is float time && _scene3DAnimationPlayback is { } playback && !IsWindowClosingOrClosed)
            {
                _scene3DAnimationPendingTime = null;
                long seekGeneration = _scene3DAnimationClock.SeekGeneration;
                var frame = await Task.Run(() => playback.Evaluate(time));
                if (ReferenceEquals(playback, _scene3DAnimationPlayback) && seekGeneration == _scene3DAnimationClock.SeekGeneration
                    && !IsWindowClosingOrClosed)
                {
                    GLPreviewControl?.SetScene3DAnimationFrame(frame);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Scene 3D animation frame failed: {ex.Message}");
        }
        finally
        {
            _scene3DAnimationEvaluating = false;
        }
    }

    private void ToggleScene3DAnimationPause()
    {
        if (_scene3DAnimationPlayback is not { Duration: > 0f })
        {
            return;
        }

        var timeline = _scene3DAnimationClock.IsPlaying ? _scene3DAnimationClock.Pause() : _scene3DAnimationClock.Play();
        ApplyScene3DAnimationTime(timeline);
    }

    private void StepScene3DAnimation(int direction)
    {
        if (_scene3DAnimationPlayback is not { FrameCount: > 1 } playback)
        {
            return;
        }

        _scene3DAnimationResumeAfterScrub = false;
        var timeline = _scene3DAnimationClock.Pause();
        if (timeline.CurrentTimeSeconds >= playback.Duration)
        {
            // The endpoint can be between two frames on the clip's sampling grid.
            timeline = direction < 0 ? _scene3DAnimationClock.SeekFrame(playback.FrameCount - 2)
                : _scene3DAnimationClock.SeekTime(_scene3DAnimationClock.IsLooping ? 0.0 : playback.Duration);
        }
        else
        {
            timeline = _scene3DAnimationClock.StepFrame(direction);
            if (timeline.CurrentFrame == playback.FrameCount - 1)
            {
                timeline = _scene3DAnimationClock.SeekTime(playback.Duration);
            }
        }

        ApplyScene3DAnimationTime(timeline);
    }

    private void StopScene3DAnimation(bool keepChoices = false)
    {
        _scene3DAnimationGeneration++;
        _scene3DAnimationTimer?.Stop();
        _scene3DAnimationClock.Stop();
        _scene3DAnimationPendingTime = null;
        _scene3DAnimationResumeAfterScrub = false;
        bool wasPlaying = _scene3DAnimationPlayback != null;
        _scene3DAnimationPlayback = null;
        var scene = ViewModel.Scene3DPreview;
        scene.IsAnimationPlaying = false;
        scene.AnimationClipName = string.Empty;
        scene.AnimationDuration = 0.0;
        scene.AnimationFrameCount = 0;
        scene.SetAnimationPosition(0.0);
        scene.AnimationStatusText = string.Empty;
        if (!keepChoices)
        {
            _scene3DAnimationClipSet = null;
            _scene3DAnimationRig = null;
            scene.SetAnimationChoices(Array.Empty<Scene3DAnimationChoice>());
        }

        if (wasPlaying)
        {
            GLPreviewControl?.ClearScene3DAnimationFrame();
        }
    }
}
