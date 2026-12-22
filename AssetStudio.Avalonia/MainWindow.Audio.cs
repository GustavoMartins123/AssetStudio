#nullable enable
using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.Services.Preview;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private const int AudioTimerIntervalMs = 50;
    private DispatcherTimer? _audioTimer;
    private bool _audioProgressHandlersAttached;
    private bool _isUpdatingAudioProgress;

    private AudioClip? currentPreviewAudioClip { get => AudioVideoPreview.CurrentAudioClip; set => AudioVideoPreview.CurrentAudioClip = value; }
    private FFmpegMediaPlayer? _audioMediaPlayer { get => AudioVideoPreview.WarmAudioMediaPlayer; set => AudioVideoPreview.WarmAudioMediaPlayer = value; }
    private IPcmAudioPlayer? _pcmWavePreviewPlayer { get => AudioVideoPreview.PcmWavePreviewPlayer; set => AudioVideoPreview.PcmWavePreviewPlayer = value; }
    private AudioPlaybackService? _audioPlaybackService { get => AudioVideoPreview.ActiveAudioPlaybackService; set => AudioVideoPreview.ActiveAudioPlaybackService = value; }

    private void InitializeAudio()
    {
        EnsureAudioProgressHandlersAttached();
        EnsureAudioPlaybackService();
        if (_audioTimer == null) { _audioTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(AudioTimerIntervalMs) }; _audioTimer.Tick += AudioTimer_Tick; }
        else if (_audioTimer.Interval != TimeSpan.FromMilliseconds(AudioTimerIntervalMs)) _audioTimer.Interval = TimeSpan.FromMilliseconds(AudioTimerIntervalMs);
    }

    private void EnsureAudioProgressHandlersAttached()
    {
        if (_audioProgressHandlersAttached || AudioProgressBar == null) return;
        AudioProgressBar.AddHandler(global::Avalonia.Controls.Primitives.Thumb.DragStartedEvent, AudioProgressBar_DragStarted);
        AudioProgressBar.AddHandler(global::Avalonia.Controls.Primitives.Thumb.DragCompletedEvent, AudioProgressBar_DragCompleted);
        _audioProgressHandlersAttached = true;
    }

    private AudioPlaybackService EnsureAudioPlaybackService() => AudioVideoPreview.EnsureAudioPlaybackService();
    private FFmpegMediaPlayer CreateAudioMediaPlayer() => AudioVideoPreview.CreateAudioMediaPlayer();
    private void AudioTimer_Tick(object? sender, EventArgs e) => AudioVideoPreview.TickAudio();
    private void AudioReset(bool recreateAudioPlayer = true) => AudioVideoPreview.AudioReset(recreateAudioPlayer);
    private Task ExecuteAudioPlayPauseAsync() => AudioVideoPreview.ExecuteAudioPlayPauseAsync();
    private Task ExecuteAudioPlayAsync() => AudioVideoPreview.ExecuteAudioPlayAsync();
    private void ExecuteAudioPause() => AudioVideoPreview.ExecuteAudioPause();
    private void AudioStop() => AudioVideoPreview.AudioStop();
    private void AudioProgressBar_DragStarted(object? sender, EventArgs e) => AudioVideoPreview.OnAudioDragStarted(AudioProgressBar?.Value);
    private void AudioProgressBar_DragCompleted(object? sender, EventArgs e) => AudioVideoPreview.OnAudioDragCompleted(AudioProgressBar?.Value);
    private void AudioVolumeBar_ValueChanged(object? sender, global::Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e) => AudioVideoPreview.OnAudioVolumeChanged(AudioVolumeBar.Value);
    private void AudioProgressBar_ValueChanged(object? sender, global::Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e) { if (!_isUpdatingAudioProgress) AudioVideoPreview.OnAudioProgressChanged(AudioProgressBar.Value); }
    private void PreviewAudioClip(AssetItem assetItem, AudioClip m_AudioClip) => AudioVideoPreview.PreviewAudioClip(m_AudioClip);

    private void PreviewExternalAudioFile(
        AssetItem? assetItem, string title, string filePath, string extension, double durationSeconds,
        string metadataSummary, string infoText, string statusText)
    {
        if (IsWindowClosingOrClosed) return;
        HidePreviewSurfaces(clearInfo: true);
        AudioVideoPreview.PreviewExternalAudioFile(assetItem, title, filePath, extension, durationSeconds, metadataSummary, infoText, statusText);
    }

    private void SetAudioProgressBarPermilleSafe(double permille)
    {
        if (AudioProgressBar == null) return;
        _isUpdatingAudioProgress = true;
        try { AudioProgressBar.Value = permille; } finally { _isUpdatingAudioProgress = false; }
    }

    void IAudioVideoPreviewHost.EnsureAudioProgressHandlersAttached() => EnsureAudioProgressHandlersAttached();
    void IAudioVideoPreviewHost.StartAudioTimer() => _audioTimer?.Start();
    void IAudioVideoPreviewHost.StopAudioTimer() { try { _audioTimer?.Stop(); } catch { } }
    void IAudioVideoPreviewHost.SetAudioProgressBarPermille(double permille) => SetAudioProgressBarPermilleSafe(permille);
    void IAudioVideoPreviewHost.SetAudioPlayButtonEnabled(bool enabled) { if (AudioPlayButton != null) AudioPlayButton.IsEnabled = enabled; }
}
