#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.Avalonia.ViewModels;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia.Services.Preview;

internal sealed record VideoMetadataDisplay(
    string ResolutionText,
    string FrameRateText,
    string FormatText,
    string AudioText,
    bool AudioHasPlayableTrack,
    int VolumeSliderValue,
    bool HideTextAndImageBoxes);

internal sealed class ActiveVideoPreviewSource
{
    public required string AssetIdKey { get; init; }
    public required string Title { get; init; }
    public required string ExportBaseName { get; init; }
    public required string Extension { get; init; }
    public required string KindDisplayName { get; init; }
    public VideoClip? VideoClip { get; init; }
    public byte[]? RawVideoBytes { get; init; }
    public string? DirectFilePath { get; init; }
    public long PathId { get; init; }
}

internal interface IAudioVideoPreviewHost
{
    MediaPlaybackViewModel MediaPlayback { get; }
    PreviewSessionViewModel PreviewSession { get; }
    VideoClip? CurrentPreviewVideoClip { get; set; }

    bool HasVideoPlayer { get; }
    bool VideoPlayerHasMediaLoaded { get; }
    bool VideoPlayerIsPlaying { get; }
    long VideoPlayerPositionMs { get; }
    long VideoPlayerDurationMs { get; }
    int VideoPlayerVolume { set; }

    void PostToUi(Action action);
    void DispatchMediaPlaybackToUi(Action action);
    void StatusStripUpdate(string text);
    void LogWarning(string message);
    void LogError(string message);

    void EnsureAudioProgressHandlersAttached();
    void StartAudioTimer();
    void StopAudioTimer();
    void SetAudioProgressBarPermille(double permille);
    void SetAudioPlayButtonEnabled(bool enabled);

    void StartVideoTimer();
    void StopVideoTimer();
    void SetVideoProgressBarPermille(double permille);
    void SetVideoFallbackDuration(long durationMs);
    Task<bool> TryDisplayFastThumbnailAsync(string filePath, TimeSpan position, CancellationToken token)
        => Task.FromResult(false);
    Task<bool> OpenVideoPlayerAsync(string filePath, CancellationToken token);
    void PlayVideoPlayer();
    void PauseVideoPlayer();
    void StopVideoPlayer();
    void SeekVideoPlayer(float ratio);
    void ResetVideoPlayerMedia(Action onTeardownCompleted);
    void ApplyVideoMetadataUi(VideoMetadataDisplay display);
    void SetVideoTransportButtonsEnabled(bool? playEnabled, bool? stopEnabled);
    void ShowVideoFallbackText(string text);
    CancellationToken BeginAsyncPreviewRequest(out long requestId, out long previewVersion);
    bool IsPreviewRequestCurrent(long requestId, long previewVersion, CancellationToken token);
    Task<string?> PickExportFolderDialogAsync(string title);
}

internal sealed class AudioVideoPreviewCoordinator : IDisposable
{
    private readonly IAudioVideoPreviewHost _host;
    private readonly VideoPreviewSessionCoordinator _videoPreviewCoordinator;
    private readonly SemaphoreSlim _pcmWaveLoadGate = new(1, 1);
    private readonly object _videoSessionCtsLock = new();
    private int _disposed;

    private AudioClip? _currentAudioClip;
    private AudioPreviewSource? _directAudioPreviewSource;
    private string? _directAudioAssetId;
    private string? _directAudioTitle;
    private FFmpegMediaPlayer? _audioMediaPlayer;
    private IPcmAudioPlayer? _pcmWavePreviewPlayer;
    private AudioPlaybackService? _audioPlaybackService;
    private bool _isAudioDragging;
    private long _audioDragSeekGeneration;

    private sealed class SessionCtsHolder
    {
        public readonly CancellationTokenSource Cts = new();
        private int _refs = 1;

