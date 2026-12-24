#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Input;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private FrameTimelineClock _2dAnimClock => _animatorAnimationPreviewCoordinator.TwoDAnimationClock;
    private bool _is2dAnimationPreviewActive => _animatorAnimationPreviewCoordinator.Is2DAnimationPreviewActive;
    private bool _2dAnimPaused => _animatorAnimationPreviewCoordinator.Is2DAnimationPaused;

    private DispatcherTimer? _2dAnimTimer;
    private Dictionary<AssetStudio.Object, global::Avalonia.Media.Imaging.Bitmap> _2dAnimBitmaps = new();
    private global::Avalonia.Media.Imaging.Bitmap? _2dAnimCurrentBitmap;

    private void Preview2DAnimationClipAsync(AnimationClip clip, long requestId, long previewId, CancellationToken cancellationToken)
    {
        Stop2DAnimation();
        StatusStripUpdate($"Loading 2D animation '{clip.m_Name}'...");
        AnimatorAnimationPreviewCoordinator.Start2DAnimationLoad(
            clip, c => EnsureAnimationClip2DPreviewDependenciesLoaded(c),
            static ms => new global::Avalonia.Media.Imaging.Bitmap(ms), static bmp => bmp.Dispose(),
            isCurrent: () => !cancellationToken.IsCancellationRequested && _animationPreviewCoordinator.IsCurrent(requestId) && previewId == texturePreviewIdCounter,
            dispatchToUi: action => Dispatcher.UIThread.Post(action),
            applyPreparedOnUi: prepared => ApplyPrepared2DAnimationOnUi(clip, prepared),
            statusUpdate: StatusStripUpdate, logWarning: msg => logger.Log(LoggerEvent.Warning, msg), logError: msg => logger.Log(LoggerEvent.Error, msg), cancellationToken: cancellationToken);
    }

    private void ApplyPrepared2DAnimationOnUi(AnimationClip clip, Prepared2DAnimationResult<global::Avalonia.Media.Imaging.Bitmap> prepared)
    {
        Stop2DAnimation();
        _2dAnimBitmaps = prepared.Bitmaps;
        if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        if (TextPreviewBox != null) TextPreviewBox.IsVisible = false;
        if (PreviewLabel != null) PreviewLabel.IsVisible = false;
        if (ImagePreviewBox != null) { ImagePreviewBox.IsVisible = true; ImagePreviewBox.Stretch = global::Avalonia.Media.Stretch.Fill; ImagePreviewBox.StretchDirection = global::Avalonia.Media.StretchDirection.Both; }

        _animatorAnimationPreviewCoordinator.Activate2DAnimationSession(clip, PreviewSession, AssetListDataGrid?.SelectedItem as AssetItem, MeshPreview, prepared.OrderedFrames, prepared.Duration, prepared.SampleRate);
        ShowAnimationPlayback(prepared.OrderedFrames.Count);
        Render2DAnimationFrame(0.0, forceUpdate: true);

        _2dAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _2dAnimTimer.Tick += On2DAnimTimerTick;
        if (!_tabSuspensionCoordinator.IsSuspended
            && WindowState != global::Avalonia.Controls.WindowState.Minimized
            && IsVisible
            && ImagePreviewBox?.IsEffectivelyVisible != false)
        {
            _2dAnimTimer.Start();
        }
        StatusStripUpdate($"AnimationClip: Playing 2D animation '{clip.m_Name}' ({prepared.OrderedFrames.Count} frames)...");
    }

    private void On2DAnimTimerTick(object? sender, EventArgs e)
    {
        if (ImagePreviewBox == null) { Stop2DAnimation(); return; }
        if (_tabSuspensionCoordinator.IsSuspended
            || WindowState == global::Avalonia.Controls.WindowState.Minimized
            || !IsVisible
            || !ImagePreviewBox.IsEffectivelyVisible)
        {
            _2dAnimTimer?.Stop();
            return;
        }
        var tick = _animatorAnimationPreviewCoordinator.Advance2DAnimationTick(_2dAnimBitmaps.ContainsKey, MeshPreview);
        if (!tick.HasFrames) { Stop2DAnimation(); return; }
        if (tick.IsPaused) return;
        if (tick.FrameUpdate is { } update) Apply2DAnimationFrameSelection(update);
        if (tick.CompletedNow) { _2dAnimTimer?.Stop(); SetAnimationPlaybackPaused(true); }
    }

    private void Render2DAnimationFrame(double loopTimeSeconds, bool forceUpdate = true)
    {
        if (_animatorAnimationPreviewCoordinator.Resolve2DAnimationFrame(loopTimeSeconds, forceUpdate, _2dAnimBitmaps.ContainsKey) is { } selection)
            Apply2DAnimationFrameSelection(selection);
    }

    private void Apply2DAnimationFrameSelection(TwoDAnimationFrameSelection selection)
    {
        if (!_2dAnimBitmaps.TryGetValue(selection.Asset, out var bitmap)) return;
        if (ImagePreviewBox != null && !ReferenceEquals(_2dAnimCurrentBitmap, bitmap))
        {
            _2dAnimCurrentBitmap = bitmap;
            ReplaceImagePreviewBitmap(bitmap, showImageBox: true);
        }
        Update2DAnimationImageLayout();
        UpdateAnimationPlaybackFrame(selection.FrameIndex, selection.TotalFrames, selection.LoopTimeSeconds);
    }

    private void Update2DAnimationImageLayout()
    {
        if (!_is2dAnimationPreviewActive || ImagePreviewBox == null || _2dAnimCurrentBitmap == null) return;
        var size = _animatorAnimationPreviewCoordinator.Compute2DAnimationImageSize(
            PreviewContentHost.Bounds.Width, PreviewContentHost.Bounds.Height, _2dAnimCurrentBitmap.PixelSize.Width, _2dAnimCurrentBitmap.PixelSize.Height);
        ImagePreviewBox.Width = size.Width; ImagePreviewBox.Height = size.Height;
    }

    private void ImagePreviewBox_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!_animatorAnimationPreviewCoordinator.TryZoom2DAnimation(e.Delta.Y)) return;
        Update2DAnimationImageLayout(); e.Handled = true;
    }

    private void Stop2DAnimation()
    {
        var wasActive = _animatorAnimationPreviewCoordinator.Reset2DAnimationSession();
        if (_2dAnimTimer != null) { _2dAnimTimer.Stop(); _2dAnimTimer.Tick -= On2DAnimTimerTick; _2dAnimTimer = null; }
        if (wasActive && ImagePreviewBox != null) ClearImagePreviewBitmap();
        _2dAnimCurrentBitmap = null;
        foreach (var bitmap in _2dAnimBitmaps.Values.Distinct()) bitmap.Dispose();
        _2dAnimBitmaps.Clear();
        if (ImagePreviewBox == null) return;
        ImagePreviewBox.Width = double.NaN; ImagePreviewBox.Height = double.NaN;
        ImagePreviewBox.Stretch = global::Avalonia.Media.Stretch.Uniform;
        ImagePreviewBox.StretchDirection = global::Avalonia.Media.StretchDirection.DownOnly;
    }
}
