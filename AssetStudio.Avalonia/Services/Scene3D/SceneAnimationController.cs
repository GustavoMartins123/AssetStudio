#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed class SceneAnimationController(SceneAnimationState _state, ISceneAnimationHost _host)
{
    public const int AnimationFrameIntervalMs = 33;
    private string _lastStatusText = string.Empty;

    public async Task PrepareAnimationAsync(Scene3DRenderItem item)
    {
        if (_host.IsClosingOrClosed || item == null || item.GameObjectPathId == 0)
        {
            return;
        }

        int generation = ++_state.AnimationGeneration;
        var snapshot = _host.Scene3DPreview.CurrentSnapshot;
        _host.StatusStripUpdate($"Looking for animations on '{item.Name}'...");
        var goItem = await _host.ResolveAssetItemAsync(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
        if (_host.IsClosingOrClosed || generation != _state.AnimationGeneration || !ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
        {
            return;
        }

        var go = goItem == null ? null : goItem.Asset as GameObject ?? _host.ResolveAssetForPreview(goItem) as GameObject;
        if (go == null)
        {
            _host.StatusStripUpdate($"Could not load GameObject '{item.Name}' to look for animations.");
            return;
        }

        var clipSet = await Task.Run(() =>
        {
            try
            {
                return Scene3DAnimationClipSet.Find(go, candidate =>
                {
                    _host.EnsureLocalHierarchyObjectsLoadedForFile(candidate.assetsFile);
                    SceneGlbExportService.EnsureGameObjectComponentsLinked(candidate);
                });
            }
            catch (Exception ex)
            {
                Logger.Warning($"Scene 3D animation lookup failed: {ex.Message}");
                return null;
            }
        });
        if (_host.IsClosingOrClosed || generation != _state.AnimationGeneration || !ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
        {
            return;
        }

        if (clipSet == null)
        {
            _host.StatusStripUpdate($"'{item.Name}' and its parents have no Animator or Animation clips.");
            return;
        }

        if (!ReferenceEquals(_state.AnimationClipSet?.Root, clipSet.Root))
        {
            _state.AnimationRig = null;
        }

        _state.AnimationClipSet = clipSet;
        var choices = clipSet.Clips
            .Select((clip, index) => new Scene3DAnimationChoice(
                string.IsNullOrWhiteSpace(clip.m_Name) ? $"Clip {index + 1}" : clip.m_Name, index))
            .ToList();
        _host.Scene3DPreview.SetAnimationChoices(choices, choices.Count == 1 ? choices[0] : null);
        _host.StatusStripUpdate(choices.Count == 1
            ? $"Playing the only clip of '{clipSet.OwnerName}'."
            : $"'{clipSet.OwnerName}' has {choices.Count} clips. Pick one in the list next to Animate.");
        if (choices.Count == 1)
        {
            await PlayAnimationChoiceAsync(choices[0]);
        }
    }

    public async Task PlayAnimationChoiceAsync(Scene3DAnimationChoice choice)
    {
        var clipSet = _state.AnimationClipSet;
        var snapshot = _host.Scene3DPreview.CurrentSnapshot;
        if (_host.IsClosingOrClosed || choice == null || clipSet == null || snapshot == null
            || (uint)choice.Index >= (uint)clipSet.Clips.Count)
        {
            return;
        }

        int generation = ++_state.AnimationGeneration;
        var clip = clipSet.Clips[choice.Index];
        var existingRig = _state.AnimationRig;
        _host.StatusStripUpdate($"Preparing clip '{choice.Name}'...");
        var prepared = await Task.Run(() =>
        {
            try
            {
                var rig = existingRig ?? Scene3DAnimationRig.Build(clipSet.Root);
                var playback = Scene3DAnimationPlayback.Create(rig, clip, clipSet.Avatar, snapshot, out string reason);
                playback?.ResetMotionHistory();
                return (Rig: rig, Playback: playback, FirstFrame: playback?.Evaluate(0f, resetHistory: true), Reason: reason);
            }
            catch (Exception ex)
            {
                return (Rig: existingRig, Playback: (Scene3DAnimationPlayback?)null, FirstFrame: (Scene3DAnimationFrame?)null, Reason: ex.Message);
            }
        });
        if (_host.IsClosingOrClosed || generation != _state.AnimationGeneration || !ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
        {
            return;
        }

        _state.AnimationRig = prepared.Rig;
        if (prepared.Playback == null || prepared.FirstFrame == null)
        {
            _host.StatusStripUpdate($"Could not play '{choice.Name}': {prepared.Reason}");
            return;
        }

        StopAnimation(keepChoices: true);
        var scene = _host.Scene3DPreview;
        scene.AnimationClipName = prepared.Playback.ClipName;
        scene.AnimationDuration = prepared.Playback.Duration;
        scene.AnimationFrameCount = prepared.Playback.FrameCount;
        double scrubRate = prepared.Playback.SampleRate > 0.0 ? prepared.Playback.SampleRate : FrameTimelineClock.DefaultFps;
        _host.SetAnimationScrubberSmallChange(1.0 / scrubRate);
        _state.AnimationPlayback = prepared.Playback;
        _state.AnimationClock.Configure(
            prepared.Playback.FrameCount, prepared.Playback.SampleRate, prepared.Playback.Duration,
            scene.AnimationLooping, scene.AnimationSpeed);
        scene.IsAnimationPlaying = true;
        _host.SetScene3DAnimationFrame(prepared.FirstFrame);
        ApplyAnimationTime(_state.AnimationClock.Play(), render: false);
        _host.StatusStripUpdate($"Playing '{prepared.Playback.ClipName}' on {prepared.Playback.AnimatedObjectCount} object(s).");
    }

    public void ApplyAnimationTime(FrameTimelineSnapshot timeline, bool render = true)
    {
        var playback = _state.AnimationPlayback;
        if (playback == null || _host.IsClosingOrClosed)
        {
            return;
        }

        var scene = _host.Scene3DPreview;
        scene.IsAnimationPaused = !timeline.IsPlaying;
        scene.SetAnimationPosition(timeline.CurrentTimeSeconds);
        UpdateAnimationStatusText(scene, timeline.CurrentTimeSeconds, playback.Duration, timeline.IsCompleted);
        if (timeline.IsPlaying) _host.StartAnimationTimer();
        else _host.StopAnimationTimer();

        if (render)
        {
            _state.AnimationPendingTime = (float)timeline.CurrentTimeSeconds;
            _ = RenderAnimationFramesAsync();
        }
    }

    private void UpdateAnimationStatusText(
        Scene3DPreviewViewModel scene,
        double currentTimeSeconds,
        float duration,
        bool isCompleted)
    {
        const string separator = " / ";
        const string secondsSuffix = " s";
        const string endSuffix = " (end)";

        Span<char> buf = stackalloc char[64];
        if (currentTimeSeconds.TryFormat(buf, out int len1, "0.00", CultureInfo.InvariantCulture)
            && buf.Length - len1 >= separator.Length)
        {
            separator.AsSpan().CopyTo(buf.Slice(len1));
            int pos = len1 + separator.Length;
            if (duration.TryFormat(buf.Slice(pos), out int len2, "0.00", CultureInfo.InvariantCulture))
            {
                pos += len2;
                int suffixLen = secondsSuffix.Length + (isCompleted ? endSuffix.Length : 0);
                if (buf.Length - pos >= suffixLen)
                {
                    secondsSuffix.AsSpan().CopyTo(buf.Slice(pos));
                    pos += secondsSuffix.Length;
                    if (isCompleted)
                    {
                        endSuffix.AsSpan().CopyTo(buf.Slice(pos));
                        pos += endSuffix.Length;
                    }

                    var formatted = buf.Slice(0, pos);
                    if (formatted.SequenceEqual(_lastStatusText.AsSpan()))
                    {
                        return;
                    }

                    var text = new string(formatted);
                    _lastStatusText = text;
                    scene.AnimationStatusText = text;
                    return;
                }
            }
        }

        string fallback = string.Create(
            CultureInfo.InvariantCulture,
            $"{currentTimeSeconds:0.00} / {duration:0.00} s{(isCompleted ? " (end)" : "")}");
        if (!string.Equals(fallback, _lastStatusText, StringComparison.Ordinal))
        {
            _lastStatusText = fallback;
            scene.AnimationStatusText = fallback;
        }
    }

    private async Task RenderAnimationFramesAsync()
    {
        if (_state.AnimationEvaluating) return;

        _state.AnimationEvaluating = true;
        try
        {
            while (_state.AnimationPendingTime is float time && _state.AnimationPlayback is { } playback && !_host.IsClosingOrClosed)
            {
                _state.AnimationPendingTime = null;
                int generation = _state.AnimationGeneration;
                var snapshot = _host.Scene3DPreview.CurrentSnapshot;
                long seekGeneration = _state.AnimationClock.SeekGeneration;
                var frame = await Task.Run(() => playback.Evaluate(time));
                if (generation == _state.AnimationGeneration
                    && ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot)
                    && ReferenceEquals(playback, _state.AnimationPlayback)
                    && seekGeneration == _state.AnimationClock.SeekGeneration
                    && !_host.IsClosingOrClosed)
                {
                    _host.SetScene3DAnimationFrame(frame);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Scene 3D animation frame failed: {ex.Message}");
        }
        finally
        {
            _state.AnimationEvaluating = false;
        }
    }

    public void ToggleAnimationPause()
    {
        if (_state.AnimationPlayback is not { Duration: > 0f }) return;
        var timeline = _state.AnimationClock.IsPlaying ? _state.AnimationClock.Pause() : _state.AnimationClock.Play();
        ApplyAnimationTime(timeline);
    }

    public void StepAnimation(int direction)
    {
        if (_state.AnimationPlayback is not { FrameCount: > 1 } playback) return;

        _state.AnimationResumeAfterScrub = false;
        var timeline = _state.AnimationClock.Pause();
        if (timeline.CurrentTimeSeconds >= playback.Duration)
        {
            playback.ResetMotionHistory();
            timeline = direction < 0
                ? _state.AnimationClock.SeekFrame(playback.FrameCount - 2)
                : _state.AnimationClock.SeekTime(_state.AnimationClock.IsLooping ? 0.0 : playback.Duration);
        }
        else
        {
            timeline = _state.AnimationClock.StepFrame(direction);
            if (timeline.CurrentFrame == playback.FrameCount - 1)
            {
                playback.ResetMotionHistory();
                timeline = _state.AnimationClock.SeekTime(playback.Duration);
            }
        }

        ApplyAnimationTime(timeline);
    }

    public void OnAnimationLoopChanged(bool looping)
    {
        _state.AnimationClock.SetLooping(looping);
        if (_state.AnimationPlayback is { } playback && _state.AnimationClock.CurrentTimeSeconds >= playback.Duration)
        {
            playback.ResetMotionHistory();
            ApplyAnimationTime(_state.AnimationClock.SeekTime(playback.Duration));
        }
    }

    public void OnAnimationScrubStarted()
    {
        _state.AnimationResumeAfterScrub = _state.AnimationClock.IsPlaying;
        if (_state.AnimationResumeAfterScrub)
        {
            _state.AnimationClock.Pause();
            _host.StopAnimationTimer();
        }
    }

    public void OnAnimationScrubCompleted()
    {
        if (_state.AnimationResumeAfterScrub && !_state.AnimationClock.IsCompleted)
        {
            ApplyAnimationTime(_state.AnimationClock.Play());
        }
        _state.AnimationResumeAfterScrub = false;
    }

    public void StopAnimation(bool keepChoices = false)
    {
        _state.AnimationGeneration++;
        _host.StopAnimationTimer();
        _state.AnimationClock.Stop();
        _state.AnimationPendingTime = null;
        _state.AnimationResumeAfterScrub = false;
        bool wasPlaying = _state.AnimationPlayback != null;
        _state.AnimationPlayback = null;
        var scene = _host.Scene3DPreview;
        scene.IsAnimationPlaying = false;
        scene.AnimationClipName = string.Empty;
        scene.AnimationDuration = 0.0;
        scene.AnimationFrameCount = 0;
        scene.SetAnimationPosition(0.0);
        _lastStatusText = string.Empty;
        scene.AnimationStatusText = string.Empty;
        if (!keepChoices)
        {
            _state.AnimationClipSet = null;
            _state.AnimationRig = null;
            scene.SetAnimationChoices(Array.Empty<Scene3DAnimationChoice>());
        }

        if (wasPlaying)
        {
            _host.ClearScene3DAnimationFrame();
        }
    }
}
