#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia;

public sealed partial class ExternalMiddlewareWindow : Window
{
    private readonly bool _autoScanOnOpen;
    private readonly SemaphoreSlim _pcmLoadGate = new(1, 1);

    private AudioPlaybackService? _audioPlaybackService;
    private IPcmAudioPlayer? _pcmWavePreviewPlayer;
    private DispatcherTimer? _audioTimer;
    private DispatcherTimer? _videoTimer;
    private CancellationTokenSource? _audioLoadCts;
    private CancellationTokenSource? _videoLoadCts;
    private string? _windowTempDirectory;
    private string? _loadedAudioStreamKey;
    private bool _isUpdatingAudioSlider;
    private bool _isAudioDragging;
    private long _audioDragSeekGeneration;
    private bool _isUpdatingVideoSlider;
    private bool _isVideoDragging;
    private long _audioGeneration;
    private long _videoGeneration;
    private bool _isClosed;

    public ExternalMiddlewareWindow()
        : this(new ExternalMiddlewareViewModel(), autoScanOnOpen: false)
    {
    }

    public ExternalMiddlewareWindow(ExternalMiddlewareViewModel viewModel, bool autoScanOnOpen = false)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _autoScanOnOpen = autoScanOnOpen;
        InitializeComponent();
        DataContext = ViewModel;

        ViewModel.PickFolderAsync = PickFolderAsync;
        ViewModel.ShowMessageAsync = ShowMessageAsync;
        ViewModel.ShowErrorAsync = ShowErrorAsync;
        ViewModel.OpenFolderInShell = OpenFolderInShell;
        ViewModel.DispatchToUi = action => Dispatcher.UIThread.Post(action);
        ViewModel.RequestClose += OnRequestClose;
        ViewModel.PreviewSelectionChanged += OnPreviewSelectionChanged;

