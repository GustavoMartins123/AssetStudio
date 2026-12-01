#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private const int Scene3DAnimationFrameIntervalMs = 33;

    private Scene3DAnimationClipSet? _scene3DAnimationClipSet;
    private Scene3DAnimationRig? _scene3DAnimationRig;
    private Scene3DAnimationPlayback? _scene3DAnimationPlayback;
    private DispatcherTimer? _scene3DAnimationTimer;
    private readonly Stopwatch _scene3DAnimationClock = new();
    private double _scene3DAnimationPausedAt;
    private int _scene3DAnimationEvaluating;
    private int _scene3DAnimationGeneration;

    private void InitializeScene3DAnimationHooks()
    {
        var scene = ViewModel.Scene3DPreview;
        scene.AnimateRequested += item => _ = PrepareScene3DAnimationAsync(item);
        scene.AnimationChoiceSelected += choice => _ = PlayScene3DAnimationChoiceAsync(choice);
        scene.AnimationPauseToggled += ToggleScene3DAnimationPause;
        scene.StopAnimationRequested += () => StopScene3DAnimation();
    }

    private async Task PrepareScene3DAnimationAsync(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null || item.GameObjectPathId == 0)
        {
            return;
        }

        StatusStripUpdate($"Looking for animations on '{item.Name}'...");
        var goItem = await ResolveScene3DAssetItemAsync(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
        if (IsWindowClosingOrClosed)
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
        if (IsWindowClosingOrClosed)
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
        ViewModel.Scene3DPreview.SetAnimationChoices(choices);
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
                return (Rig: rig, Playback: playback, Reason: reason);
            }
            catch (Exception ex)
            {
                return (Rig: existingRig, Playback: (Scene3DAnimationPlayback?)null, Reason: ex.Message);
            }
        });
        if (IsWindowClosingOrClosed || generation != _scene3DAnimationGeneration
            || !ReferenceEquals(snapshot, ViewModel.Scene3DPreview.CurrentSnapshot))
        {
            return;
        }

        _scene3DAnimationRig = prepared.Rig;
        if (prepared.Playback == null)
        {
            StatusStripUpdate($"Could not play '{choice.Name}': {prepared.Reason}");
            return;
        }

        StopScene3DAnimation(keepChoices: true);
        _scene3DAnimationPlayback = prepared.Playback;
        _scene3DAnimationPausedAt = 0;
        _scene3DAnimationClock.Restart();
        _scene3DAnimationTimer ??= CreateScene3DAnimationTimer();
        _scene3DAnimationTimer.Start();
        ViewModel.Scene3DPreview.IsAnimationPlaying = true;
        ViewModel.Scene3DPreview.IsAnimationPaused = false;
        StatusStripUpdate($"Playing '{prepared.Playback.ClipName}' on {prepared.Playback.AnimatedObjectCount} object(s).");
        PushScene3DAnimationFrame();
    }

    private DispatcherTimer CreateScene3DAnimationTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Scene3DAnimationFrameIntervalMs) };
        timer.Tick += (_, _) => PushScene3DAnimationFrame();
        return timer;
    }

    private void PushScene3DAnimationFrame()
    {
        var playback = _scene3DAnimationPlayback;
        if (playback == null || IsWindowClosingOrClosed || Interlocked.CompareExchange(ref _scene3DAnimationEvaluating, 1, 0) != 0)
        {
            return;
        }

        int generation = _scene3DAnimationGeneration;
        float time = playback.WrapTime(CurrentScene3DAnimationSeconds());
        ViewModel.Scene3DPreview.AnimationStatusText = string.Create(
            CultureInfo.InvariantCulture,
            $"{playback.ClipName} {time:0.00} / {playback.Duration:0.00} s");
        _ = Task.Run(() =>
        {
            try
            {
                return playback.Evaluate(time);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Scene 3D animation frame failed: {ex.Message}");
                return null;
            }
        }).ContinueWith(task =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _scene3DAnimationEvaluating, 0);
                if (task.Result is { } frame && generation == _scene3DAnimationGeneration
                    && ReferenceEquals(playback, _scene3DAnimationPlayback) && !IsWindowClosingOrClosed)
                {
                    GLPreviewControl?.SetScene3DAnimationFrame(frame);
                }
            });
        }, TaskScheduler.Default);
    }

    private double CurrentScene3DAnimationSeconds() =>
        ViewModel.Scene3DPreview.IsAnimationPaused
            ? _scene3DAnimationPausedAt
            : _scene3DAnimationPausedAt + _scene3DAnimationClock.Elapsed.TotalSeconds;

    private void ToggleScene3DAnimationPause()
    {
        if (_scene3DAnimationPlayback == null)
        {
            return;
        }

        var scene = ViewModel.Scene3DPreview;
        if (scene.IsAnimationPaused)
        {
            _scene3DAnimationClock.Restart();
            scene.IsAnimationPaused = false;
            _scene3DAnimationTimer?.Start();
        }
        else
        {
            _scene3DAnimationPausedAt += _scene3DAnimationClock.Elapsed.TotalSeconds;
            _scene3DAnimationClock.Reset();
            scene.IsAnimationPaused = true;
            _scene3DAnimationTimer?.Stop();
            PushScene3DAnimationFrame();
        }
    }

    private void StopScene3DAnimation(bool keepChoices = false)
    {
        _scene3DAnimationGeneration++;
        _scene3DAnimationTimer?.Stop();
        _scene3DAnimationClock.Reset();
        _scene3DAnimationPausedAt = 0;
        bool wasPlaying = _scene3DAnimationPlayback != null;
        _scene3DAnimationPlayback = null;
        var scene = ViewModel.Scene3DPreview;
        scene.IsAnimationPlaying = false;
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
