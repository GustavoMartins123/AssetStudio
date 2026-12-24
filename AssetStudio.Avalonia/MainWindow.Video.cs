#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow : IAudioVideoPreviewHost
{
    private AudioVideoPreviewCoordinator? _audioVideoPreviewCoordinator;
    private DispatcherTimer? _ffmpegVideoTimer;
    private bool _isUpdatingVideoProgress;

    private AudioVideoPreviewCoordinator AudioVideoPreview =>
        _audioVideoPreviewCoordinator ??= new AudioVideoPreviewCoordinator(this, Controls.VideoPlayerControl.SharedTeardownQueue);

    private CancellationTokenSource? _videoPreviewLoadCts { get => AudioVideoPreview.VideoPreviewLoadCts; set => AudioVideoPreview.VideoPreviewLoadCts = value; }

    public void InitializeVideoPlayer()
    {
        _ffmpegVideoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _ffmpegVideoTimer.Tick += FfmpegVideoTimer_Tick;
        AudioVideoPreview.EnsureStaleVideoTempCleanupStarted();
    }

    private void ClearVideoAutoPlaySession() => AudioVideoPreview.ClearVideoAutoPlaySession();
    private CancellationTokenSource? CreateLinkedVideoSessionCts(bool forLoopReopen) => AudioVideoPreview.CreateLinkedVideoSessionCts(forLoopReopen);
    internal bool IsVideoPreparationInFlight() => AudioVideoPreview.IsVideoPreparationInFlight();
    internal void OnPreviewAssetQueuedForVideo(AssetItem? assetItem) => AudioVideoPreview.OnPreviewAssetQueuedForVideo(assetItem);
    internal static bool ShouldSkipPreloadWindowForVideo(AssetItem? currentItem) => AudioVideoPreviewCoordinator.ShouldSkipPreloadWindowForVideo(currentItem);
    internal bool IsVideoPreviewBusyForPreload() => AudioVideoPreview.IsVideoPreviewBusyForPreload();
    private void CancelVideoPreviewLoad() => AudioVideoPreview.CancelVideoPreviewLoad();
    private void VideoReset(bool clearTempCache = false) => AudioVideoPreview.VideoReset(clearTempCache);
    private Task VideoStopAsync() => AudioVideoPreview.VideoStopAsync();
    private Task ExecuteVideoPlayPauseAsync() => AudioVideoPreview.ExecuteVideoPlayPauseAsync();
    private Task ExecuteVideoExportAsync() => AudioVideoPreview.ExecuteVideoExportAsync();
    private void PreviewVideoClip(AssetItem assetItem, VideoClip m_VideoClip) => AudioVideoPreview.PreviewVideoClip(assetItem, m_VideoClip);
    private void PreviewMovieTexture(AssetItem assetItem, MovieTexture m_MovieTexture) => AudioVideoPreview.PreviewMovieTexture(assetItem, m_MovieTexture);

    internal void PreviewEmbeddedVideoBytes(
        AssetItem assetItem, string title, byte[] videoBytes, string assetIdKey, string extension,
        string formatLabel, string resolutionText, string frameRateText, string audioText,
        string? readyInfoText = null, bool defaultLoop = false) =>
        AudioVideoPreview.PreviewEmbeddedVideoBytes(assetItem, title, videoBytes, assetIdKey, extension, formatLabel, resolutionText, frameRateText, audioText, readyInfoText, defaultLoop);

    internal void PreviewExternalVideoFile(
        AssetItem? assetItem, string title, string filePath, string assetIdKey, string extension,
        string formatLabel, string resolutionText, string frameRateText, string audioText,
        string? readyInfoText = null, bool defaultLoop = false) =>
        AudioVideoPreview.PreviewExternalVideoFile(assetItem, title, filePath, assetIdKey, extension, formatLabel, resolutionText, frameRateText, audioText, readyInfoText, defaultLoop);

    private void PreviewVideoPlayer(AssetItem assetItem, VideoPlayer m_VideoPlayer)
    {
        if (m_VideoPlayer.m_VideoClip.TryGet(out var m_VideoClip) && m_VideoClip != null) AudioVideoPreview.PreviewVideoPlayerWithClip(assetItem, m_VideoPlayer, m_VideoClip);
        else { VideoReset(); AudioVideoPreview.PreviewVideoPlayerWithoutClip(assetItem, m_VideoPlayer); }
    }

    private void VideoVolumeBar_ValueChanged(object? sender, global::Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e) => AudioVideoPreview.OnVideoVolumeChanged(VideoVolumeBar.Value);
    private void FfmpegVideoPlayer_PositionUpdated(object? sender, long positionMs) => AudioVideoPreview.OnVideoPlayerPositionUpdated(positionMs);
    private void FfmpegVideoTimer_Tick(object? sender, EventArgs e) => AudioVideoPreview.TickVideo();
    private void VideoProgressBar_ValueChanged(object? sender, global::Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e) { if (!_isUpdatingVideoProgress) AudioVideoPreview.OnVideoProgressChanged(VideoProgressBar.Value); }
    private void VideoProgressBar_DragStarted(object? sender, global::Avalonia.Input.VectorEventArgs e) => AudioVideoPreview.OnVideoDragStarted();
    private void VideoProgressBar_DragCompleted(object? sender, global::Avalonia.Input.VectorEventArgs e) => AudioVideoPreview.OnVideoDragCompleted(VideoProgressBar.Value);

    private void FfmpegVideoPlayer_MediaEnded(object? sender, EventArgs e)
    {
        var capturedToken = CaptureCurrentExecutionToken();
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (IsWindowClosingOrClosed
                    || _tabSuspensionCoordinator.IsSuspended
                    || !IsExecutionTokenCurrentForActiveContext(capturedToken))
                {
                    return;
                }

                if (!AudioVideoPreview.TryBeginVideoLoopReopen(out var loopPath, out var sessionId)) { AudioVideoPreview.CompleteVideoMediaEndedStop(sessionId); return; }
                var loopCts = CreateLinkedVideoSessionCts(forLoopReopen: true);
                if (loopCts == null) return;
                bool reopened;
                try { reopened = await FfmpegVideoPlayer.TryRestartLoopAsync(loopCts.Token) || (!loopCts.IsCancellationRequested && !IsWindowClosingOrClosed && !_tabSuspensionCoordinator.IsSuspended && await FfmpegVideoPlayer.OpenAsync(loopPath, loopCts.Token)); }
                catch (OperationCanceledException) { return; }
                finally { AudioVideoPreview.ReleaseLinkedVideoSessionCts(loopCts, forLoopReopen: true); }

                if (IsWindowClosingOrClosed
                    || _tabSuspensionCoordinator.IsSuspended
                    || !IsExecutionTokenCurrentForActiveContext(capturedToken))
                {
                    return;
                }

                AudioVideoPreview.FinishVideoLoopReopen(reopened, sessionId);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Video loop reopen failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                AudioVideoPreview.HandleVideoMediaEndedError();
            }
        });
    }

    private void SetVideoProgressBarPermilleSafe(double value)
    {
        if (IsWindowClosingOrClosed || VideoProgressBar == null) return;
        _isUpdatingVideoProgress = true;
        try { VideoProgressBar.Value = value; } finally { _isUpdatingVideoProgress = false; }
    }

    private void ApplyVideoMetadataDisplayUi(VideoMetadataDisplay display)
    {
        if (IsWindowClosingOrClosed) return;
        if (display.HideTextAndImageBoxes) { if (TextPreviewBox != null) TextPreviewBox.IsVisible = false; if (ImagePreviewBox != null) ImagePreviewBox.IsVisible = false; }
        if (VideoResolutionLabel != null) VideoResolutionLabel.Text = display.ResolutionText;
        if (VideoFrameRateLabel != null) VideoFrameRateLabel.Text = display.FrameRateText;
        if (VideoFormatLabel != null) VideoFormatLabel.Text = display.FormatText;
        if (VideoAudioLabel != null)
        {
            VideoAudioLabel.Text = display.AudioText;
            VideoAudioLabel.Foreground = new global::Avalonia.Media.SolidColorBrush(global::Avalonia.Media.Color.Parse(display.AudioHasPlayableTrack ? "#00e676" : "#ff9800"));
        }
        if (VideoPlayButton != null) VideoPlayButton.IsEnabled = true;
        if (VideoStopButton != null) VideoStopButton.IsEnabled = true;
        if (VideoExportButton != null) VideoExportButton.IsEnabled = true;
        if (VideoVolumeBar != null) VideoVolumeBar.Value = display.VolumeSliderValue;
        if (PreviewLabel != null) PreviewLabel.IsVisible = false;
    }

    MediaPlaybackViewModel IAudioVideoPreviewHost.MediaPlayback => MediaPlayback;
    PreviewSessionViewModel IAudioVideoPreviewHost.PreviewSession => PreviewSession;
    VideoClip? IAudioVideoPreviewHost.CurrentPreviewVideoClip { get => currentPreviewVideoClip; set => currentPreviewVideoClip = value; }
    bool IAudioVideoPreviewHost.HasVideoPlayer => FfmpegVideoPlayer != null;
    bool IAudioVideoPreviewHost.VideoPlayerHasMediaLoaded => FfmpegVideoPlayer?.HasMediaLoaded == true;
    bool IAudioVideoPreviewHost.VideoPlayerIsPlaying => FfmpegVideoPlayer?.IsPlaying == true;
    long IAudioVideoPreviewHost.VideoPlayerPositionMs => FfmpegVideoPlayer?.Position ?? 0L;
    long IAudioVideoPreviewHost.VideoPlayerDurationMs => FfmpegVideoPlayer?.Duration ?? 0L;
    int IAudioVideoPreviewHost.VideoPlayerVolume { set { if (FfmpegVideoPlayer != null) FfmpegVideoPlayer.Volume = value; } }
    void IAudioVideoPreviewHost.PostToUi(Action action)
    {
        if (IsWindowClosingOrClosed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsWindowClosingOrClosed) action();
        });
    }
    void IAudioVideoPreviewHost.DispatchMediaPlaybackToUi(Action action)
    {
        if (IsWindowClosingOrClosed) return;
        DispatchMediaPlaybackToUi(() =>
        {
            if (!IsWindowClosingOrClosed) action();
        });
    }
    void IAudioVideoPreviewHost.StatusStripUpdate(string text) => StatusStripUpdate(text);
    void IAudioVideoPreviewHost.LogWarning(string message) => logger.Log(LoggerEvent.Warning, message);
    void IAudioVideoPreviewHost.LogError(string message) => logger.Log(LoggerEvent.Error, message);
    void IAudioVideoPreviewHost.StartVideoTimer() => _ffmpegVideoTimer?.Start();
    void IAudioVideoPreviewHost.StopVideoTimer() { try { _ffmpegVideoTimer?.Stop(); } catch (InvalidOperationException ex) { Logger.Debug($"Failed to stop video timer: {ex.Message}"); } }
    void IAudioVideoPreviewHost.SetVideoProgressBarPermille(double permille) => SetVideoProgressBarPermilleSafe(permille);
    void IAudioVideoPreviewHost.SetVideoFallbackDuration(long durationMs) => FfmpegVideoPlayer?.SetFallbackDuration(durationMs);
    Task<bool> IAudioVideoPreviewHost.TryDisplayFastThumbnailAsync(string filePath, TimeSpan position, CancellationToken token) => FfmpegVideoPlayer != null ? FfmpegVideoPlayer.TryDisplayFastThumbnailAsync(filePath, position, token) : Task.FromResult(false);
    Task<bool> IAudioVideoPreviewHost.OpenVideoPlayerAsync(string filePath, CancellationToken token) => FfmpegVideoPlayer != null ? FfmpegVideoPlayer.OpenAsync(filePath, token) : Task.FromResult(false);
    void IAudioVideoPreviewHost.PlayVideoPlayer() => FfmpegVideoPlayer?.Play();
    void IAudioVideoPreviewHost.PauseVideoPlayer() => FfmpegVideoPlayer?.Pause();
    void IAudioVideoPreviewHost.StopVideoPlayer() => FfmpegVideoPlayer?.Stop();
    void IAudioVideoPreviewHost.SeekVideoPlayer(float ratio) => FfmpegVideoPlayer?.Seek(ratio);
    void IAudioVideoPreviewHost.ResetVideoPlayerMedia(Action onTeardownCompleted) { if (FfmpegVideoPlayer != null) FfmpegVideoPlayer.ResetMedia(onTeardownCompleted); else onTeardownCompleted(); }
    void IAudioVideoPreviewHost.ApplyVideoMetadataUi(VideoMetadataDisplay display) => ApplyVideoMetadataDisplayUi(display);
    void IAudioVideoPreviewHost.SetVideoTransportButtonsEnabled(bool? playEnabled, bool? stopEnabled) { if (IsWindowClosingOrClosed) return; if (playEnabled.HasValue && VideoPlayButton != null) VideoPlayButton.IsEnabled = playEnabled.Value; if (stopEnabled.HasValue && VideoStopButton != null) VideoStopButton.IsEnabled = stopEnabled.Value; }
    void IAudioVideoPreviewHost.ShowVideoFallbackText(string text) { if (IsWindowClosingOrClosed) return; if (TextPreviewBox != null) { TextPreviewBox.Text = text; TextPreviewBox.IsVisible = true; } if (PreviewLabel != null) PreviewLabel.IsVisible = false; }
    CancellationToken IAudioVideoPreviewHost.BeginAsyncPreviewRequest(out long requestId, out long previewVersion) => BeginAsyncPreviewRequest(out requestId, out previewVersion);
    bool IAudioVideoPreviewHost.IsPreviewRequestCurrent(long requestId, long previewVersion, CancellationToken token) => IsPreviewRequestCurrent(requestId, previewVersion, token);
    Task<string?> IAudioVideoPreviewHost.PickExportFolderDialogAsync(string title) => PickExportFolderDialogAsync(title);
}