        public bool TryAddRef()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refs);
                if (current <= 0 || Cts.IsCancellationRequested)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refs) == 0)
            {
                DisposeVideoCtsQuietly(Cts);
            }
        }
    }

    private ActiveVideoPreviewSource? _currentVideoPreviewSource;
    private string? _currentTempVideoPath;
    private string? _currentTempVideoAssetId;
    private bool _currentTempVideoIsOwned;
    private SessionCtsHolder? _videoSessionCtsHolder;
    private readonly Dictionary<CancellationTokenSource, SessionCtsHolder> _linkedCtsParents = new(ReferenceEqualityComparer.Instance);
    private CancellationTokenSource? _videoPreviewLoadCts;
    private CancellationTokenSource? _videoThumbnailDelayCts;
    private CancellationTokenSource? _videoLoopReopenCts;
    private Task<bool>? _activeVideoLoadTask;
    private long _activeVideoLoadSessionId = -1;
    private long _autoPlayRequestedSessionId = -1;
    private long _videoSessionCounter;
    private bool _isVideoDragging;
    private bool _videoHasExplicitSeekPosition;
    private bool _hasStartedVideoPreview;
    private bool _staleTempCleanupDeferred;
    private bool _staleTempCleanupStarted;
    private long _videoLengthMs;

    public AudioVideoPreviewCoordinator(IAudioVideoPreviewHost host, VideoPlayerTeardownQueue teardownQueue)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _videoPreviewCoordinator = new VideoPreviewSessionCoordinator(
            teardownQueue: teardownQueue ?? throw new ArgumentNullException(nameof(teardownQueue)));
    }

    public AudioClip? CurrentAudioClip
    {
        get => _currentAudioClip;
        set
        {
            _currentAudioClip = value;
            if (value != null)
            {
                _directAudioPreviewSource = null;
                _directAudioAssetId = null;
                _directAudioTitle = null;
            }
        }
    }

    public FFmpegMediaPlayer? WarmAudioMediaPlayer
    {
        get => _audioMediaPlayer;
        set => _audioMediaPlayer = value;
    }

    public IPcmAudioPlayer? PcmWavePreviewPlayer
    {
        get => _pcmWavePreviewPlayer;
        set => _pcmWavePreviewPlayer = value;
    }

    public AudioPlaybackService? ActiveAudioPlaybackService
    {
        get => _audioPlaybackService;
        set => _audioPlaybackService = value;
    }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public Func<ExecutionContextToken>? ExecutionContextReader { get; set; }

    private ExecutionContextToken CaptureExecutionContext()
        => ExecutionContextReader?.Invoke() ?? ExecutionContextToken.Empty;

    private bool IsCapturedContextCurrent(ExecutionContextToken captured, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        var reader = ExecutionContextReader;
        if (reader == null || captured.IsEmpty)
        {
            return true;
        }

        return captured.HasTab
            ? ExecutionContextValidator.IsTabCurrent(captured, reader, cancellationToken)
            : ExecutionContextValidator.IsSessionCurrent(captured, reader, cancellationToken);
    }

    public CancellationTokenSource? VideoPreviewLoadCts
    {
        get => Volatile.Read(ref _videoPreviewLoadCts);
        set
        {
            var previous = Interlocked.Exchange(ref _videoPreviewLoadCts, value);
            if (previous != null && !ReferenceEquals(previous, value))
            {
                CancelVideoCtsOnly(previous);
            }
        }
    }

    public AudioPlaybackService EnsureAudioPlaybackService()
    {
        _host.EnsureAudioProgressHandlersAttached();
        if (_audioPlaybackService != null)
        {
            return _audioPlaybackService;
        }

        var factories = AudioPlaybackService.CreateDefaultFactories(
            getOrCreatePcmPlayer: () => _pcmWavePreviewPlayer ??= PlatformAudioBackendFactory.Default.TryCreatePcmPlayer(
                message => _host.LogWarning(message)),
            pcmLoadGate: _pcmWaveLoadGate,
            createFFmpegPlayer: ConsumeOrCreateAudioMediaPlayer,
            log: message => _host.LogWarning(message));

        var service = new AudioPlaybackService(
            factories,
            dispatchToUi: _host.DispatchMediaPlaybackToUi,
            log: message => _host.LogWarning(message));
        service.SetVolume(_host.MediaPlayback.IsMuted ? 0 : _host.MediaPlayback.AudioVolume);
        service.PlaybackEnded += OnAudioPlaybackServiceEnded;
        _audioPlaybackService = service;
        return service;
    }

    public FFmpegMediaPlayer CreateAudioMediaPlayer()
    {
        return new FFmpegMediaPlayer(
            action => _host.PostToUi(action),
            (sr, ch) => PlatformAudioBackendFactory.Default.TryCreateStreamingPlayer(
                sr,
                ch,
                message => _host.LogWarning(message)));
    }

    private FFmpegMediaPlayer? ConsumeOrCreateAudioMediaPlayer()
    {
        var warmPlayer = Interlocked.Exchange(ref _audioMediaPlayer, null);
        if (warmPlayer != null)
        {
            return warmPlayer;
        }

        try
        {
            return CreateAudioMediaPlayer();
        }
        catch (Exception ex)
        {
            _host.LogError($"Failed to initialize FFmpeg audio player: {ex.Message}");
            return null;
        }
    }

    public void TickAudio()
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
            HandleAudioPlaybackEnded();
            return;
        }

        if (!_isAudioDragging)
        {
            if (snapshot.DurationMs > 0)
            {
                _host.MediaPlayback.UpdatePosition(snapshot.PositionMs / 1000.0, snapshot.DurationMs / 1000.0);
                _host.SetAudioProgressBarPermille(_host.MediaPlayback.ProgressPermille);
            }
            else
            {
                _host.MediaPlayback.UpdatePosition(snapshot.PositionMs / 1000.0);
            }
        }

        if (snapshot.IsPlaying && !_host.MediaPlayback.IsPlaying)
        {
            _host.MediaPlayback.SetPlaying();
        }
        else if (!snapshot.IsPlaying && _host.MediaPlayback.IsPlaying)
        {
            _host.MediaPlayback.SetPaused();
        }
    }

    public void AudioReset(bool recreateAudioPlayer = true)
    {
        _isAudioDragging = false;
        _audioDragSeekGeneration = 0L;
        _directAudioPreviewSource = null;
        _directAudioAssetId = null;
        _directAudioTitle = null;
        _host.StopAudioTimer();
        _audioPlaybackService?.Reset();
        if (_pcmWavePreviewPlayer is IStreamingPcmAudioPlayer streamingPlayer && _pcmWaveLoadGate.Wait(0))
        {
            try
            {
                if (_audioPlaybackService is not { HasActiveBackend: true })
                {
                    streamingPlayer.ReleaseMedia();
                }
            }
            catch (Exception ex)
            {
                _host.LogWarning($"Failed to release native PCM audio media: {ex.Message}");
            }
            finally
            {
                _pcmWaveLoadGate.Release();
            }
        }

        if (!recreateAudioPlayer)
        {
            var unusedPlayer = Interlocked.Exchange(ref _audioMediaPlayer, null);
            FFmpegAudioPreviewBackend.DisposePlayerInBackground(unusedPlayer);

            if (_audioPlaybackService != null)
            {
                _audioPlaybackService.PlaybackEnded -= OnAudioPlaybackServiceEnded;
                _audioPlaybackService.Dispose();
                _audioPlaybackService = null;
            }
        }

        _host.MediaPlayback.ResetIfActive(ActiveMediaKind.Audio);
        _host.SetAudioProgressBarPermille(0);
        _host.SetAudioPlayButtonEnabled(true);
    }

    public async Task ExecuteAudioPlayPauseAsync()
    {
        var service = _audioPlaybackService;
        if ((_host.MediaPlayback.IsPlaying || _host.MediaPlayback.IsPaused)
            && service != null
            && service.HasActiveBackend)
        {
            ExecuteAudioPause();
            return;
        }

        await ExecuteAudioPlayAsync();
    }

    public async Task ExecuteAudioPlayAsync()
    {
        var audioClip = _currentAudioClip;
        var directAudio = _directAudioPreviewSource;
        var directAssetId = _directAudioAssetId;
        var directTitle = _directAudioTitle;
        if (audioClip == null && directAudio == null)
        {
            return;
        }

        try
        {
            var capturedContext = CaptureExecutionContext();
            if (audioClip != null)
            {
                if (!await EnsureAudioPreviewFileAsync(audioClip)
                    || !ReferenceEquals(_currentAudioClip, audioClip)
                    || !IsCapturedContextCurrent(capturedContext))
                {
                    return;
                }
            }
            else if (directAudio != null)
            {
                if (!await EnsureDirectAudioPreviewFileAsync(directAudio, directAssetId ?? directAudio.ExistingFilePath ?? "external-audio", directTitle ?? "External Audio")
                    || !ReferenceEquals(_directAudioPreviewSource, directAudio)
                    || !IsCapturedContextCurrent(capturedContext))
                {
                    return;
                }
            }

            var service = EnsureAudioPlaybackService();
            var sessionId = service.SessionId;
            _host.MediaPlayback.SetPreparing();
            _host.SetAudioPlayButtonEnabled(false);

            AudioPreviewResult result;
            try
            {
                result = await service.PlayFromStartAsync(capturedContext, ExecutionContextReader);
            }
            finally
            {
                bool sameTarget = audioClip != null
                    ? ReferenceEquals(_currentAudioClip, audioClip)
                    : ReferenceEquals(_directAudioPreviewSource, directAudio);
                if (sameTarget && sessionId == service.SessionId)
                {
                    _host.SetAudioPlayButtonEnabled(true);
                }
            }

            bool isStillTarget = audioClip != null
                ? ReferenceEquals(_currentAudioClip, audioClip)
                : ReferenceEquals(_directAudioPreviewSource, directAudio);
            if (!isStillTarget
                || sessionId != service.SessionId
                || !IsCapturedContextCurrent(capturedContext)
                || result.Status == AudioPreviewResultStatus.Cancelled)
            {
                return;
            }

            if (!result.IsSuccess)
            {
                var message = result.Message ?? string.Empty;
                var statusLabel = message.Contains("No active audio output device", StringComparison.OrdinalIgnoreCase)
                    ? "No audio device"
                    : message.Contains("not supported by the active audio output device", StringComparison.OrdinalIgnoreCase)
                        ? "Unsupported"
                        : result.Status == AudioPreviewResultStatus.Failed
                            ? "Playback error"
                            : "Unsupported";
                _host.MediaPlayback.SetError(message, statusLabel);
                if (!string.IsNullOrEmpty(message))
                {
                    _host.StatusStripUpdate(message);
                }
                return;
            }

            _host.MediaPlayback.UpdatePosition(0);
            _host.MediaPlayback.SetPlaying();
            _host.StartAudioTimer();
        }
        catch (Exception ex)
        {
            _host.MediaPlayback.SetError(ex.Message, "Error");
            _host.StatusStripUpdate($"Failed to play audio: {ex.Message}");
        }
    }

    private async Task<bool> EnsureDirectAudioPreviewFileAsync(AudioPreviewSource directSource, string assetId, string title)
    {
        var service = EnsureAudioPlaybackService();
        if (service.IsLoaded(assetId))
        {
            return true;
        }

        var preservedInfoText = _host.MediaPlayback.IsAudioActive && !string.IsNullOrEmpty(_host.MediaPlayback.MediaInfoText)
            ? _host.MediaPlayback.MediaInfoText
            : directSource.SourceDescription;

        AudioReset();
        _currentAudioClip = null;
        _directAudioPreviewSource = directSource;
        _directAudioAssetId = assetId;
        _directAudioTitle = title;
        _host.MediaPlayback.BeginAudioLoad(title, preservedInfoText);
        _host.SetAudioPlayButtonEnabled(false);

        var capturedContext = CaptureExecutionContext();
        AudioPreviewResult result;
        try
        {
            result = await service.LoadAsync(assetId, _ => directSource, capturedContext, ExecutionContextReader);
        }
        finally
        {
            if (ReferenceEquals(_directAudioPreviewSource, directSource))
            {
                _host.SetAudioPlayButtonEnabled(true);
            }
        }

        if (!ReferenceEquals(_directAudioPreviewSource, directSource)
            || !IsCapturedContextCurrent(capturedContext)
            || result.Status == AudioPreviewResultStatus.Cancelled)
        {
            return false;
        }

        if (!result.IsSuccess)
        {
            var statusLabel = result.Status switch
            {
                AudioPreviewResultStatus.Missing => "Missing",
                AudioPreviewResultStatus.Unsupported => "Unsupported",
                _ => "Error"
            };
            _host.MediaPlayback.SetError(result.Message, statusLabel);
            if (!string.IsNullOrEmpty(result.Message))
            {
                _host.StatusStripUpdate(result.Message);
            }
            return false;
        }

        _host.MediaPlayback.MarkAudioReady(
            service.DurationMs / 1000.0,
            service.BackendName,
            service.CanSeek,
            service.SourceDescription);
        return true;
    }

    public void PreviewExternalAudioFile(
        AssetItem? assetItem,
        string title,
        string filePath,
        string extension,
        double durationSeconds,
        string metadataSummary,
        string infoText,
        string statusText)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            AudioReset();
            var fallback = $"External audio file '{title}' is unavailable on disk.";
            _host.PreviewSession.ShowTextPreview(infoText ?? fallback, PreviewSurfaceKind.ExternalMiddleware, assetItem, truncate: false);
            _host.StatusStripUpdate(fallback);
            return;
        }

        AudioReset();
        _currentAudioClip = null;
        _host.PreviewSession.ActivateSurface(PreviewSurfaceKind.Audio, assetItem, title: title, metadataSummary: metadataSummary, isLoading: false);
        long durationMs = double.IsFinite(durationSeconds) && durationSeconds > 0.0
            ? (long)Math.Round(durationSeconds * 1000.0)
            : 0L;
        var isWave = string.Equals(AudioPreviewMedia.NormalizeExtension(extension), ".wav", StringComparison.OrdinalIgnoreCase);
        _directAudioPreviewSource = new AudioPreviewSource(Array.Empty<byte>(), extension, durationMs, metadataSummary)
        {
            ExistingFilePath = filePath,
            OpenPcmStream = isWave
                ? null
                : () => FFmpegAudioTranscoder.TryOpenPcmStream(filePath, out var pcmStream, out _, downmixToStereo: false)
                    ? pcmStream
                    : null,
            PreferStreaming = true
        };
        _directAudioAssetId = !string.IsNullOrWhiteSpace(assetItem?.UniqueID) ? assetItem.UniqueID : filePath;
        _directAudioTitle = title;
        EnsureAudioPlaybackService();
        _host.MediaPlayback.SelectAudio(title, infoText);
        if (durationSeconds > 0.0)
        {
            _host.MediaPlayback.UpdatePosition(0, durationSeconds);
        }
        _host.StatusStripUpdate(statusText);
    }

    public void OnAudioDragStarted(double? sliderValue)
    {
        _isAudioDragging = true;
        var service = _audioPlaybackService;
        if (service != null && service.DurationMs > 0 && sliderValue.HasValue)
        {
            var previewMs = ComputeClampedAudioMs(service.DurationMs, sliderValue.Value);
            _audioDragSeekGeneration = service.BeginUserSeek(previewMs);
        }
    }

    public void OnAudioDragCompleted(double? sliderValue)
    {
        _isAudioDragging = false;
        var dragGen = _audioDragSeekGeneration;
        _audioDragSeekGeneration = 0L;

        var service = _audioPlaybackService;
        if (service == null || service.DurationMs <= 0 || !sliderValue.HasValue)
        {
            if (dragGen != 0L)
            {
                service?.CancelUserSeek(dragGen);
            }
            return;
        }

        var newMs = ComputeClampedAudioMs(service.DurationMs, sliderValue.Value);
        _host.MediaPlayback.UpdatePosition(newMs / 1000.0, service.DurationMs / 1000.0);

        try
        {
            service.Seek(newMs);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"Failed to seek audio preview: {ex.Message}");
        }
    }

    private async Task<bool> EnsureAudioPreviewFileAsync(AudioClip audioClip)
    {
        var service = EnsureAudioPlaybackService();
        var assetId = PreviewLifecycleCoordinator.GetPreviewAssetId(audioClip);
        if (service.IsLoaded(assetId))
        {
            return true;
        }

        var preservedInfoText = _host.MediaPlayback.IsAudioActive && !string.IsNullOrEmpty(_host.MediaPlayback.MediaInfoText)
            ? _host.MediaPlayback.MediaInfoText
            : string.Empty;

        AudioReset();
        _currentAudioClip = audioClip;
        _host.MediaPlayback.BeginAudioLoad(audioClip.m_Name, preservedInfoText);
        _host.SetAudioPlayButtonEnabled(false);

        var capturedContext = CaptureExecutionContext();
        var isLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
        var preferTranscode = Environment.GetEnvironmentVariable("ASSETSTUDIO_PREFER_TRANSCODE_PREVIEW") == "1";

        AudioPreviewResult result;
        try
        {
            result = await service.LoadAsync(
                assetId,
                token => AudioPreviewPreparer.PrepareAudioClipForPlayback(audioClip, isLinux, preferTranscode, token),
                capturedContext,
                ExecutionContextReader);

            if (!preferTranscode
                && result.Status == AudioPreviewResultStatus.Unsupported
                && ReferenceEquals(_currentAudioClip, audioClip)
                && IsCapturedContextCurrent(capturedContext))
            {
                result = await service.LoadAsync(
                    assetId,
                    token => AudioPreviewPreparer.PrepareAudioClipForPlayback(
                        audioClip,
                        isLinux,
                        preferTranscode,
                        token,
                        tempDirectory: null,
                        transcoder: null,
                        allowStreaming: false),
                    capturedContext,
                    ExecutionContextReader);
            }
        }
        finally
        {
            if (ReferenceEquals(_currentAudioClip, audioClip))
            {
                _host.SetAudioPlayButtonEnabled(true);
            }
        }

        if (!ReferenceEquals(_currentAudioClip, audioClip)
            || !IsCapturedContextCurrent(capturedContext)
            || result.Status == AudioPreviewResultStatus.Cancelled)
        {
            return false;
        }

        if (!result.IsSuccess)
        {
            var statusLabel = result.Status switch
            {
                AudioPreviewResultStatus.Missing => "Missing",
                AudioPreviewResultStatus.Unsupported => "Unsupported",
                _ => "Error"
            };
            var message = result.Status == AudioPreviewResultStatus.Missing
                ? FormatMissingAudioMessage(audioClip)
                : result.Message;
            _host.MediaPlayback.SetError(message, statusLabel);
            if (!string.IsNullOrEmpty(message))
            {
                _host.StatusStripUpdate(message);
            }
            return false;
        }

        _host.MediaPlayback.MarkAudioReady(
            service.DurationMs / 1000.0,
            service.BackendName,
            service.CanSeek,
            service.SourceDescription);
        return true;
    }

    public void ExecuteAudioPause()
    {
        var service = _audioPlaybackService;
        if ((_currentAudioClip == null && _directAudioPreviewSource == null) || service == null || !service.HasActiveBackend)
        {
            return;
        }

        try
        {
            if (service.IsPlaying)
            {
                service.Pause();
                _host.MediaPlayback.SetPaused();
                _host.StopAudioTimer();
            }
            else
            {
                service.Resume();
                _host.MediaPlayback.SetPlaying();
                _host.StartAudioTimer();
            }
        }
        catch (Exception ex)
        {
            _host.StatusStripUpdate($"Failed to pause audio: {ex.Message}");
        }
    }

    private void RestartAudioPreviewPlayback()
    {
        var service = _audioPlaybackService;
        if (service == null || !service.HasActiveBackend)
        {
            return;
        }

        try
        {
            service.RestartForLoop();
            _host.MediaPlayback.UpdatePosition(0);
            _host.MediaPlayback.SetPlaying();
            _host.StartAudioTimer();
        }
        catch (Exception ex)
        {
            _host.LogWarning($"Failed to restart audio preview: {ex.Message}");
        }
    }

    public void AudioStop()
    {
        _isAudioDragging = false;
        _audioDragSeekGeneration = 0L;
        try
        {
            _audioPlaybackService?.Stop();
            _host.StopAudioTimer();
            _host.MediaPlayback.SetStopped();
            _host.SetAudioProgressBarPermille(0);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"Failed to stop audio preview: {ex.Message}");
        }
    }

    public void OnAudioVolumeChanged(double sliderValue)
    {
        var volume = (int)(sliderValue * 10);
        _host.MediaPlayback.SetAudioVolume(volume);
        _audioPlaybackService?.SetVolume(_host.MediaPlayback.IsMuted ? 0 : _host.MediaPlayback.AudioVolume);
    }

    public void OnAudioProgressChanged(double sliderValue)
    {
        var service = _audioPlaybackService;
        if (service == null || service.DurationMs <= 0)
        {
            return;
        }

        var newMs = ComputeClampedAudioMs(service.DurationMs, sliderValue);
        _host.MediaPlayback.UpdatePosition(newMs / 1000.0, service.DurationMs / 1000.0);

        if (_isAudioDragging)
        {
            _audioDragSeekGeneration = service.BeginUserSeek(newMs);
        }
        else
        {
            try
            {
                service.Seek(newMs);
            }
            catch (Exception ex)
            {
                _host.LogWarning($"Failed to seek audio preview: {ex.Message}");
            }
        }
    }

    private void OnAudioPlaybackServiceEnded(object? sender, EventArgs e)
    {
        if (_currentAudioClip == null && _directAudioPreviewSource == null)
        {
            return;
        }

        HandleAudioPlaybackEnded();
    }

    private void HandleAudioPlaybackEnded()
    {
        if (_host.MediaPlayback.IsLooping)
        {
            RestartAudioPreviewPlayback();
        }
        else
        {
            AudioStop();
        }
    }

    public void PreviewAudioClip(AudioClip audioClip)
    {
        AudioReset();
        _currentAudioClip = audioClip;
        EnsureAudioPlaybackService();

        var infoText = AudioPreviewPreparer.FormatAudioClipCompressionInfo(audioClip);
        var durationSeconds = audioClip.m_Length > 0 && float.IsFinite(audioClip.m_Length) ? audioClip.m_Length : 0;
        _host.MediaPlayback.SelectAudio(audioClip.m_Name, infoText, durationSeconds);
        _host.StatusStripUpdate($"Loaded audio metadata: {audioClip.m_Name}");
    }

    private static string FormatMissingAudioMessage(AudioClip audioClip)
    {
        if (!string.IsNullOrEmpty(audioClip.m_Source))
        {
            return $"External audio resource '{audioClip.m_Source}' could not be read or is missing.";
        }

        if (audioClip.m_Size == 0 && (audioClip.m_AudioData == null || audioClip.m_AudioData.LongSize == 0))
        {
            return "AudioClip is empty in the source asset (0 bytes).";
        }

        return "AudioClip has no binary data.";
    }

    private static long ComputeClampedAudioMs(long durationMs, double sliderValue)
    {
        return Math.Clamp((long)Math.Round(durationMs * (sliderValue / 1000.0)), 0L, durationMs);
    }

    public void EnsureStaleVideoTempCleanupStarted()
    {
        if (!_hasStartedVideoPreview)
        {
            _staleTempCleanupDeferred = true;
            return;
        }

        StartStaleVideoTempCleanupCore();
    }

    private void StartStaleVideoTempCleanupCore()
    {
        if (!_staleTempCleanupStarted)
        {
            _staleTempCleanupStarted = true;
            _staleTempCleanupDeferred = false;
            AsyncTaskObserver.Observe(
                VideoPreviewService.CleanupStaleTempVideoFilesInBackground(),
                "AudioVideoPreviewCoordinator.CleanupStaleTempVideoFiles");
        }
    }

    public void ClearVideoAutoPlaySession()
    {
        Interlocked.Exchange(ref _autoPlayRequestedSessionId, -1);
    }

    private long BeginNextVideoSession(string? assetIdKey = null)
    {
        if (!_hasStartedVideoPreview)
        {
            _hasStartedVideoPreview = true;
            if (_staleTempCleanupDeferred)
            {
                StartStaleVideoTempCleanupCore();
            }
        }

        SessionCtsHolder? prevSessionHolder;
        CancellationTokenSource? prevThumbCts;
        CancellationTokenSource? prevLoopCts;
        lock (_videoSessionCtsLock)
        {
            prevSessionHolder = _videoSessionCtsHolder;
            _videoSessionCtsHolder = new SessionCtsHolder();
            prevThumbCts = _videoThumbnailDelayCts;
            _videoThumbnailDelayCts = null;
            prevLoopCts = _videoLoopReopenCts;
            _videoLoopReopenCts = null;
        }

        CancelVideoCtsOnly(prevThumbCts);
        CancelVideoCtsOnly(prevLoopCts);
        if (prevSessionHolder != null)
        {
            CancelVideoCtsOnly(prevSessionHolder.Cts);
            prevSessionHolder.Release();
        }

        var nextSession = _videoPreviewCoordinator.BeginSession(assetIdKey);
        Interlocked.Exchange(ref _videoSessionCounter, nextSession);
        return nextSession;
    }

    private static void CancelVideoCtsOnly(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void DisposeVideoCtsQuietly(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public CancellationTokenSource? CreateLinkedVideoSessionCts(bool forLoopReopen)
    {
        CancellationTokenSource? prevSlot = null;
        CancellationTokenSource? linked = null;
        SessionCtsHolder? sessionHolder = null;
        lock (_videoSessionCtsLock)
        {
            sessionHolder = _videoSessionCtsHolder;
            if (sessionHolder == null || !sessionHolder.TryAddRef())
            {
                return null;
            }

            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(sessionHolder.Cts.Token);
            }
            catch
            {
                sessionHolder.Release();
                throw;
            }

            _linkedCtsParents[linked] = sessionHolder;
            if (forLoopReopen)
            {
                prevSlot = _videoLoopReopenCts;
                _videoLoopReopenCts = linked;
            }
            else
            {
                prevSlot = _videoThumbnailDelayCts;
                _videoThumbnailDelayCts = linked;
            }
        }

        CancelVideoCtsOnly(prevSlot);
        return linked;
    }

    public void ReleaseLinkedVideoSessionCts(CancellationTokenSource? cts, bool forLoopReopen)
    {
        if (cts == null)
        {
            return;
        }

        SessionCtsHolder? parentHolder = null;
        lock (_videoSessionCtsLock)
        {
            if (forLoopReopen)
            {
                if (ReferenceEquals(_videoLoopReopenCts, cts))
                {
                    _videoLoopReopenCts = null;
                }
            }
            else if (ReferenceEquals(_videoThumbnailDelayCts, cts))
            {
                _videoThumbnailDelayCts = null;
            }

            if (_linkedCtsParents.Remove(cts, out var trackedParent))
            {
                parentHolder = trackedParent;
            }
        }

        DisposeVideoCtsQuietly(cts);
        parentHolder?.Release();
    }

    public bool IsVideoPreparationInFlight()
    {
        var activeTask = _activeVideoLoadTask;
        if (activeTask != null && !activeTask.IsCompleted)
        {
            return true;
        }

        bool hasPendingSubCts;
        lock (_videoSessionCtsLock)
        {
            hasPendingSubCts = _videoThumbnailDelayCts != null || _videoLoopReopenCts != null;
        }

        if (hasPendingSubCts || Volatile.Read(ref _videoPreviewLoadCts) != null || _host.MediaPlayback.IsPreparing)
        {
            return true;
        }

        return _currentVideoPreviewSource != null
            && (!_host.HasVideoPlayer || !_host.VideoPlayerHasMediaLoaded);
    }

    private bool IsVideoSourceCurrent(ActiveVideoPreviewSource source, long sessionId)
    {
        if (!ReferenceEquals(_currentVideoPreviewSource, source)
            || sessionId != Volatile.Read(ref _videoSessionCounter)
            || !_videoPreviewCoordinator.IsSessionCurrent(sessionId))
        {
            return false;
        }

        if (source.VideoClip != null && !ReferenceEquals(_host.CurrentPreviewVideoClip, source.VideoClip))
        {
            return false;
        }

        return true;
    }

    public void OnPreviewAssetQueuedForVideo(AssetItem? assetItem)
    {
        var currentSource = _currentVideoPreviewSource;
        var queuedId = assetItem?.Handle != null ? assetItem.Handle.UniqueID : assetItem?.UniqueID;
        if (currentSource != null && !string.Equals(currentSource.AssetIdKey, queuedId, StringComparison.Ordinal))
        {
            VideoReset();
        }
        else if (currentSource == null)
        {
            CancelVideoPreviewLoad();
        }
    }

    public static bool ShouldSkipPreloadWindowForVideo(AssetItem? currentItem)
    {
        return currentItem != null
            && (currentItem.Type == ClassIDType.VideoClip
                || currentItem.Type == ClassIDType.VideoPlayer
                || currentItem.Type == ClassIDType.MovieTexture);
    }

    public bool IsVideoPreviewBusyForPreload()
    {
        return _currentVideoPreviewSource != null
            || Volatile.Read(ref _videoPreviewLoadCts) != null
            || _host.MediaPlayback.IsPreparing;
    }

    private static string FormatPrefixedVideoLabel(string prefix, string? rawText, string fallback)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return fallback;
        }

        var trimmed = rawText.Trim();
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : prefix + trimmed;
    }

    private static (string Text, bool HasPlayableTrack) BuildVideoClipAudioLabel(VideoClip videoClip)
    {
        if (!videoClip.HasAudio)
        {
            return ("Audio: no playable track found", false);
        }

        var sb = new StringBuilder("Audio: yes");
        if (videoClip.m_AudioChannelCount != null)
        {
            for (int i = 0; i < videoClip.m_AudioChannelCount.Length; i++)
            {
                var ch = videoClip.m_AudioChannelCount[i];
                var rate = videoClip.m_AudioSampleRate != null && videoClip.m_AudioSampleRate.Length > i
                    ? videoClip.m_AudioSampleRate[i]
                    : 0;
                sb.Append($" | Track {i + 1}: {ch}ch");
                if (rate > 0)
                {
                    sb.Append($" {rate}Hz");
                }
            }
        }

        sb.Append(" | Unity metadata");
        return (sb.ToString(), true);
    }

    private static (string Text, bool HasPlayableTrack) BuildEmbeddedVideoAudioLabel(string? audioText)
    {
        var formatted = FormatPrefixedVideoLabel("Audio: ", audioText, "Audio: Probed by FFmpeg on load");
        bool hasNoAudio = formatted.Contains("no embedded", StringComparison.OrdinalIgnoreCase)
            || formatted.Contains("no playable", StringComparison.OrdinalIgnoreCase)
            || formatted.EndsWith(": none", StringComparison.OrdinalIgnoreCase);
        return (formatted, !hasNoAudio);
    }

    public void VideoStop()
    {
        ClearVideoAutoPlaySession();
        _videoHasExplicitSeekPosition = false;
        CancelVideoPreviewLoad();

        try
        {
            _host.StopVideoTimer();
            _host.StopVideoPlayer();
        }
        catch (Exception ex)
        {
            _host.LogWarning($"Failed to stop video preview: {ex.Message}");
        }

        if (_host.MediaPlayback.IsVideoActive)
        {
            _host.MediaPlayback.SetStopped();
        }

        _host.SetVideoProgressBarPermille(0);
    }

    public Task VideoStopAsync()
    {
        VideoStop();
        return Task.CompletedTask;
    }

    public void CancelVideoPreviewLoad()
    {
        ClearVideoAutoPlaySession();
        _videoPreviewCoordinator.CancelInFlightPreparation();

        CancellationTokenSource? thumbCts;
        CancellationTokenSource? loopCts;
        lock (_videoSessionCtsLock)
        {
            thumbCts = _videoThumbnailDelayCts;
            _videoThumbnailDelayCts = null;
            loopCts = _videoLoopReopenCts;
            _videoLoopReopenCts = null;
        }

        try
        {
            thumbCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            loopCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        var previousLoadCts = Interlocked.Exchange(ref _videoPreviewLoadCts, null);
        CancelVideoCtsOnly(previousLoadCts);
    }

    public void VideoReset(bool clearTempCache = false)
    {
        CancelVideoPreviewLoad();
        var resetSessionId = BeginNextVideoSession();
        _currentVideoPreviewSource = null;
        _host.CurrentPreviewVideoClip = null;
        _activeVideoLoadTask = null;
        _activeVideoLoadSessionId = -1;
        _host.StopVideoTimer();

        var pathToRelease = _currentTempVideoIsOwned ? _currentTempVideoPath : null;
        var assetIdToRelease = _currentTempVideoIsOwned ? _currentTempVideoAssetId : null;
        _currentTempVideoPath = null;
        _currentTempVideoAssetId = null;
        _currentTempVideoIsOwned = false;
        _videoLengthMs = 0;
        _videoHasExplicitSeekPosition = false;
        _host.MediaPlayback.ResetIfActive(ActiveMediaKind.Video);
        _host.SetVideoProgressBarPermille(0);

        void ReleaseTempFile()
        {
            _videoPreviewCoordinator.NotifyPlayerReleasedFile(
                assetIdToRelease,
                pathToRelease,
                deleteImmediately: clearTempCache);

            if (clearTempCache && Volatile.Read(ref _videoSessionCounter) == resetSessionId)
            {
                _videoPreviewCoordinator.ResetAndClearCache();
            }
        }

        if (_host.HasVideoPlayer)
        {
            try
            {
                _host.ResetVideoPlayerMedia(ReleaseTempFile);
            }
            catch
            {
                ReleaseTempFile();
            }
        }
        else
        {
            ReleaseTempFile();
        }
    }

    private long PrepareVideoSessionForAsset(string assetIdKey)
    {
        if (_currentTempVideoAssetId == assetIdKey)
        {
            VideoStop();
            return BeginNextVideoSession(assetIdKey);
        }

        VideoReset();
        return BeginNextVideoSession(assetIdKey);
    }

    public void PreviewVideoClip(AssetItem assetItem, VideoClip videoClip)
    {
        var videoAssetId = PreviewLifecycleCoordinator.GetPreviewAssetId(videoClip);
        var sessionId = PrepareVideoSessionForAsset(videoAssetId);
        _host.CurrentPreviewVideoClip = videoClip;

        var codecInfo = VideoPreviewService.InspectVideoClip(videoClip);
        var ext = ExportPreparationService.SanitizeExtension(codecInfo.RecommendedExtension, ".mp4");
        var source = new ActiveVideoPreviewSource
        {
            AssetIdKey = videoAssetId,
            Title = videoClip.m_Name,
            ExportBaseName = videoClip.m_Name,
            Extension = ext,
            KindDisplayName = "VideoClip",
            VideoClip = videoClip,
            PathId = videoClip.m_PathID
        };
        _currentVideoPreviewSource = source;

        _host.PreviewSession.ActivateSurface(PreviewSurfaceKind.Video, assetItem, title: videoClip.m_Name);
        _host.MediaPlayback.SelectVideo(videoClip.m_Name, "Ready. Press Play to prepare embedded preview.");
        _host.MediaPlayback.SetVideoVolume(MediaPlaybackViewModel.DefaultVolume);
        if (codecInfo.EstimatedDurationSeconds > 0)
        {
            _videoLengthMs = (long)Math.Round(codecInfo.EstimatedDurationSeconds * 1000.0);
            _host.SetVideoFallbackDuration(_videoLengthMs);
            _host.MediaPlayback.UpdatePosition(0, codecInfo.EstimatedDurationSeconds);
        }

        var (audioText, hasPlayableAudio) = BuildVideoClipAudioLabel(videoClip);
        _host.ApplyVideoMetadataUi(new VideoMetadataDisplay(
            ResolutionText: $"Resolution: {videoClip.m_Width}x{videoClip.m_Height} (Proxy: {videoClip.m_ProxyWidth}x{videoClip.m_ProxyHeight})",
            FrameRateText: $"Frame Rate: {videoClip.m_FrameRate:F2} FPS | Frames: {videoClip.m_FrameCount}",
            FormatText: $"Format: {ext.ToUpperInvariant().TrimStart('.')} ({codecInfo.VideoCodec})",
            AudioText: audioText,
            AudioHasPlayableTrack: hasPlayableAudio,
            VolumeSliderValue: _host.MediaPlayback.VideoVolume,
            HideTextAndImageBoxes: false));

        AsyncTaskObserver.Observe(
            RunVideoThumbnailPreviewAsync(source, sessionId),
            "AudioVideoPreviewCoordinator.VideoThumbnailPreview");
        _host.StatusStripUpdate($"Loaded video clip: {videoClip.m_Name}");
    }

    public void PreviewMovieTexture(AssetItem assetItem, MovieTexture movieTexture)
    {
        var metadata = MovieTexturePreviewService.Inspect(movieTexture);
        var movieBytes = movieTexture.m_MovieData;

        if (!metadata.HasMovieData || movieBytes == null || movieBytes.Length == 0)
        {
            VideoReset();
            _host.PreviewSession.ShowTextPreview(metadata.SummaryText, PreviewSurfaceKind.Text, assetItem, truncate: false);
            _host.ShowVideoFallbackText(metadata.SummaryText);
            _host.StatusStripUpdate($"MovieTexture '{metadata.AssetName}' contains no embedded video data.");
            return;
        }

        var assetIdKey = PreviewLifecycleCoordinator.GetPreviewAssetId(movieTexture);
        var title = !string.IsNullOrWhiteSpace(movieTexture.m_Name)
            ? movieTexture.m_Name
            : (!string.IsNullOrWhiteSpace(assetItem.Name) ? assetItem.Name : "MovieTexture");

        PreviewEmbeddedVideoBytes(
            assetItem,
            title,
            movieBytes,
            assetIdKey,
            metadata.RecommendedExtension,
            metadata.FormatLabelText,
            metadata.ResolutionText,
            metadata.FrameRateText,
            metadata.AudioLabelText,
            metadata.ReadyInfoText,
            metadata.IsLooping);

        _host.StatusStripUpdate($"Loaded MovieTexture: {title} ({metadata.DetectedFormat}, {MovieTexturePreviewService.FormatByteSize(metadata.ByteSize)})");
    }

    public void PreviewEmbeddedVideoBytes(
        AssetItem assetItem,
        string title,
        byte[] videoBytes,
        string assetIdKey,
        string extension,
        string formatLabel,
        string resolutionText,
        string frameRateText,
        string audioText,
        string? readyInfoText = null,
        bool defaultLoop = false)
    {
        var resolvedTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : (!string.IsNullOrWhiteSpace(assetItem?.Name) ? assetItem.Name : "Embedded Video");

        if (videoBytes == null || videoBytes.Length == 0)
        {
            VideoReset();
            var fallback = $"Embedded video '{resolvedTitle}' contains no video data (0 bytes).";
            _host.PreviewSession.ShowTextPreview(fallback, PreviewSurfaceKind.Text, assetItem, truncate: false);
            _host.ShowVideoFallbackText(fallback);
            _host.StatusStripUpdate(fallback);
            return;
        }

        var resolvedAssetId = !string.IsNullOrWhiteSpace(assetIdKey)
            ? assetIdKey
            : (!string.IsNullOrWhiteSpace(assetItem?.UniqueID) ? assetItem.UniqueID : resolvedTitle);
        var ext = ExportPreparationService.SanitizeExtension(extension, ".ogv");
        var exportBaseName = !string.IsNullOrWhiteSpace(assetItem?.Name) ? assetItem.Name : resolvedTitle;
        var kindDisplayName = assetItem?.Type == ClassIDType.MovieTexture
            ? "MovieTexture"
            : (!string.IsNullOrWhiteSpace(assetItem?.DisplayType) ? assetItem.DisplayType : "Video");

        var sessionId = PrepareVideoSessionForAsset(resolvedAssetId);
        _host.CurrentPreviewVideoClip = null;

        var source = new ActiveVideoPreviewSource
        {
            AssetIdKey = resolvedAssetId,
            Title = resolvedTitle,
            ExportBaseName = exportBaseName,
            Extension = ext,
            KindDisplayName = kindDisplayName,
            RawVideoBytes = videoBytes,
            PathId = assetItem?.PathID ?? 0
        };
        _currentVideoPreviewSource = source;

        _host.PreviewSession.ActivateSurface(PreviewSurfaceKind.Video, assetItem, title: resolvedTitle);

        var infoText = !string.IsNullOrWhiteSpace(readyInfoText)
            ? readyInfoText
            : "Ready. Press Play to prepare embedded preview.";
        _host.MediaPlayback.SelectVideo(resolvedTitle, infoText);
        _host.MediaPlayback.SetVideoVolume(MediaPlaybackViewModel.DefaultVolume);
        _host.MediaPlayback.SetLooping(defaultLoop);

        var (formattedAudio, hasPlayableAudio) = BuildEmbeddedVideoAudioLabel(audioText);
        _host.ApplyVideoMetadataUi(new VideoMetadataDisplay(
            ResolutionText: FormatPrefixedVideoLabel("Resolution: ", resolutionText, "Resolution: Probed by FFmpeg on load"),
            FrameRateText: FormatPrefixedVideoLabel("Frame Rate: ", frameRateText, "Frame Rate: Probed by FFmpeg on load"),
            FormatText: FormatPrefixedVideoLabel("Format: ", formatLabel, $"Format: {ext.ToUpperInvariant().TrimStart('.')}"),
            AudioText: formattedAudio,
            AudioHasPlayableTrack: hasPlayableAudio,
            VolumeSliderValue: _host.MediaPlayback.VideoVolume,
            HideTextAndImageBoxes: true));

        AsyncTaskObserver.Observe(
            RunVideoThumbnailPreviewAsync(source, sessionId),
            "AudioVideoPreviewCoordinator.VideoThumbnailPreview");
        _host.StatusStripUpdate($"Loaded video preview: {resolvedTitle}");
    }

    public void PreviewExternalVideoFile(
        AssetItem? assetItem,
        string title,
        string filePath,
        string assetIdKey,
        string extension,
        string formatLabel,
        string resolutionText,
        string frameRateText,
        string audioText,
        string? readyInfoText = null,
        bool defaultLoop = false)
    {
        var resolvedTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : (!string.IsNullOrWhiteSpace(assetItem?.Name) ? assetItem.Name : "External Video");

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            VideoReset();
            var fallback = $"External video '{resolvedTitle}' is unavailable on disk.";
            _host.PreviewSession.ShowTextPreview(readyInfoText ?? fallback, PreviewSurfaceKind.Text, assetItem, truncate: false);
            _host.ShowVideoFallbackText(readyInfoText ?? fallback);
            _host.StatusStripUpdate(fallback);
            return;
        }

        var resolvedAssetId = !string.IsNullOrWhiteSpace(assetIdKey)
            ? assetIdKey
            : (!string.IsNullOrWhiteSpace(assetItem?.UniqueID) ? assetItem.UniqueID : filePath);
        var ext = ExportPreparationService.SanitizeExtension(extension, Path.GetExtension(filePath));
        var exportBaseName = !string.IsNullOrWhiteSpace(assetItem?.Name) ? assetItem.Name : resolvedTitle;
        var kindDisplayName = !string.IsNullOrWhiteSpace(assetItem?.DisplayType) ? assetItem.DisplayType : "External Video";

        var sessionId = PrepareVideoSessionForAsset(resolvedAssetId);
        _host.CurrentPreviewVideoClip = null;

        var source = new ActiveVideoPreviewSource
        {
            AssetIdKey = resolvedAssetId,
            Title = resolvedTitle,
            ExportBaseName = exportBaseName,
            Extension = ext,
            KindDisplayName = kindDisplayName,
            DirectFilePath = filePath,
            PathId = assetItem?.PathID ?? 0
        };
        _currentVideoPreviewSource = source;

        _host.PreviewSession.ActivateSurface(PreviewSurfaceKind.Video, assetItem, title: resolvedTitle);

        var infoText = !string.IsNullOrWhiteSpace(readyInfoText)
            ? readyInfoText
            : "Ready. Press Play to stream external video from disk.";
        _host.MediaPlayback.SelectVideo(resolvedTitle, infoText);
        _host.MediaPlayback.SetVideoVolume(MediaPlaybackViewModel.DefaultVolume);
        _host.MediaPlayback.SetLooping(defaultLoop);

        var (formattedAudio, hasPlayableAudio) = BuildEmbeddedVideoAudioLabel(audioText);
        _host.ApplyVideoMetadataUi(new VideoMetadataDisplay(
            ResolutionText: FormatPrefixedVideoLabel("Resolution: ", resolutionText, "Resolution: Probed by FFmpeg on load"),
            FrameRateText: FormatPrefixedVideoLabel("Frame Rate: ", frameRateText, "Frame Rate: Probed by FFmpeg on load"),
            FormatText: FormatPrefixedVideoLabel("Format: ", formatLabel, $"Format: {ext.ToUpperInvariant().TrimStart('.')}"),
            AudioText: formattedAudio,
            AudioHasPlayableTrack: hasPlayableAudio,
            VolumeSliderValue: _host.MediaPlayback.VideoVolume,
            HideTextAndImageBoxes: true));

        AsyncTaskObserver.Observe(
            RunVideoThumbnailPreviewAsync(source, sessionId),
            "AudioVideoPreviewCoordinator.VideoThumbnailPreview");
        _host.StatusStripUpdate($"Loaded external video stream: {resolvedTitle}");
    }

    public void PreviewVideoPlayerWithClip(AssetItem assetItem, VideoPlayer videoPlayer, VideoClip videoClip)
    {
        _host.StatusStripUpdate($"VideoPlayer references VideoClip: {videoClip.m_Name}");
        PreviewVideoClip(assetItem, videoClip);

        var sessionId = Volatile.Read(ref _videoSessionCounter);
        string vpName = videoPlayer.m_GameObject.TryGet(out var go) ? go.m_Name : "VideoPlayer";
        _host.MediaPlayback.SetMediaTitle($"{vpName} (VideoPlayer)");

        var token = _host.BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        var capturedContext = CaptureExecutionContext();
        AsyncTaskObserver.Observe(Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var sb = new StringBuilder();
                sb.AppendLine(videoPlayer.Dump());
                sb.AppendLine("Ready. Press Play to load embedded native preview.");
                var infoText = sb.ToString();

                _host.PostToUi(() =>
                {
                    if (_host.IsPreviewRequestCurrent(requestId, previewVersion, token)
                        && IsCapturedContextCurrent(capturedContext, token)
                        && sessionId == Volatile.Read(ref _videoSessionCounter))
                    {
                        _host.MediaPlayback.SetMediaInfo(infoText);
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _host.LogWarning($"Failed to format VideoPlayer preview metadata: {ex.Message}");
            }
        }, token), "AudioVideoPreviewCoordinator.PreviewVideoPlayerWithClip");
    }

    public void PreviewVideoPlayerWithoutClip(AssetItem assetItem, VideoPlayer videoPlayer)
    {
        var statusMessage = videoPlayer.m_Source == 1 && !string.IsNullOrEmpty(videoPlayer.m_Url)
            ? $"VideoPlayer references URL: {videoPlayer.m_Url}"
            : "VideoPlayer has no loaded VideoClip or URL.";
        _host.StatusStripUpdate(statusMessage);

        _host.PreviewSession.ActivateSurface(PreviewSurfaceKind.Text, assetItem, title: $"{assetItem.DisplayType}: {assetItem.Name}");
        var token = _host.BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        var capturedContext = CaptureExecutionContext();
        _host.ShowVideoFallbackText("Loading VideoPlayer preview...");

        AsyncTaskObserver.Observe(Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var truncated = PreviewSessionViewModel.TruncatePreviewText(videoPlayer.Dump());
                _host.PostToUi(() =>
                {
                    if (_host.IsPreviewRequestCurrent(requestId, previewVersion, token)
                        && IsCapturedContextCurrent(capturedContext, token))
                    {
                        _host.ShowVideoFallbackText(truncated);
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                var errText = PreviewSessionViewModel.TruncatePreviewText($"Failed to dump VideoPlayer:{Environment.NewLine}{ex.Message}");
                _host.PostToUi(() =>
                {
                    if (_host.IsPreviewRequestCurrent(requestId, previewVersion, token)
                        && IsCapturedContextCurrent(capturedContext, token))
                    {
                        _host.ShowVideoFallbackText(errText);
                    }
                });
            }
        }, token), "AudioVideoPreviewCoordinator.PreviewVideoPlayerWithoutClip");
    }

    public async Task ExecuteVideoPlayPauseAsync()
    {
        var source = _currentVideoPreviewSource;
        if (source == null)
        {
            return;
        }

        var sessionId = Volatile.Read(ref _videoSessionCounter);

        try
        {
            if (_host.VideoPlayerIsPlaying)
            {
                ClearVideoAutoPlaySession();
                _host.PauseVideoPlayer();
                _host.StopVideoTimer();
                _host.MediaPlayback.SetPaused();
                return;
            }

            var hasLoadedFile = IsLoadedFileReadyForSource(source);
            if (!hasLoadedFile)
            {
                Interlocked.Exchange(ref _autoPlayRequestedSessionId, sessionId);
                if (!await EnsureVideoPreviewLoadedAsync(source, sessionId, isThumbnailLoad: false)
                    || !IsVideoSourceCurrent(source, sessionId))
                {
                    return;
                }
            }

            ClearVideoAutoPlaySession();
            _host.VideoPlayerVolume = _host.MediaPlayback.IsMuted ? 0 : _host.MediaPlayback.VideoVolume;
            if (hasLoadedFile
                && _host.MediaPlayback.PlaybackState == MediaPlaybackState.Stopped
                && !_host.MediaPlayback.IsReady
                && !_videoHasExplicitSeekPosition
                && _host.VideoPlayerPositionMs > 0)
            {
                _host.SeekVideoPlayer(0f);
            }
            _videoHasExplicitSeekPosition = false;

            if (!_host.VideoPlayerIsPlaying)
            {
                _host.PlayVideoPlayer();
            }
            _host.StartVideoTimer();
            _host.MediaPlayback.SetPlaying();
        }
        catch (Exception ex)
        {
            _host.StatusStripUpdate($"Failed to toggle FFmpeg playback: {ex.Message}");
        }
    }

    private bool IsLoadedFileReadyForSource(ActiveVideoPreviewSource source)
    {
        return _host.VideoPlayerHasMediaLoaded
            && _currentTempVideoAssetId == source.AssetIdKey
            && !string.IsNullOrEmpty(_currentTempVideoPath)
            && File.Exists(_currentTempVideoPath);
    }

    private Task<bool> EnsureVideoPreviewLoadedAsync(
        ActiveVideoPreviewSource source,
        long sessionId,
        bool isThumbnailLoad)
    {
        if (_activeVideoLoadTask != null
            && _activeVideoLoadSessionId == sessionId
            && !_activeVideoLoadTask.IsCompleted)
        {
            return _activeVideoLoadTask;
        }

        var task = RunVideoPreviewLoadCoreAsync(source, sessionId, isThumbnailLoad);
        _activeVideoLoadSessionId = sessionId;
        _activeVideoLoadTask = task;
        return task;
    }

    private async Task<bool> RunVideoPreviewLoadCoreAsync(
        ActiveVideoPreviewSource source,
        long sessionId,
        bool isThumbnailLoad)
    {
        if (IsDisposed || !IsVideoSourceCurrent(source, sessionId))
        {
            return false;
        }

        if (IsLoadedFileReadyForSource(source))
        {
            return true;
        }

        var loadCts = new CancellationTokenSource();
        var previousLoadCts = Interlocked.Exchange(ref _videoPreviewLoadCts, loadCts);
        CancelVideoCtsOnly(previousLoadCts);

        if (IsDisposed)
        {
            Interlocked.CompareExchange(ref _videoPreviewLoadCts, null, loadCts);
            CancelVideoCtsOnly(loadCts);
            DisposeVideoCtsQuietly(loadCts);
            return false;
        }

        var capturedContext = CaptureExecutionContext();
        var token = loadCts.Token;

        try
        {
            _host.MediaPlayback.BeginVideoLoad(null, "Preparing embedded preview...");
            _host.SetVideoTransportButtonsEnabled(playEnabled: null, stopEnabled: true);
            _host.StatusStripUpdate($"Preparing video preview: {source.Title}");

            var prepared = await PrepareVideoPreviewFileAsync(source, sessionId, token, capturedContext);
            if (token.IsCancellationRequested
                || !IsVideoSourceCurrent(source, sessionId)
                || !IsCapturedContextCurrent(capturedContext, token))
            {
                return false;
            }

            if (prepared == null || string.IsNullOrEmpty(prepared.FilePath) || !File.Exists(prepared.FilePath))
            {
                _host.MediaPlayback.SetError($"{source.KindDisplayName} data is empty or invalid.", "Missing");
                _host.StatusStripUpdate(_host.MediaPlayback.ErrorMessage);
                return false;
            }

            bool ownershipTransferred = false;
            try
            {
                bool opened = await _host.OpenVideoPlayerAsync(prepared.FilePath, token);
                if (token.IsCancellationRequested
                    || !IsVideoSourceCurrent(source, sessionId)
                    || !IsCapturedContextCurrent(capturedContext, token))
                {
                    return false;
                }

                if (!opened || !_host.VideoPlayerHasMediaLoaded)
                {
                    _host.MediaPlayback.SetError($"FFmpeg could not open this {source.KindDisplayName}.", "Unsupported");
                    _host.StatusStripUpdate($"Video preview could not open this {source.KindDisplayName}.");
                    return false;
                }

                SwapActiveTempVideoPath(source.AssetIdKey, prepared.FilePath, prepared.IsOwnedTempFile);
                ownershipTransferred = true;
                ApplyOpenedVideoState(source, sessionId, isThumbnailLoad);
                return true;
            }
            finally
            {
                if (!ownershipTransferred
                    && prepared.IsOwnedTempFile
                    && !string.Equals(_currentTempVideoPath, prepared.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    _videoPreviewCoordinator.NotifyPlayerReleasedFile(
                        source.AssetIdKey,
                        prepared.FilePath,
                        deleteImmediately: false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (IsVideoSourceCurrent(source, sessionId))
            {
                _host.MediaPlayback.SetError($"Failed to prepare preview: {ex.Message}", "Error");
                _host.StatusStripUpdate($"Failed to prepare video preview: {ex.Message}");
            }
            return false;
        }
        finally
        {
            Interlocked.CompareExchange(ref _videoPreviewLoadCts, null, loadCts);
            DisposeVideoCtsQuietly(loadCts);

            if (!IsDisposed && IsVideoSourceCurrent(source, sessionId))
            {
                _host.SetVideoTransportButtonsEnabled(playEnabled: true, stopEnabled: true);
                _host.MediaPlayback.EndPreparing();
            }
        }
    }

    private Task<VideoPreviewPreparedFile?> PrepareVideoPreviewFileAsync(
        ActiveVideoPreviewSource source,
        long sessionId,
        CancellationToken loadToken,
        ExecutionContextToken capturedContext)
    {
        var sourceFilePath = !string.IsNullOrWhiteSpace(source.DirectFilePath)
            ? source.DirectFilePath
            : (!string.IsNullOrWhiteSpace(source.VideoClip?.assetsFile?.originalPath)
                ? source.VideoClip!.assetsFile!.originalPath
                : source.VideoClip?.assetsFile?.fullName);

        return _videoPreviewCoordinator.PrepareOrReuseFileAsync(
            source.AssetIdKey,
            sessionId,
            ct =>
            {
                if (!string.IsNullOrWhiteSpace(source.DirectFilePath) && File.Exists(source.DirectFilePath))
                {
                    var directInfo = new FileInfo(source.DirectFilePath);
                    return new VideoPreviewPreparedFile(
                        source.AssetIdKey,
                        source.DirectFilePath,
                        directInfo.Length,
                        isOwnedTempFile: false);
                }

                return VideoPreviewService.PrepareVideoFile(
                    source.AssetIdKey,
                    source.ExportBaseName,
                    source.PathId,
                    source.Extension,
                    source.VideoClip,
                    source.RawVideoBytes,
                    _videoPreviewCoordinator.TempDirectory,
                    ct);
            },
            capturedContext,
            ExecutionContextReader,
            sourceFilePath,
            operationScope: null,
            externalCancellationToken: loadToken);
    }

    private void SwapActiveTempVideoPath(string assetIdKey, string newFilePath, bool isOwnedTempFile)
    {
        var oldPath = _currentTempVideoIsOwned ? _currentTempVideoPath : null;
        var oldAssetId = _currentTempVideoIsOwned ? _currentTempVideoAssetId : null;
        _currentTempVideoPath = newFilePath;
        _currentTempVideoAssetId = assetIdKey;
        _currentTempVideoIsOwned = isOwnedTempFile;

        if (!string.IsNullOrEmpty(oldPath)
            && !string.Equals(oldPath, newFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _videoPreviewCoordinator.NotifyPlayerReleasedFile(oldAssetId, oldPath, deleteImmediately: false);
        }
    }

    private void ApplyOpenedVideoState(ActiveVideoPreviewSource source, long sessionId, bool isThumbnailLoad)
    {
        var durationMs = Math.Max(0, _host.VideoPlayerDurationMs);
        if (durationMs > 0)
        {
            _videoLengthMs = durationMs;
        }
        else if (_videoLengthMs > 0)
        {
            _host.SetVideoFallbackDuration(_videoLengthMs);
        }

        var readyDurationSec = (_videoLengthMs > 0 ? _videoLengthMs : durationMs) / 1000.0;
        var readyMessage = isThumbnailLoad
            ? "Thumbnail ready. Press Play to start preview."
            : "Embedded FFmpeg preview loaded.";

        _host.MediaPlayback.MarkVideoReady(readyDurationSec, "FFmpeg", readyMessage);
        if (!_host.MediaPlayback.IsPlaying && !_host.MediaPlayback.IsPaused)
        {
            _host.SetVideoProgressBarPermille(0);
        }

        _host.StatusStripUpdate($"Loaded video with FFmpeg backend: {source.Title}");

        if (Interlocked.Read(ref _autoPlayRequestedSessionId) == sessionId
            && IsVideoSourceCurrent(source, sessionId))
        {
            ClearVideoAutoPlaySession();
            _host.VideoPlayerVolume = _host.MediaPlayback.IsMuted ? 0 : _host.MediaPlayback.VideoVolume;
            _host.PlayVideoPlayer();
            _host.StartVideoTimer();
            _host.MediaPlayback.SetPlaying();
        }
    }

    private async Task RunVideoThumbnailPreviewAsync(ActiveVideoPreviewSource source, long sessionId)
    {
        var delayCts = CreateLinkedVideoSessionCts(forLoopReopen: false);
        if (delayCts == null)
        {
            return;
        }

        var delayToken = delayCts.Token;
        try
        {
            if (delayToken.IsCancellationRequested || !IsVideoSourceCurrent(source, sessionId))
            {
                return;
            }

            var capturedContext = CaptureExecutionContext();
            var prepared = await PrepareVideoPreviewFileAsync(source, sessionId, delayToken, capturedContext);
            if (delayToken.IsCancellationRequested
                || !IsVideoSourceCurrent(source, sessionId)
                || !IsCapturedContextCurrent(capturedContext, delayToken))
            {
                return;
            }

            if (prepared != null && !string.IsNullOrEmpty(prepared.FilePath) && File.Exists(prepared.FilePath))
            {
                var ownershipTransferred = false;
                try
                {
                    var fastShown = await _host.TryDisplayFastThumbnailAsync(prepared.FilePath, TimeSpan.Zero, delayToken);
                    if (delayToken.IsCancellationRequested
                        || !IsVideoSourceCurrent(source, sessionId)
                        || !IsCapturedContextCurrent(capturedContext, delayToken))
                    {
                        return;
                    }

                    if (fastShown)
                    {
                        SwapActiveTempVideoPath(source.AssetIdKey, prepared.FilePath, prepared.IsOwnedTempFile);
                        ownershipTransferred = true;
                        var readyDurationSec = (_videoLengthMs > 0 ? _videoLengthMs : Math.Max(0, _host.VideoPlayerDurationMs)) / 1000.0;
                        _host.MediaPlayback.MarkVideoReady(readyDurationSec, "FFmpeg", "Thumbnail ready. Press Play to start preview.");
                        if (!_host.MediaPlayback.IsPlaying && !_host.MediaPlayback.IsPaused)
                        {
                            _host.SetVideoProgressBarPermille(0);
                        }
                        _host.StatusStripUpdate($"Loaded video thumbnail: {source.Title}");
                        return;
                    }
                }
                finally
                {
                    if (!ownershipTransferred
                        && prepared.IsOwnedTempFile
                        && !string.Equals(_currentTempVideoPath, prepared.FilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        _videoPreviewCoordinator.NotifyPlayerReleasedFile(
                            source.AssetIdKey,
                            prepared.FilePath,
                            deleteImmediately: false);
                    }
                }
            }

            await EnsureVideoPreviewLoadedAsync(source, sessionId, isThumbnailLoad: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsVideoSourceCurrent(source, sessionId))
            {
                _host.MediaPlayback.SetError($"Failed to load thumbnail: {ex.Message}", "Error");
            }
        }
        finally
        {
            ReleaseLinkedVideoSessionCts(delayCts, forLoopReopen: false);
        }
    }

    public void OnVideoVolumeChanged(double sliderValue)
    {
        _host.MediaPlayback.SetVideoVolume((int)sliderValue);
        _host.VideoPlayerVolume = _host.MediaPlayback.IsMuted ? 0 : _host.MediaPlayback.VideoVolume;
    }

    private void SyncVideoPositionUi(long positionMs)
    {
        var duration = Math.Max(0, _host.VideoPlayerDurationMs);
        if (duration > 0)
        {
            _videoLengthMs = duration;
        }
        else if (_videoLengthMs > 0)
        {
            _host.SetVideoFallbackDuration(_videoLengthMs);
        }

        var effectiveDuration = _videoLengthMs > 0 ? _videoLengthMs : duration;
        var clampedPos = Math.Max(0L, positionMs);
        if (effectiveDuration > 0 && clampedPos > effectiveDuration)
        {
            clampedPos = effectiveDuration;
        }

        _host.MediaPlayback.UpdatePosition(clampedPos / 1000.0, effectiveDuration / 1000.0);
        if (effectiveDuration > 0)
        {
            _host.SetVideoProgressBarPermille(_host.MediaPlayback.ProgressPermille);
        }
    }

    public void OnVideoPlayerPositionUpdated(long positionMs)
    {
        if (_isVideoDragging || _currentVideoPreviewSource == null || !_host.MediaPlayback.IsVideoActive)
        {
            return;
        }

        if (_host.MediaPlayback.PlaybackState == MediaPlaybackState.Stopped
            && !_host.MediaPlayback.IsReady
            && !_videoHasExplicitSeekPosition)
        {
            return;
        }

        try
        {
            SyncVideoPositionUi(positionMs);
        }
        catch
        {
        }
    }

    public void TickVideo()
    {
        if (_isVideoDragging)
        {
            return;
        }

        try
        {
            SyncVideoPositionUi(_host.VideoPlayerPositionMs);

            if (!_host.VideoPlayerIsPlaying && _host.MediaPlayback.IsPlaying)
            {
                _host.MediaPlayback.SetPaused();
                _host.StopVideoTimer();
            }
        }
        catch
        {
        }
    }

    public bool TryBeginVideoLoopReopen(out string loopPath, out long sessionId)
    {
        _host.StopVideoTimer();
        _videoHasExplicitSeekPosition = false;
        sessionId = Volatile.Read(ref _videoSessionCounter);

        var path = _currentTempVideoPath;
        if (_host.MediaPlayback.IsLooping && !string.IsNullOrEmpty(path) && File.Exists(path))
        {
            loopPath = path;
            return true;
        }

        loopPath = string.Empty;
        return false;
    }

    public void FinishVideoLoopReopen(bool reopened, long sessionId)
    {
        if (reopened && sessionId == Volatile.Read(ref _videoSessionCounter))
        {
            var durationMs = Math.Max(0, _host.VideoPlayerDurationMs);
            if (durationMs > 0)
            {
                _videoLengthMs = durationMs;
            }
            else if (_videoLengthMs > 0)
            {
                _host.SetVideoFallbackDuration(_videoLengthMs);
            }

            _host.VideoPlayerVolume = _host.MediaPlayback.IsMuted ? 0 : _host.MediaPlayback.VideoVolume;
            _host.PlayVideoPlayer();
            _host.StartVideoTimer();
            _host.MediaPlayback.UpdatePosition(0, _videoLengthMs / 1000.0);
            _host.SetVideoProgressBarPermille(0);
            _host.MediaPlayback.SetPlaying();
            return;
        }

        CompleteVideoMediaEndedStop(sessionId);
    }

    public void CompleteVideoMediaEndedStop(long sessionId)
    {
        if (sessionId == Volatile.Read(ref _videoSessionCounter))
        {
            if (_host.MediaPlayback.IsVideoActive)
            {
                _host.MediaPlayback.SetStopped();
            }
            _host.SetVideoProgressBarPermille(0);
        }
    }

    public void HandleVideoMediaEndedError()
    {
        if (_host.MediaPlayback.IsVideoActive)
        {
            _host.MediaPlayback.SetStopped();
        }
        _host.SetVideoProgressBarPermille(0);
    }

    public void OnVideoProgressChanged(double sliderValue)
    {
        if (!_host.VideoPlayerHasMediaLoaded)
        {
            return;
        }

        var ratio = Math.Clamp(sliderValue / 1000.0, 0.0, 1.0);
        if (_videoLengthMs > 0)
        {
            _host.MediaPlayback.UpdatePosition((_videoLengthMs * ratio) / 1000.0);
        }

        if (!_isVideoDragging)
        {
            if (!_host.VideoPlayerIsPlaying)
            {
                _videoHasExplicitSeekPosition = true;
            }
            _host.SeekVideoPlayer((float)ratio);
        }
    }

    public void OnVideoDragStarted()
    {
        _isVideoDragging = true;
    }

    public void OnVideoDragCompleted(double sliderValue)
    {
        _isVideoDragging = false;
        if (!_host.VideoPlayerHasMediaLoaded)
        {
            return;
        }

        var ratio = Math.Clamp(sliderValue / 1000.0, 0.0, 1.0);
        if (_videoLengthMs > 0)
        {
            _host.MediaPlayback.UpdatePosition((_videoLengthMs * ratio) / 1000.0);
        }

        if (!_host.VideoPlayerIsPlaying)
        {
            _videoHasExplicitSeekPosition = true;
        }
        _host.SeekVideoPlayer((float)ratio);
    }

    public async Task ExecuteVideoExportAsync()
    {
        var source = _currentVideoPreviewSource;
        if (source == null)
        {
            return;
        }

        try
        {
            if (_host.VideoPlayerIsPlaying)
            {
                _host.PauseVideoPlayer();
                _host.StopVideoTimer();
                _host.MediaPlayback.SetPaused();
            }
        }
        catch
        {
        }

        var extension = ExportPreparationService.SanitizeExtension(source.Extension, ".mp4");
        var savePath = await _host.PickExportFolderDialogAsync("Select the save folder");
        if (string.IsNullOrWhiteSpace(savePath))
        {
            return;
        }

        var safeBase = ExportPreparationService.FixFileName(source.ExportBaseName);
        var fileName = safeBase.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? safeBase
            : safeBase + extension;
        var filePath = Path.Combine(savePath, fileName);

        try
        {
            if (!await WriteVideoExportPayloadAsync(source, filePath))
            {
                return;
            }

            _host.StatusStripUpdate($"Successfully exported video clip to: {filePath}");
        }
        catch (Exception ex)
        {
            ExportValidationCoordinator.TryDeletePartialExport(filePath);
            _host.StatusStripUpdate($"Failed to export video: {ex.Message}");
        }
    }

    private async Task<bool> WriteVideoExportPayloadAsync(
        ActiveVideoPreviewSource source,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (source.VideoClip != null)
        {
            var extRes = source.VideoClip.m_ExternalResources;
            if (extRes == null || extRes.m_Size <= 0)
            {
                _host.StatusStripUpdate("VideoClip data is empty or invalid.");
                return false;
            }

            var sourcePath = !string.IsNullOrWhiteSpace(source.VideoClip.assetsFile?.originalPath)
                ? source.VideoClip.assetsFile!.originalPath
                : source.VideoClip.assetsFile?.fullName;
            var lockKeys = new List<(string Key, bool Exclusive)>(2)
            {
                (ResourceAccessCoordinator.ExportFileKey(filePath), true)
            };
            if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
            {
                lockKeys.Add((ResourceAccessCoordinator.FileKey(sourcePath), false));
            }

            using var leases = await ResourceAccessCoordinator.Shared
                .AcquireManyAsync(lockKeys, cancellationToken)
                .ConfigureAwait(false);

            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
                VideoPreviewService.ExtractVideoClipDataToFile(
                    source.VideoClip,
                    filePath,
                    extRes.m_Size,
                    cancellationToken);
            }, cancellationToken);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(source.DirectFilePath) && File.Exists(source.DirectFilePath))
        {
            var directPath = source.DirectFilePath;
            using var leases = await ResourceAccessCoordinator.Shared
                .AcquireManyAsync(
                    new[]
                    {
                        (ResourceAccessCoordinator.FileKey(directPath), false),
                        (ResourceAccessCoordinator.ExportFileKey(filePath), true)
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            await Task.Run(() => File.Copy(directPath, filePath, overwrite: true), cancellationToken);
            return true;
        }

        if (source.RawVideoBytes != null && source.RawVideoBytes.Length > 0)
        {
            var rawBytes = source.RawVideoBytes;
            using var writeLease = await ResourceAccessCoordinator.Shared
                .AcquireWriteAsync(ResourceAccessCoordinator.ExportFileKey(filePath), cancellationToken)
                .ConfigureAwait(false);

            await Task.Run(() => File.WriteAllBytes(filePath, rawBytes), cancellationToken);
            return true;
        }

        _host.StatusStripUpdate($"{source.KindDisplayName} data is empty or invalid.");
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ClearVideoAutoPlaySession();

        SessionCtsHolder? sessionHolder;
        CancellationTokenSource? thumbCts;
        CancellationTokenSource? loopCts;
        lock (_videoSessionCtsLock)
        {
            sessionHolder = _videoSessionCtsHolder;
            _videoSessionCtsHolder = null;
            thumbCts = _videoThumbnailDelayCts;
            _videoThumbnailDelayCts = null;
            loopCts = _videoLoopReopenCts;
            _videoLoopReopenCts = null;
        }

        var loadCts = Interlocked.Exchange(ref _videoPreviewLoadCts, null);
        CancelVideoCtsOnly(loadCts);
        CancelVideoCtsOnly(thumbCts);
        CancelVideoCtsOnly(loopCts);
        if (sessionHolder != null)
        {
            CancelVideoCtsOnly(sessionHolder.Cts);
            sessionHolder.Release();
        }

        _currentAudioClip = null;
        _directAudioPreviewSource = null;
        _directAudioAssetId = null;
        _directAudioTitle = null;
        _currentVideoPreviewSource = null;
        _currentTempVideoPath = null;
        _currentTempVideoAssetId = null;
        _currentTempVideoIsOwned = false;
        _activeVideoLoadTask = null;
        _activeVideoLoadSessionId = -1;
        _videoLengthMs = 0;

        try { _host.CurrentPreviewVideoClip = null; } catch { }
        try { AudioReset(recreateAudioPlayer: false); } catch { }

        try
        {
            var pcmPlayer = Interlocked.Exchange(ref _pcmWavePreviewPlayer, null);
            pcmPlayer?.Dispose();
        }
        catch { }

        try { _videoPreviewCoordinator.Dispose(); } catch { }
    }
}