        InitializeMediaControls();
    }

    public ExternalMiddlewareViewModel ViewModel { get; }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (!_autoScanOnOpen || _isClosed)
        {
            return;
        }

        try
        {
            if (ViewModel.ScanCommand.CanExecute(null))
            {
                await ViewModel.ScanCommand.ExecuteAsync();
            }
        }
        catch
        {
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;

        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.PreviewSelectionChanged -= OnPreviewSelectionChanged;
        ViewModel.PickFolderAsync = null;
        ViewModel.ShowMessageAsync = null;
        ViewModel.ShowErrorAsync = null;
        ViewModel.OpenFolderInShell = null;
        ViewModel.DispatchToUi = null;

        CleanupPlaybackAndTempFiles();
        ViewModel.Dispose();
        base.OnClosed(e);
    }

    private void InitializeMediaControls()
    {
        if (AudioSeekSlider != null)
        {
            AudioSeekSlider.AddHandler(Thumb.DragStartedEvent, AudioSeekSlider_DragStarted);
            AudioSeekSlider.AddHandler(Thumb.DragCompletedEvent, AudioSeekSlider_DragCompleted);
        }

        if (VideoSeekSlider != null)
        {
            VideoSeekSlider.AddHandler(Thumb.DragStartedEvent, VideoSeekSlider_DragStarted);
            VideoSeekSlider.AddHandler(Thumb.DragCompletedEvent, VideoSeekSlider_DragCompleted);
        }

        if (ExternalVideoPlayer != null)
        {
            ExternalVideoPlayer.MediaEnded += ExternalVideoPlayer_MediaEnded;
            ExternalVideoPlayer.Volume = ViewModel.VideoVolume;
        }

        _audioTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _audioTimer.Tick += AudioTimer_Tick;

        _videoTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _videoTimer.Tick += VideoTimer_Tick;
    }

    private AudioPlaybackService EnsureAudioPlaybackService()
    {
        if (_audioPlaybackService != null)
        {
            return _audioPlaybackService;
        }

        var factories = AudioPlaybackService.CreateDefaultFactories(
            getOrCreatePcmPlayer: () => _pcmWavePreviewPlayer ??= PlatformAudioBackendFactory.Default.TryCreatePcmPlayer(
                msg => Logger.Warning($"External middleware audio preview: {msg}")),
            pcmLoadGate: _pcmLoadGate,
            createFFmpegPlayer: CreateAudioMediaPlayer,
            log: msg => Logger.Warning($"External middleware audio preview: {msg}"));

        var service = new AudioPlaybackService(
            factories,
            dispatchToUi: action => Dispatcher.UIThread.Post(action),
            log: msg => Logger.Warning($"External middleware audio preview: {msg}"));
        service.SetVolume(ViewModel.AudioVolume);
        service.PlaybackEnded += AudioPlaybackService_PlaybackEnded;
        _audioPlaybackService = service;
        return service;
    }

    private FFmpegMediaPlayer? CreateAudioMediaPlayer()
    {
        try
        {
            return new FFmpegMediaPlayer(
                action => Dispatcher.UIThread.Post(action),
                (sr, ch) => PlatformAudioBackendFactory.Default.TryCreateStreamingPlayer(
                    sr,
                    ch,
                    msg => Logger.Warning($"External middleware audio stream sink: {msg}")));
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to create FFmpeg audio player: {ex.Message}");
            return null;
        }
    }

    private string EnsureWindowTempDirectory()
    {
        if (string.IsNullOrWhiteSpace(_windowTempDirectory))
        {
            _windowTempDirectory = Path.Combine(
                Path.GetTempPath(),
                "AssetStudio_ExtMedia_" + Guid.NewGuid().ToString("N"));
        }

        Directory.CreateDirectory(_windowTempDirectory);
        return _windowTempDirectory;
    }

    private void OnPreviewSelectionChanged()
    {
        ResetAudioPlayback();
        ResetVideoPlayback(releaseTemporaryFile: true);
    }

    private void OnRequestClose()
    {
        Close();
    }

    #region Audio Preview Playback

    private async void AudioPlayPauseButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            await ToggleAudioPlayPauseAsync();
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Audio preview error: {ex.Message}";
        }
    }

    private void AudioStopButton_Click(object? sender, RoutedEventArgs e)
    {
        StopAudioPlayback();
    }

    private void AudioVolumeSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int vol = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        ViewModel.AudioVolume = vol;
        _audioPlaybackService?.SetVolume(vol);
    }

    private void AudioSeekSlider_DragStarted(object? sender, EventArgs e)
    {
        _isAudioDragging = true;
        var service = _audioPlaybackService;
        if (service != null && service.DurationMs > 0 && AudioSeekSlider != null)
        {
            long targetMs = Math.Clamp(
                (long)Math.Round(service.DurationMs * (AudioSeekSlider.Value / 1000.0)),
                0L,
                service.DurationMs);
            _audioDragSeekGeneration = service.BeginUserSeek(targetMs);
        }
    }

    private void AudioSeekSlider_DragCompleted(object? sender, EventArgs e)
    {
        _isAudioDragging = false;
        long dragGen = _audioDragSeekGeneration;
        _audioDragSeekGeneration = 0L;

        var service = _audioPlaybackService;
        if (service == null || service.DurationMs <= 0 || AudioSeekSlider == null)
        {
            if (dragGen != 0L)
            {
                service?.CancelUserSeek(dragGen);
            }

            return;
        }

        long targetMs = Math.Clamp(
            (long)Math.Round(service.DurationMs * (AudioSeekSlider.Value / 1000.0)),
            0L,
            service.DurationMs);
        ViewModel.AudioPositionSeconds = targetMs / 1000.0;
        try
        {
            service.Seek(targetMs);
        }
        catch
        {
        }
    }

    private void AudioSeekSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingAudioSlider)
        {
            return;
        }

        var service = _audioPlaybackService;
        if (service == null || service.DurationMs <= 0)
        {
            return;
        }

        long targetMs = Math.Clamp(
            (long)Math.Round(service.DurationMs * (e.NewValue / 1000.0)),
            0L,
            service.DurationMs);
        ViewModel.AudioPositionSeconds = targetMs / 1000.0;

        if (_isAudioDragging)
        {
            _audioDragSeekGeneration = service.BeginUserSeek(targetMs);
        }
        else
        {
            try
            {
                service.Seek(targetMs);
            }
            catch
            {
            }
        }
    }

    private void AudioTimer_Tick(object? sender, EventArgs e)
    {
        var service = _audioPlaybackService;
        if (service == null)
        {
            return;
        }

        var snapshot = service.Poll();
        if (!snapshot.HasBackend)
        {
            return;
        }

        if (snapshot.IsEnded)
        {
            StopAudioPlayback();
            return;
        }

        if (!_isAudioDragging)
        {
            double posSec = snapshot.PositionMs / 1000.0;
            double? durSec = snapshot.DurationMs > 0 ? snapshot.DurationMs / 1000.0 : null;
            ViewModel.UpdateAudioPlaybackState(snapshot.IsPlaying, !snapshot.IsPlaying && ViewModel.IsAudioPaused, posSec, durSec);

            if (AudioSeekSlider != null && snapshot.DurationMs > 0)
            {
                SetAudioSliderSafe(Math.Clamp((double)snapshot.PositionMs / snapshot.DurationMs * 1000.0, 0.0, 1000.0));
            }
        }
    }

    private void AudioPlaybackService_PlaybackEnded(object? sender, EventArgs e)
    {
        StopAudioPlayback();
    }

    private async Task ToggleAudioPlayPauseAsync()
    {
        var service = _audioPlaybackService;
        string? currentKey = BuildCurrentAudioStreamKey();

        if (service != null
            && service.HasActiveBackend
            && !string.IsNullOrEmpty(currentKey)
            && string.Equals(_loadedAudioStreamKey, currentKey, StringComparison.Ordinal)
            && (ViewModel.IsAudioPlaying || ViewModel.IsAudioPaused))
        {
            if (service.IsPlaying)
            {
                service.Pause();
                _audioTimer?.Stop();
                ViewModel.UpdateAudioPlaybackState(isPlaying: false, isPaused: true, ViewModel.AudioPositionSeconds);
            }
            else
            {
                service.SetVolume(ViewModel.AudioVolume);
                service.Resume();
                _audioTimer?.Start();
                ViewModel.UpdateAudioPlaybackState(isPlaying: true, isPaused: false, ViewModel.AudioPositionSeconds);
            }

            return;
        }

        await StartAudioPreviewPlaybackAsync();
    }

    private async Task StartAudioPreviewPlaybackAsync()
    {
        string? streamKey = BuildCurrentAudioStreamKey();
        if (string.IsNullOrEmpty(streamKey))
        {
            return;
        }

        long gen = Interlocked.Increment(ref _audioGeneration);
        CancelCts(ref _audioLoadCts);
        var loadCts = new CancellationTokenSource();
        _audioLoadCts = loadCts;
        var token = loadCts.Token;

        SetAudioButtonsEnabled(false);
        try
        {
            var service = EnsureAudioPlaybackService();
            if (!service.IsLoaded(streamKey))
            {
                var prepared = await ViewModel.PrepareAudioPreviewAsync(token);
                if (_isClosed || token.IsCancellationRequested || gen != Volatile.Read(ref _audioGeneration))
                {
                    return;
                }

                if (!prepared.Success || prepared.WavBytes == null || prepared.WavBytes.Length == 0)
                {
                    return;
                }

                byte[] payloadBytes = prepared.WavBytes;
                string suggestedExt = prepared.SuggestedExtension;
                long durationMs = prepared.PreviewDurationSeconds > 0d
                    ? (long)Math.Round(prepared.PreviewDurationSeconds * 1000.0)
                    : 0L;
                string desc = prepared.SummaryText;
                bool isLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

                var loadResult = await service.LoadAsync(streamKey, ct =>
                {
                    if (string.Equals(suggestedExt, ".wav", StringComparison.OrdinalIgnoreCase))
                    {
                        long wavDur = AudioPreviewPreparer.TryGetWaveDurationMs(payloadBytes);
                        long finalDur = wavDur > 0 ? wavDur : durationMs;
                        return new AudioPreviewSource(payloadBytes, ".wav", finalDur, desc);
                    }

                    return AudioPreviewPreparer.PrepareRawAudioData(
                        payloadBytes,
                        suggestedExt,
                        durationMs,
                        isLinux,
                        preferTranscode: false,
                        cancellationToken: ct);
                });

                if (_isClosed || token.IsCancellationRequested || gen != Volatile.Read(ref _audioGeneration) || loadResult.Status == AudioPreviewResultStatus.Cancelled)
                {
                    return;
                }

                if (!loadResult.IsSuccess)
                {
                    ViewModel.StatusText = string.IsNullOrWhiteSpace(loadResult.Message)
                        ? "Audio preview backend could not load decoded audio."
                        : loadResult.Message;
                    return;
                }

                _loadedAudioStreamKey = streamKey;
            }

            service.SetVolume(ViewModel.AudioVolume);
            var playResult = await service.PlayFromStartAsync();
            if (_isClosed || token.IsCancellationRequested || gen != Volatile.Read(ref _audioGeneration) || playResult.Status == AudioPreviewResultStatus.Cancelled)
            {
                return;
            }

            if (!playResult.IsSuccess)
            {
                ViewModel.StatusText = string.IsNullOrWhiteSpace(playResult.Message)
                    ? "Failed to start audio playback."
                    : playResult.Message;
                return;
            }

            double finalDurationSec = service.DurationMs > 0
                ? service.DurationMs / 1000.0
                : ViewModel.AudioDurationSeconds;
            SetAudioSliderSafe(0);
            ViewModel.UpdateAudioPlaybackState(isPlaying: true, isPaused: false, 0d, finalDurationSec);
            _audioTimer?.Start();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!_isClosed)
            {
                SetAudioButtonsEnabled(ViewModel.CanPlaySelectedStream);
            }
        }
    }

    private void StopAudioPlayback()
    {
        _isAudioDragging = false;
        _audioDragSeekGeneration = 0L;
        _audioTimer?.Stop();
        try
        {
            _audioPlaybackService?.Stop();
        }
        catch
        {
        }

        SetAudioSliderSafe(0);
        ViewModel.ResetAudioPlaybackState();
    }

    private void ResetAudioPlayback()
    {
        Interlocked.Increment(ref _audioGeneration);
        CancelCts(ref _audioLoadCts);
        _loadedAudioStreamKey = null;
        _isAudioDragging = false;
        _audioDragSeekGeneration = 0L;
        _audioTimer?.Stop();
        try
        {
            _audioPlaybackService?.Reset();
        }
        catch
        {
        }

        SetAudioSliderSafe(0);
        ViewModel.ResetAudioPlaybackState();
    }

    private string? BuildCurrentAudioStreamKey()
    {
        var res = ViewModel.SelectedResource;
        var stream = ViewModel.SelectedStream;
        if (res == null || stream == null)
        {
            return null;
        }

        return $"{res.Descriptor.FilePath}|{stream.StreamId}";
    }

    private void SetAudioSliderSafe(double value)
    {
        if (AudioSeekSlider == null)
        {
            return;
        }

        _isUpdatingAudioSlider = true;
        try
        {
            AudioSeekSlider.Value = value;
        }
        finally
        {
            _isUpdatingAudioSlider = false;
        }
    }

    private void SetAudioButtonsEnabled(bool enabled)
    {
        if (AudioPlayPauseButton != null) AudioPlayPauseButton.IsEnabled = enabled;
        if (AudioStopButton != null) AudioStopButton.IsEnabled = enabled;
    }

    #endregion

    #region Video Preview Playback

    private async void VideoPlayPauseButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            await ToggleVideoPlayPauseAsync();
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Video preview error: {ex.Message}";
        }
    }

    private async void VideoPrepareButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            await EnsureVideoPreviewPreparedAndOpenedAsync(autoPlay: false);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Video preview preparation error: {ex.Message}";
        }
    }

    private void VideoStopButton_Click(object? sender, RoutedEventArgs e)
    {
        StopVideoPlayback();
    }

    private void VideoVolumeSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int vol = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        ViewModel.VideoVolume = vol;
        if (ExternalVideoPlayer != null)
        {
            ExternalVideoPlayer.Volume = vol;
        }
    }

    private void VideoSeekSlider_DragStarted(object? sender, EventArgs e)
    {
        _isVideoDragging = true;
    }

    private void VideoSeekSlider_DragCompleted(object? sender, EventArgs e)
    {
        _isVideoDragging = false;
        if (ExternalVideoPlayer == null || !ExternalVideoPlayer.HasMediaLoaded || VideoSeekSlider == null)
        {
            return;
        }

        float pct = (float)Math.Clamp(VideoSeekSlider.Value / 1000.0, 0.0, 1.0);
        ExternalVideoPlayer.Seek(pct);
    }

    private void VideoSeekSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingVideoSlider || ExternalVideoPlayer == null || !ExternalVideoPlayer.HasMediaLoaded)
        {
            return;
        }

        double durationSec = ExternalVideoPlayer.Duration > 0
            ? ExternalVideoPlayer.Duration / 1000.0
            : ViewModel.VideoDurationSeconds;
        if (durationSec > 0d)
        {
            ViewModel.VideoPositionSeconds = Math.Clamp(durationSec * (e.NewValue / 1000.0), 0d, durationSec);
        }

        if (!_isVideoDragging)
        {
            float pct = (float)Math.Clamp(e.NewValue / 1000.0, 0.0, 1.0);
            ExternalVideoPlayer.Seek(pct);
        }
    }

    private void VideoTimer_Tick(object? sender, EventArgs e)
    {
        var player = ExternalVideoPlayer;
        if (player == null || !player.HasMediaLoaded)
        {
            return;
        }

        long durationMs = player.Duration;
        long posMs = player.Position;
        double durationSec = durationMs > 0 ? durationMs / 1000.0 : ViewModel.VideoDurationSeconds;
        double posSec = Math.Max(0d, posMs / 1000.0);

        if (!_isVideoDragging)
        {
            ViewModel.UpdateVideoPlaybackState(
                player.IsPlaying,
                !player.IsPlaying && ViewModel.IsVideoPaused,
                posSec,
                durationSec > 0d ? durationSec : null);

            if (durationSec > 0d)
            {
                SetVideoSliderSafe(Math.Clamp(posSec / durationSec * 1000.0, 0.0, 1000.0));
            }
        }
    }

    private void ExternalVideoPlayer_MediaEnded(object? sender, EventArgs e)
    {
        StopVideoPlayback();
    }

    private async Task ToggleVideoPlayPauseAsync()
    {
        var player = ExternalVideoPlayer;
        if (player == null)
        {
            return;
        }

        if (player.IsPlaying)
        {
            player.Pause();
            _videoTimer?.Stop();
            ViewModel.UpdateVideoPlaybackState(isPlaying: false, isPaused: true, ViewModel.VideoPositionSeconds);
            return;
        }

        bool hasLoaded = player.HasMediaLoaded
            && !string.IsNullOrWhiteSpace(ViewModel.ActiveVideoPreviewPath)
            && string.Equals(player.CurrentMediaPath, ViewModel.ActiveVideoPreviewPath, StringComparison.OrdinalIgnoreCase);

        if (!hasLoaded)
        {
            await EnsureVideoPreviewPreparedAndOpenedAsync(autoPlay: true);
            return;
        }

        player.Volume = ViewModel.VideoVolume;
        player.Play();
        _videoTimer?.Start();
        ViewModel.UpdateVideoPlaybackState(isPlaying: true, isPaused: false, ViewModel.VideoPositionSeconds);
    }

    private async Task<bool> EnsureVideoPreviewPreparedAndOpenedAsync(bool autoPlay)
    {
        var player = ExternalVideoPlayer;
        if (player == null || !ViewModel.CanPreviewVideo)
        {
            return false;
        }

        long gen = Interlocked.Increment(ref _videoGeneration);
        CancelCts(ref _videoLoadCts);
        var loadCts = new CancellationTokenSource();
        _videoLoadCts = loadCts;
        var token = loadCts.Token;

        SetVideoButtonsEnabled(false);
        try
        {
            string? previousTempPath = ViewModel.ActiveVideoPreviewIsTemporary ? ViewModel.ActiveVideoPreviewPath : null;
            if (!string.IsNullOrWhiteSpace(previousTempPath))
            {
                player.ResetMedia(() => ViewModel.ReleaseTempPreviewPath(previousTempPath));
            }

            var prepared = await ViewModel.PrepareVideoPreviewAsync(EnsureWindowTempDirectory(), token);
            if (_isClosed || token.IsCancellationRequested || gen != Volatile.Read(ref _videoGeneration))
            {
                if (prepared.IsTemporaryFile)
                {
                    ViewModel.ReleaseTempPreviewPath(prepared.PreviewFilePath);
                }

                return false;
            }

            if (!prepared.Success || string.IsNullOrWhiteSpace(prepared.PreviewFilePath))
            {
                return false;
            }

            bool opened = await player.OpenAsync(prepared.PreviewFilePath, token);
            if (_isClosed || token.IsCancellationRequested || gen != Volatile.Read(ref _videoGeneration))
            {
                player.ResetMedia(() =>
                {
                    if (prepared.IsTemporaryFile)
                    {
                        ViewModel.ReleaseTempPreviewPath(prepared.PreviewFilePath);
                    }
                });
                return false;
            }

            if (!opened || !player.HasMediaLoaded)
            {
                ViewModel.StatusText = prepared.IsTemporaryFile
                    ? $"Demuxed USM track '{prepared.TrackId}' to temp file, but FFmpeg could not decode this raw elementary stream directly."
                    : $"FFmpeg could not open '{Path.GetFileName(prepared.PreviewFilePath)}' for video playback.";
                return false;
            }

            player.Volume = ViewModel.VideoVolume;
            long durationMs = player.Duration;
            double durationSec = durationMs > 0 ? durationMs / 1000.0 : ViewModel.VideoDurationSeconds;
            if (durationMs <= 0 && durationSec > 0d)
            {
                player.SetFallbackDuration((long)Math.Round(durationSec * 1000.0));
            }

            SetVideoSliderSafe(0);
            if (autoPlay)
            {
                player.Play();
                _videoTimer?.Start();
                ViewModel.UpdateVideoPlaybackState(isPlaying: true, isPaused: false, 0d, durationSec > 0d ? durationSec : null);
            }
            else
            {
                ViewModel.UpdateVideoPlaybackState(isPlaying: false, isPaused: false, 0d, durationSec > 0d ? durationSec : null);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (!_isClosed)
            {
                SetVideoButtonsEnabled(ViewModel.CanPreviewVideo);
            }
        }
    }

    private void StopVideoPlayback()
    {
        _isVideoDragging = false;
        _videoTimer?.Stop();
        try
        {
            ExternalVideoPlayer?.Stop();
        }
        catch
        {
        }

        SetVideoSliderSafe(0);
        ViewModel.ResetVideoPlaybackState(clearActivePath: false);
    }

    private void ResetVideoPlayback(bool releaseTemporaryFile)
    {
        Interlocked.Increment(ref _videoGeneration);
        CancelCts(ref _videoLoadCts);
        _isVideoDragging = false;
        _videoTimer?.Stop();

        string? tempPath = releaseTemporaryFile && ViewModel.ActiveVideoPreviewIsTemporary
            ? ViewModel.ActiveVideoPreviewPath
            : null;

        SetVideoSliderSafe(0);
        ViewModel.ResetVideoPlaybackState(clearActivePath: releaseTemporaryFile);

        var player = ExternalVideoPlayer;
        if (player != null)
        {
            try
            {
                player.ResetMedia(() =>
                {
                    if (!string.IsNullOrWhiteSpace(tempPath))
                    {
                        ViewModel.ReleaseTempPreviewPath(tempPath);
                    }
                });
            }
            catch
            {
                if (!string.IsNullOrWhiteSpace(tempPath))
                {
                    ViewModel.ReleaseTempPreviewPath(tempPath);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(tempPath))
        {
            ViewModel.ReleaseTempPreviewPath(tempPath);
        }
    }

    private void SetVideoSliderSafe(double value)
    {
        if (VideoSeekSlider == null)
        {
            return;
        }

        _isUpdatingVideoSlider = true;
        try
        {
            VideoSeekSlider.Value = value;
        }
        finally
        {
            _isUpdatingVideoSlider = false;
        }
    }

    private void SetVideoButtonsEnabled(bool enabled)
    {
        if (VideoPlayPauseButton != null) VideoPlayPauseButton.IsEnabled = enabled;
        if (VideoStopButton != null) VideoStopButton.IsEnabled = enabled;
        if (VideoPrepareButton != null) VideoPrepareButton.IsEnabled = enabled;
    }

    #endregion

    private void CleanupPlaybackAndTempFiles()
    {
        Interlocked.Increment(ref _audioGeneration);
        Interlocked.Increment(ref _videoGeneration);
        CancelCts(ref _audioLoadCts);
        CancelCts(ref _videoLoadCts);

        if (_audioTimer != null)
        {
            _audioTimer.Stop();
            _audioTimer.Tick -= AudioTimer_Tick;
            _audioTimer = null;
        }

        if (_videoTimer != null)
        {
            _videoTimer.Stop();
            _videoTimer.Tick -= VideoTimer_Tick;
            _videoTimer = null;
        }

        if (_audioPlaybackService != null)
        {
            _audioPlaybackService.PlaybackEnded -= AudioPlaybackService_PlaybackEnded;
            _audioPlaybackService.Dispose();
            _audioPlaybackService = null;
        }

        if (_pcmWavePreviewPlayer != null)
        {
            try
            {
                _pcmWavePreviewPlayer.Dispose();
            }
            catch
            {
            }

            _pcmWavePreviewPlayer = null;
        }

        _pcmLoadGate.Dispose();

        string? tempDirToRemove = _windowTempDirectory;
        _windowTempDirectory = null;

        if (ExternalVideoPlayer != null)
        {
            ExternalVideoPlayer.MediaEnded -= ExternalVideoPlayer_MediaEnded;
            try
            {
                ExternalVideoPlayer.ResetMedia(() => TryDeleteTempDirectory(tempDirToRemove));
            }
            catch
            {
                TryDeleteTempDirectory(tempDirToRemove);
            }
        }
        else
        {
            TryDeleteTempDirectory(tempDirToRemove);
        }
    }

    private static void CancelCts(ref CancellationTokenSource? cts)
    {
        var previous = Interlocked.Exchange(ref cts, null);
        if (previous == null)
        {
            return;
        }

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            previous.Dispose();
        }
    }

    private static void TryDeleteTempDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return;
        }

        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private async Task<string?> PickFolderAsync(string title, string? suggestedDirectory)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetStartFolderAsync(topLevel, suggestedDirectory)
        });

        return folders != null && folders.Count > 0 ? folders[0].Path.LocalPath : null;
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var vm = MessageBoxViewModel.CreateOk(message, title);
        await MessageBox.ShowDialogAsync(this, vm);
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        var vm = MessageBoxViewModel.CreateOk(message, title);
        await MessageBox.ShowDialogAsync(this, vm);
    }

    private static void OpenFolderInShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private static async Task<IStorageFolder?> TryGetStartFolderAsync(TopLevel topLevel, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return null;
        }

        try
        {
            string absolute = Path.GetFullPath(path).Replace('\\', '/');
            if (!absolute.StartsWith("/", StringComparison.Ordinal))
            {
                absolute = "/" + absolute;
            }

            return await topLevel.StorageProvider.TryGetFolderFromPathAsync(new Uri("file://" + absolute));
        }
        catch
        {
            return null;
        }
    }
}
