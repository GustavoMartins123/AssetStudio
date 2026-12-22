using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FFmpegVideoPlayer.Core;
using Avalonia.FFmpegVideoPlayer;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using Logger = AssetStudio.Logger;

namespace AssetStudio.Avalonia.Controls
{
    public class VideoPlayerControl : UserControl
    {
        internal static readonly VideoPlayerTeardownQueue SharedTeardownQueue = new();

        public static Task ShutdownSharedTeardownQueueAsync(CancellationToken cancellationToken = default)
            => SharedTeardownQueue.DrainAndDisposeAsync(cancellationToken);

        private sealed class PlayerHandle
        {
            public PlayerHandle(FFmpegMediaPlayer player, long generation)
            {
                Player = player;
                Generation = generation;
            }

            public FFmpegMediaPlayer Player { get; }
            public long Generation { get; }

            // 0 = Opening, 1 = Open, 2 = ReleaseRequested
            public int State;
            public volatile bool IsPlayTransitionPending;
            public volatile bool IsPauseTransitionPending;
            public volatile bool IsStopTransitionPending;
            public long LatestPlayCommandSeq;
            public long LatestPauseCommandSeq;
            public Task? PendingStopTask;
        }

        private enum PlayerCommandKind
        {
            Play,
            Pause,
            Stop,
            Seek
        }

        private readonly record struct PlayerCommand(
            PlayerCommandKind Kind,
            PlayerHandle Handle,
            long Sequence,
            TaskCompletionSource? Completion);

        internal sealed class HandleGenerationSlot<THandle> where THandle : class
        {
            private readonly object _gate = new();
            private THandle? _activeHandle;
            private long _generation;

            public THandle? ActiveHandle => Volatile.Read(ref _activeHandle);
            public long CurrentGeneration => Volatile.Read(ref _generation);

            public long BeginNextGeneration(out THandle? previousHandle, Action? onReset = null)
            {
                long nextGeneration;
                lock (_gate)
                {
                    previousHandle = _activeHandle;
                    _activeHandle = null;
                    nextGeneration = ++_generation;
                    onReset?.Invoke();
                }

                return nextGeneration;
            }

            public long AdvanceGenerationAndDetach(out THandle? previousHandle, Action? onDetached = null)
            {
                long nextGeneration;
                lock (_gate)
                {
                    previousHandle = _activeHandle;
                    _activeHandle = null;
                    nextGeneration = ++_generation;
                    onDetached?.Invoke();
                }

                return nextGeneration;
            }

            public bool TryInstallOpeningHandle(
                long expectedGeneration,
                THandle handle,
                CancellationToken cancellationToken,
                out THandle? replacedHandle)
            {
                lock (_gate)
                {
                    if (cancellationToken.IsCancellationRequested || _generation != expectedGeneration)
                    {
                        replacedHandle = null;
                        return false;
                    }

                    replacedHandle = _activeHandle;
                    _activeHandle = handle;
                    return true;
                }
            }

            public bool TryCommitOpenedHandle(
                long expectedGeneration,
                THandle handle,
                CancellationToken cancellationToken,
                Func<THandle, bool> tryMarkOpen,
                Action? onCommitted = null)
            {
                bool committed;
                lock (_gate)
                {
                    if (cancellationToken.IsCancellationRequested
                        || _generation != expectedGeneration
                        || !ReferenceEquals(_activeHandle, handle)
                        || !tryMarkOpen(handle))
                    {
                        if (ReferenceEquals(_activeHandle, handle))
                        {
                            _activeHandle = null;
                        }
                        committed = false;
                    }
                    else
                    {
                        committed = true;
                        onCommitted?.Invoke();
                    }
                }

                return committed;
            }

            public bool DetachIfActive(THandle handle)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_activeHandle, handle))
                    {
                        _activeHandle = null;
                        return true;
                    }
                    return false;
                }
            }
        }

        private sealed class VideoRendererSlot
        {
            public readonly IVideoRenderer Renderer;
            private int _refCount = 1;

            public VideoRendererSlot(IVideoRenderer renderer)
            {
                Renderer = renderer;
            }

            public bool TryAcquire()
            {
                while (true)
                {
                    var current = Volatile.Read(ref _refCount);
                    if (current <= 0)
                    {
                        return false;
                    }

                    if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    {
                        return true;
                    }
                }
            }

            public void Release()
            {
                if (Interlocked.Decrement(ref _refCount) != 0)
                {
                    return;
                }

                if (Renderer is IDisposable disposable)
                {
                    if (Dispatcher.UIThread.CheckAccess())
                    {
                        disposable.Dispose();
                    }
                    else
                    {
                        Dispatcher.UIThread.Post(disposable.Dispose);
                    }
                }
            }
        }

        private sealed class PendingSeekRequest
        {
            public PendingSeekRequest(PlayerHandle handle, long seekGeneration, float percent)
            {
                Handle = handle;
                SeekGeneration = seekGeneration;
                Percent = percent;
            }

            public PlayerHandle Handle { get; }
            public long SeekGeneration { get; }
            public float Percent { get; }
        }

        private readonly VideoPlaybackTimelineTracker _timeline = new();
        private readonly HandleGenerationSlot<PlayerHandle> _handleSlot = new();
        private readonly object _mediaStateLock = new();
        private readonly object _pendingSeekLock = new();
        private readonly object _commandLock = new();
        private readonly Queue<PlayerCommand> _commandQueue = new();
        private readonly object _openCtsLock = new();
        private CancellationTokenSource? _openCts;
        private long _commandSequence;
        private int _commandPumpRunning;
        private bool _lastEnqueuedWasSeek;
        private PlayerHandle? _lastEnqueuedSeekHandle;
        private VideoRendererSlot? _videoRendererSlot;
        private Border? _videoBorder;
        private string? _currentMediaPath;
        private volatile bool _hasMediaLoaded;
        private bool _isInitialized;
        private int _previousVolume = 100;
        private int _volumeCached = 100;
        private Func<int, int, IAudioPlayer?>? _audioPlayerFactoryFunc;
        private bool _autoPlayCached;
        private bool _frameRenderErrorLogged;
        private PendingSeekRequest? _pendingSeek;

        public static readonly StyledProperty<int> VolumeProperty =
            AvaloniaProperty.Register<VideoPlayerControl, int>(nameof(Volume), defaultValue: 100);

        public static readonly StyledProperty<bool> AutoPlayProperty =
            AvaloniaProperty.Register<VideoPlayerControl, bool>(nameof(AutoPlay), defaultValue: false);

        public static readonly StyledProperty<bool> ShowControlsProperty =
            AvaloniaProperty.Register<VideoPlayerControl, bool>(nameof(ShowControls), defaultValue: true);

        public static readonly StyledProperty<bool> ShowOpenButtonProperty =
            AvaloniaProperty.Register<VideoPlayerControl, bool>(nameof(ShowOpenButton), defaultValue: true);

        public static readonly StyledProperty<string?> SourceProperty =
            AvaloniaProperty.Register<VideoPlayerControl, string?>(nameof(Source), defaultValue: null);

        public static readonly StyledProperty<IBrush?> ControlPanelBackgroundProperty =
            AvaloniaProperty.Register<VideoPlayerControl, IBrush?>(nameof(ControlPanelBackground), defaultValue: null);

        public static readonly StyledProperty<IBrush?> VideoBackgroundProperty =
            AvaloniaProperty.Register<VideoPlayerControl, IBrush?>(nameof(VideoBackground), defaultValue: null);

        public static readonly StyledProperty<Stretch> VideoStretchProperty =
            AvaloniaProperty.Register<VideoPlayerControl, Stretch>(nameof(VideoStretch), defaultValue: Stretch.Uniform);

        public static readonly StyledProperty<bool> EnableKeyboardShortcutsProperty =
            AvaloniaProperty.Register<VideoPlayerControl, bool>(nameof(EnableKeyboardShortcuts), defaultValue: true);

        public static readonly StyledProperty<Func<int, int, IAudioPlayer?>?> AudioPlayerFactoryProperty =
            AvaloniaProperty.Register<VideoPlayerControl, Func<int, int, IAudioPlayer?>?>(nameof(AudioPlayerFactory), defaultValue: null);

        public static readonly StyledProperty<IIconProvider?> IconProviderProperty =
            AvaloniaProperty.Register<VideoPlayerControl, IIconProvider?>(nameof(IconProvider), defaultValue: null);

        public static readonly StyledProperty<VideoRenderingMode> RenderingModeProperty =
            AvaloniaProperty.Register<VideoPlayerControl, VideoRenderingMode>(nameof(RenderingMode), defaultValue: VideoRenderingMode.Cpu);

        public static readonly StyledProperty<bool> ShowFullscreenButtonProperty =
            AvaloniaProperty.Register<VideoPlayerControl, bool>(nameof(ShowFullscreenButton), defaultValue: false);

        public static readonly StyledProperty<bool> IsFullscreenProperty =
            AvaloniaProperty.Register<VideoPlayerControl, bool>(nameof(IsFullscreen), defaultValue: false);

        private FFmpegMediaPlayer? ActivePlayer
        {
            get
            {
                var handle = _handleSlot.ActiveHandle;
                return handle != null && Volatile.Read(ref handle.State) == 1 ? handle.Player : null;
            }
        }

        public int Volume
        {
            get => GetValue(VolumeProperty);
            set
            {
                var clamped = Math.Clamp(value, 0, 100);
                _volumeCached = clamped;
                SetValue(VolumeProperty, clamped);
                var player = ActivePlayer;
                if (player != null)
                {
                    player.Volume = clamped;
                }
            }
        }

        public bool AutoPlay
        {
            get => GetValue(AutoPlayProperty);
            set => SetValue(AutoPlayProperty, value);
        }

        public bool ShowControls
        {
            get => GetValue(ShowControlsProperty);
            set => SetValue(ShowControlsProperty, value);
        }

        public bool ShowOpenButton
        {
            get => GetValue(ShowOpenButtonProperty);
            set => SetValue(ShowOpenButtonProperty, value);
        }

        public string? Source
        {
            get => GetValue(SourceProperty);
            set => SetValue(SourceProperty, value);
        }

        public IBrush? ControlPanelBackground
        {
            get => GetValue(ControlPanelBackgroundProperty);
            set => SetValue(ControlPanelBackgroundProperty, value);
        }

        public IBrush? VideoBackground
        {
            get => GetValue(VideoBackgroundProperty);
            set => SetValue(VideoBackgroundProperty, value);
        }

        public Stretch VideoStretch
        {
            get => GetValue(VideoStretchProperty);
            set => SetValue(VideoStretchProperty, value);
        }

        public bool EnableKeyboardShortcuts
        {
            get => GetValue(EnableKeyboardShortcutsProperty);
            set => SetValue(EnableKeyboardShortcutsProperty, value);
        }

        public Func<int, int, IAudioPlayer?>? AudioPlayerFactory
        {
            get => GetValue(AudioPlayerFactoryProperty);
            set => SetValue(AudioPlayerFactoryProperty, value);
        }

        public IIconProvider? IconProvider
        {
            get => GetValue(IconProviderProperty);
            set => SetValue(IconProviderProperty, value);
        }

        public VideoRenderingMode RenderingMode
        {
            get => GetValue(RenderingModeProperty);
            set => SetValue(RenderingModeProperty, value);
        }

        public bool ShowFullscreenButton
        {
            get => GetValue(ShowFullscreenButtonProperty);
            set => SetValue(ShowFullscreenButtonProperty, value);
        }

        public bool IsFullscreen
        {
            get => GetValue(IsFullscreenProperty);
            set => SetValue(IsFullscreenProperty, value);
        }

        public string? CurrentMediaPath => _currentMediaPath;
        public bool HasMediaLoaded => _hasMediaLoaded;

        public bool IsPlaying
        {
            get
            {
                var handle = _handleSlot.ActiveHandle;
                if (handle == null || Volatile.Read(ref handle.State) != 1 || handle.IsPauseTransitionPending)
                {
                    return false;
                }

                return handle.IsPlayTransitionPending || handle.Player.IsPlaying;
            }
        }

        public long Position
        {
            get
            {
                var player = ActivePlayer;
                if (player == null)
                {
                    return 0L;
                }

                var fallbackMs = VideoPreviewService.TryGetPlayerPositionMs(player);
                return _timeline.GetEffectivePositionMs(fallbackMs, Environment.TickCount64);
            }
        }

        public long Duration => ActivePlayer?.Length ?? 0L;

        public void SetFallbackDuration(long durationMs)
        {
            if (durationMs > 0)
            {
                _timeline.SetDurationMs(durationMs);
            }
        }

        public event EventHandler? PlaybackStarted;
        public event EventHandler<MediaOpenedEventArgs>? MediaOpened;
        public event EventHandler? PlaybackPaused;
        public event EventHandler? PlaybackStopped;
        public event EventHandler? MediaEnded;
        public event EventHandler<long>? PositionUpdated;

        public VideoPlayerControl()
        {
            _videoBorder = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            Content = _videoBorder;

            AttachedToVisualTree += OnAttachedToVisualTree;
            DetachedFromVisualTree += OnDetachedFromVisualTree;
            PropertyChanged += OnPropertyChanged;
        }

        private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        {
            InitializePlayer();
        }

        private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        {
            Cleanup();
        }

        private FFmpegMediaPlayer CreateMediaPlayerInstance()
        {
            Func<int, int, IAudioPlayer?> func = _audioPlayerFactoryFunc ??
                ((sr, ch) => PlatformAudioBackendFactory.Default.TryCreateStreamingPlayer(
                    sr,
                    ch,
                    message => Logger.Warning($"Failed to initialize audio player for video: {message}")));

            var mediaPlayer = new FFmpegMediaPlayer(action =>
            {
                Dispatcher.UIThread.Post(action);
            }, func);

            // Disable FFmpegMediaPlayer's built-in disk JSON logger so it never allocates JSON per audio packet
            // or blocks player._lock writing multi-MB debug/player-log-*.json files.
            VideoPreviewService.DisablePlayerDiskLogger(mediaPlayer);

            mediaPlayer.PositionChanged += OnPositionChanged;
            mediaPlayer.LengthChanged += OnLengthChanged;
            mediaPlayer.Playing += OnPlaying;
            mediaPlayer.Paused += OnPaused;
            mediaPlayer.Stopped += OnStopped;
            mediaPlayer.EndReached += OnEndReached;
            mediaPlayer.FrameReady += OnFrameReady;

            return mediaPlayer;
        }

        private void UnsubscribeEvents(FFmpegMediaPlayer player)
        {
            player.PositionChanged -= OnPositionChanged;
            player.LengthChanged -= OnLengthChanged;
            player.Playing -= OnPlaying;
            player.Paused -= OnPaused;
            player.Stopped -= OnStopped;
            player.EndReached -= OnEndReached;
            player.FrameReady -= OnFrameReady;
        }

        private void ReleaseHandle(PlayerHandle? handle, Action? onTeardownCompleted = null)
        {
            if (handle == null)
            {
                if (onTeardownCompleted != null)
                {
                    _ = SharedTeardownQueue.EnqueueTeardownAsync(static () => { }, onTeardownCompleted);
                }
                return;
            }

            handle.IsPlayTransitionPending = false;
            handle.IsPauseTransitionPending = false;

            if (Interlocked.Exchange(ref handle.State, 2) == 2)
            {
                if (onTeardownCompleted != null)
                {
                    _ = SharedTeardownQueue.EnqueueTeardownAsync(static () => { }, onTeardownCompleted);
                }
                return;
            }

            UnsubscribeEvents(handle.Player);
            _ = SharedTeardownQueue.EnqueueTeardownAsync(
                () => VideoPreviewService.SafeDisposePlayer(handle.Player),
                onTeardownCompleted);
        }

        private void InitializePlayer()
        {
            if (_isInitialized)
                return;

            try
            {
                FFmpegRuntime.Initialize();

                _audioPlayerFactoryFunc = AudioPlayerFactory;
                _autoPlayCached = AutoPlay;
                _volumeCached = Math.Clamp(Volume, 0, 100);

                _isInitialized = true;
                SetupVideoRenderer();

                if (_videoBorder != null)
                {
                    _videoBorder.Background = VideoBackground;
                }

                if (!string.IsNullOrEmpty(Source))
                {
                    AsyncTaskObserver.Observe(OpenAsync(Source), "VideoPlayerControl.InitializeOpen");
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Failed to initialize video player", ex);
            }
        }

        private VideoRendererSlot? AcquireVideoRendererSlot()
        {
            while (true)
            {
                var slot = Volatile.Read(ref _videoRendererSlot);
                if (slot == null)
                {
                    return null;
                }

                if (slot.TryAcquire())
                {
                    return slot;
                }
            }
        }

        private void ClearVideoRenderer()
        {
            var slot = AcquireVideoRendererSlot();
            if (slot == null)
            {
                return;
            }

            try
            {
                slot.Renderer.Clear();
            }
            finally
            {
                slot.Release();
            }
        }

        private void DisposeVideoRenderer()
        {
            var previousSlot = Interlocked.Exchange(ref _videoRendererSlot, null);
            previousSlot?.Release();
        }

        private void SetupVideoRenderer()
        {
            if (_videoBorder == null)
                return;

            DisposeVideoRenderer();

            _videoBorder.Child = null;
            IVideoRenderer? newRenderer = null;
            Control? rendererControl = null;

            try
            {
                switch (RenderingMode)
                {
                    case VideoRenderingMode.Cpu:
                        newRenderer = new CpuVideoRenderer();
                        rendererControl = (Control)newRenderer;
                        break;
                    case VideoRenderingMode.OpenGL:
                        try
                        {
                            newRenderer = new OpenGLVideoRenderer();
                            rendererControl = (Control)newRenderer;
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"OpenGL video renderer failed to initialize, falling back to CPU: {ex.Message}");
                            newRenderer = new CpuVideoRenderer();
                            rendererControl = (Control)newRenderer;
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to setup video renderer, falling back to CPU: {ex.Message}");
                newRenderer = new CpuVideoRenderer();
                rendererControl = (Control)newRenderer;
            }

            if (newRenderer != null)
            {
                Volatile.Write(ref _videoRendererSlot, new VideoRendererSlot(newRenderer));
            }

            if (rendererControl != null)
            {
                rendererControl.HorizontalAlignment = HorizontalAlignment.Stretch;
                rendererControl.VerticalAlignment = VerticalAlignment.Stretch;
                _videoBorder.Child = rendererControl;

                if (newRenderer is CpuVideoRenderer cpuVideoRenderer)
                {
                    cpuVideoRenderer.Stretch = VideoStretch;
                }
                else if (newRenderer is OpenGLVideoRenderer openGLVideoRenderer)
                {
                    openGLVideoRenderer.Stretch = VideoStretch;
                }
            }
        }

        private void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == SourceProperty)
            {
                string? text = e.NewValue as string;
                if (!string.IsNullOrEmpty(text) && _isInitialized)
                {
                    AsyncTaskObserver.Observe(OpenAsync(text), "VideoPlayerControl.SourceChangedOpen");
                }
            }
            else if (e.Property == VideoBackgroundProperty)
            {
                if (_videoBorder != null)
                {
                    _videoBorder.Background = e.NewValue as IBrush;
                }
            }
            else if (e.Property == VideoStretchProperty)
            {
                if (e.NewValue is Stretch stretch)
                {
                    var renderer = Volatile.Read(ref _videoRendererSlot)?.Renderer;
                    if (renderer is CpuVideoRenderer cpuVideoRenderer)
                    {
                        cpuVideoRenderer.Stretch = stretch;
                    }
                    else if (renderer is OpenGLVideoRenderer openGLVideoRenderer)
                    {
                        openGLVideoRenderer.Stretch = stretch;
                    }
                }
            }
            else if (e.Property == RenderingModeProperty)
            {
                SetupVideoRenderer();
            }
            else if (e.Property == AutoPlayProperty)
            {
                _autoPlayCached = (bool)(e.NewValue ?? false);
            }
            else if (e.Property == AudioPlayerFactoryProperty)
            {
                _audioPlayerFactoryFunc = e.NewValue as Func<int, int, IAudioPlayer?>;
            }
        }

        private bool IsSenderActivePlayer(object? sender)
        {
            var handle = _handleSlot.ActiveHandle;
            return handle != null
                && Volatile.Read(ref handle.State) == 1
                && !handle.IsStopTransitionPending
                && ReferenceEquals(sender, handle.Player);
        }

        private void OnPlaying(object? sender, EventArgs e)
        {
            if (!IsSenderActivePlayer(sender))
            {
                return;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                PlaybackStarted?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsSenderActivePlayer(sender))
                    {
                        PlaybackStarted?.Invoke(this, EventArgs.Empty);
                    }
                });
            }
        }

        private void OnPaused(object? sender, EventArgs e)
        {
            if (!IsSenderActivePlayer(sender))
            {
                return;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                PlaybackPaused?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsSenderActivePlayer(sender))
                    {
                        PlaybackPaused?.Invoke(this, EventArgs.Empty);
                    }
                });
            }
        }

        private void OnStopped(object? sender, EventArgs e)
        {
            if (!IsSenderActivePlayer(sender))
            {
                return;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                PlaybackStopped?.Invoke(this, EventArgs.Empty);
                ClearVideoRenderer();
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsSenderActivePlayer(sender))
                    {
                        PlaybackStopped?.Invoke(this, EventArgs.Empty);
                        ClearVideoRenderer();
                    }
                });
            }
        }

        private void OnEndReached(object? sender, EventArgs e)
        {
            if (!IsSenderActivePlayer(sender))
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (IsSenderActivePlayer(sender))
                {
                    MediaEnded?.Invoke(this, EventArgs.Empty);
                }
            });
        }

        private void OnPositionChanged(object? sender, PositionChangedEventArgs e)
        {
            if (!IsSenderActivePlayer(sender) || sender is not FFmpegMediaPlayer player)
            {
                return;
            }

            var lengthMs = player.Length;
            if (lengthMs > 0)
            {
                _timeline.SetDurationMs(lengthMs);
            }

            double reportedMs = lengthMs > 0
                ? Math.Max(0.0, e.Position * (double)lengthMs)
                : VideoPreviewService.TryGetPlayerPositionMs(player);

            if (_timeline.OnPositionChangedFromPlayer(reportedMs, IsPlaying, out var effectiveMs))
            {
                PositionUpdated?.Invoke(this, effectiveMs);
            }
        }

        private void OnLengthChanged(object? sender, LengthChangedEventArgs e)
        {
            if (e.Length > 0 && IsSenderActivePlayer(sender))
            {
                _timeline.SetDurationMs(e.Length);
            }
        }

        private void OnFrameReady(object? sender, FrameEventArgs e)
        {
            try
            {
                var handle = _handleSlot.ActiveHandle;
                if (handle == null
                    || Volatile.Read(ref handle.State) == 2
                    || handle.IsStopTransitionPending
                    || !ReferenceEquals(sender, handle.Player))
                {
                    return;
                }

                var rendererSlot = AcquireVideoRendererSlot();
                if (rendererSlot != null)
                {
                    try
                    {
                        rendererSlot.Renderer.RenderFrame(e.Data, e.Width, e.Height, e.Stride);
                    }
                    finally
                    {
                        rendererSlot.Release();
                    }
                }

                if (Volatile.Read(ref handle.State) == 1)
                {
                    var fallbackMs = VideoPreviewService.TryGetPlayerPositionMs(handle.Player);
                    if (_timeline.OnFramePresented(fallbackMs, out var effectiveMs))
                    {
                        PositionUpdated?.Invoke(this, effectiveMs);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_frameRenderErrorLogged)
                {
                    _frameRenderErrorLogged = true;
                    Logger.Warning($"Failed to render video frame (suppressing future render errors): {ex.Message}");
                }
            }
            finally
            {
                e.Dispose();
            }
        }

        private long BeginOpenGeneration(CancellationToken externalToken, out CancellationTokenSource ownedOpenCts)
        {
            _frameRenderErrorLogged = false;
            lock (_pendingSeekLock)
            {
                _pendingSeek = null;
            }
            _timeline.Reset(0L);
            ClearQueuedCommands();

            ownedOpenCts = externalToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
                : new CancellationTokenSource();

            CancellationTokenSource? previousOpenCts;
            lock (_openCtsLock)
            {
                previousOpenCts = _openCts;
                _openCts = ownedOpenCts;
            }

            CancelCtsOnly(previousOpenCts);

            var expectedGeneration = _handleSlot.BeginNextGeneration(out var oldHandle, onReset: () =>
            {
                lock (_mediaStateLock)
                {
                    _hasMediaLoaded = false;
                    _currentMediaPath = null;
                }
            });
            if (oldHandle != null)
            {
                ReleaseHandle(oldHandle);
            }

            return expectedGeneration;
        }

        private void CancelOpenGeneration()
        {
            CancellationTokenSource? previousOpenCts;
            lock (_openCtsLock)
            {
                previousOpenCts = _openCts;
                _openCts = null;
            }

            CancelCtsOnly(previousOpenCts);
        }

        private void ReleaseOpenCts(CancellationTokenSource openCts)
        {
            lock (_openCtsLock)
            {
                if (ReferenceEquals(_openCts, openCts))
                {
                    _openCts = null;
                }
            }

            try
            {
                openCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static void CancelCtsOnly(CancellationTokenSource? cts)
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

        public async Task<bool> OpenAsync(string path, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(path) || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            var expectedGeneration = BeginOpenGeneration(cancellationToken, out var openCts);
            try
            {
                var openToken = openCts.Token;
                return await Task.Run(() => OpenCore(path, expectedGeneration, openToken), openToken).ConfigureAwait(false);
            }
            finally
            {
                ReleaseOpenCts(openCts);
            }
        }

        public void Open(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var expectedGeneration = BeginOpenGeneration(CancellationToken.None, out var openCts);
            var openToken = openCts.Token;
            AsyncTaskObserver.Observe(
                Task.Run(() =>
                {
                    try
                    {
                        OpenCore(path, expectedGeneration, openToken);
                    }
                    finally
                    {
                        ReleaseOpenCts(openCts);
                    }
                }),
                "VideoPlayerControl.Open");
        }

        private bool OpenCore(string path, long expectedGeneration, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path)
                || cancellationToken.IsCancellationRequested
                || _handleSlot.CurrentGeneration != expectedGeneration)
            {
                return false;
            }

            var player = CreateMediaPlayerInstance();
            var handle = new PlayerHandle(player, expectedGeneration);

            // Check generation under lock BEFORE installing _activeHandle; if ResetMedia or a newer
            // OpenAsync ran while creating the player, dispose this handle on the teardown queue immediately.
            if (!_handleSlot.TryInstallOpeningHandle(expectedGeneration, handle, cancellationToken, out var replacedHandle))
            {
                ReleaseHandle(handle);
                return false;
            }

            if (replacedHandle != null)
            {
                ReleaseHandle(replacedHandle);
            }

            bool opened = false;
            try
            {
                if (!cancellationToken.IsCancellationRequested
                    && Volatile.Read(ref handle.State) == 0
                    && _handleSlot.CurrentGeneration == expectedGeneration)
                {
                    opened = player.Open(path);
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"FFmpegMediaPlayer.Open failed for '{path}': {ex.Message}");
                opened = false;
            }

            if (!opened
                || cancellationToken.IsCancellationRequested
                || Volatile.Read(ref handle.State) != 0
                || _handleSlot.CurrentGeneration != expectedGeneration)
            {
                _handleSlot.DetachIfActive(handle);
                ReleaseHandle(handle);
                return false;
            }

            player.Volume = _volumeCached;

            try
            {
                if (!cancellationToken.IsCancellationRequested
                    && Volatile.Read(ref handle.State) == 0
                    && _handleSlot.CurrentGeneration == expectedGeneration)
                {
                    player.DecodeFirstFrame();
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"FFmpegMediaPlayer.DecodeFirstFrame failed for '{path}': {ex.Message}");
            }

            var committed = _handleSlot.TryCommitOpenedHandle(
                expectedGeneration,
                handle,
                cancellationToken,
                static h => Interlocked.CompareExchange(ref h.State, 1, 0) == 0,
                onCommitted: () =>
                {
                    lock (_mediaStateLock)
                    {
                        if (_handleSlot.CurrentGeneration == expectedGeneration
                            && ReferenceEquals(_handleSlot.ActiveHandle, handle)
                            && Volatile.Read(ref handle.State) == 1)
                        {
                            _currentMediaPath = path;
                            _hasMediaLoaded = true;
                        }
                    }
                });
            if (!committed)
            {
                ReleaseHandle(handle);
                return false;
            }

            _timeline.OnMediaOpened(player.Length);

            Dispatcher.UIThread.Post(() =>
            {
                var current = _handleSlot.ActiveHandle;
                if (ReferenceEquals(current, handle) && Volatile.Read(ref handle.State) == 1)
                {
                    MediaOpened?.Invoke(this, new MediaOpenedEventArgs(path));
                }
            });

            if (_autoPlayCached)
            {
                Play();
            }

            return true;
        }

        public void OpenUri(Uri uri)
        {
            if (uri.IsFile)
            {
                Open(uri.LocalPath);
            }
            else
            {
                Open(uri.ToString());
            }
        }

        public void Play()
        {
            var handle = _handleSlot.ActiveHandle;
            if (handle == null || Volatile.Read(ref handle.State) != 1)
            {
                return;
            }

            var seq = Interlocked.Increment(ref _commandSequence);
            Volatile.Write(ref handle.LatestPlayCommandSeq, seq);
            handle.IsPauseTransitionPending = false;
            handle.IsPlayTransitionPending = true;
            EnqueueCommand(new PlayerCommand(PlayerCommandKind.Play, handle, seq, Completion: null));
        }

        public void Pause()
        {
            var handle = _handleSlot.ActiveHandle;
            if (handle == null || Volatile.Read(ref handle.State) != 1)
            {
                return;
            }

            var seq = Interlocked.Increment(ref _commandSequence);
            Volatile.Write(ref handle.LatestPauseCommandSeq, seq);
            handle.IsPlayTransitionPending = false;
            handle.IsPauseTransitionPending = true;
            EnqueueCommand(new PlayerCommand(PlayerCommandKind.Pause, handle, seq, Completion: null));
        }

        public void Stop()
        {
            lock (_pendingSeekLock)
            {
                _pendingSeek = null;
            }
            var handle = _handleSlot.ActiveHandle;
            if (handle != null && Volatile.Read(ref handle.State) == 1)
            {
                var seq = Interlocked.Increment(ref _commandSequence);
                handle.IsPlayTransitionPending = false;
                handle.IsPauseTransitionPending = false;
                handle.IsStopTransitionPending = true;
                _timeline.OnMediaOpened(handle.Player.Length);
                var stopCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref handle.PendingStopTask, stopCompletion.Task);
                EnqueueCommand(new PlayerCommand(PlayerCommandKind.Stop, handle, seq, stopCompletion));
            }
            else
            {
                _timeline.Reset(0L);
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                ClearVideoRenderer();
            }
            else
            {
                Dispatcher.UIThread.Post(ClearVideoRenderer);
            }
        }

        /// <summary>
        /// Detaches the active media player immediately without blocking the UI thread, clears the rendered frame,
        /// and disposes the native FFmpeg format/codec contexts on the background teardown queue so the underlying
        /// temp file handle is closed before <paramref name="onTeardownCompleted"/> runs.
        /// </summary>
        public void ResetMedia(Action? onTeardownCompleted = null)
        {
            lock (_pendingSeekLock)
            {
                _pendingSeek = null;
            }
            _timeline.Reset(0L);
            CancelOpenGeneration();
            ClearQueuedCommands();

            _handleSlot.AdvanceGenerationAndDetach(out var oldHandle, onDetached: () =>
            {
                lock (_mediaStateLock)
                {
                    _hasMediaLoaded = false;
                    _currentMediaPath = null;
                }
            });
            ReleaseHandle(oldHandle, onTeardownCompleted);

            if (Dispatcher.UIThread.CheckAccess())
            {
                ClearVideoRenderer();
            }
            else
            {
                Dispatcher.UIThread.Post(ClearVideoRenderer);
            }
        }

        public bool StepForward() => ActivePlayer?.StepForward() ?? false;
        public bool StepBackward() => ActivePlayer?.StepBackward() ?? false;

        public void TogglePlayPause()
        {
            if (IsPlaying)
            {
                Pause();
            }
            else
            {
                Play();
            }
        }

        public void Seek(float positionPercent)
        {
            var handle = _handleSlot.ActiveHandle;
            if (handle == null || Volatile.Read(ref handle.State) != 1)
            {
                return;
            }

            var clamped = Math.Clamp(positionPercent, 0f, 1f);
            var effectiveDurationMs = handle.Player.Length > 0 ? handle.Player.Length : _timeline.DurationMs;
            if (effectiveDurationMs > 0)
            {
                _timeline.SetDurationMs(effectiveDurationMs);
            }
            var targetMs = effectiveDurationMs > 0
                ? (long)Math.Round(clamped * (double)effectiveDurationMs)
                : 0L;
            var seekGen = _timeline.BeginSeek(targetMs);

            lock (_pendingSeekLock)
            {
                if (!ReferenceEquals(_handleSlot.ActiveHandle, handle) || Volatile.Read(ref handle.State) != 1)
                {
                    return;
                }

                _pendingSeek = new PendingSeekRequest(handle, seekGen, clamped);
            }

            var seq = Interlocked.Increment(ref _commandSequence);
            EnqueueCommand(new PlayerCommand(PlayerCommandKind.Seek, handle, seq, Completion: null));
        }

        private void ClearQueuedCommands()
        {
            List<TaskCompletionSource>? completions = null;
            lock (_commandLock)
            {
                while (_commandQueue.Count > 0)
                {
                    var cmd = _commandQueue.Dequeue();
                    if (cmd.Completion != null)
                    {
                        (completions ??= new List<TaskCompletionSource>()).Add(cmd.Completion);
                    }
                }

                _lastEnqueuedWasSeek = false;
                _lastEnqueuedSeekHandle = null;
            }

            if (completions != null)
            {
                for (var i = 0; i < completions.Count; i++)
                {
                    completions[i].TrySetResult();
                }
            }
        }

        private void EnqueueCommand(PlayerCommand command)
        {
            var shouldStart = false;
            lock (_commandLock)
            {
                if (command.Kind == PlayerCommandKind.Seek
                    && _lastEnqueuedWasSeek
                    && ReferenceEquals(_lastEnqueuedSeekHandle, command.Handle))
                {
                    return;
                }

                _commandQueue.Enqueue(command);
                _lastEnqueuedWasSeek = command.Kind == PlayerCommandKind.Seek;
                _lastEnqueuedSeekHandle = command.Kind == PlayerCommandKind.Seek ? command.Handle : null;

                if (Interlocked.CompareExchange(ref _commandPumpRunning, 1, 0) == 0)
                {
                    shouldStart = true;
                }
            }

            if (shouldStart)
            {
                AsyncTaskObserver.Observe(
                    Task.Run(ProcessPlayerCommandsAsync),
                    "VideoPlayerControl.CommandQueue");
            }
        }

        private async Task ProcessPlayerCommandsAsync()
        {
            try
            {
                while (true)
                {
                    PlayerCommand command;
                    lock (_commandLock)
                    {
                        if (_commandQueue.Count == 0)
                        {
                            _lastEnqueuedWasSeek = false;
                            _lastEnqueuedSeekHandle = null;
                            Interlocked.Exchange(ref _commandPumpRunning, 0);
                            return;
                        }

                        command = _commandQueue.Dequeue();
                        if (_commandQueue.Count == 0)
                        {
                            _lastEnqueuedWasSeek = false;
                            _lastEnqueuedSeekHandle = null;
                        }
                    }

                    await ExecutePlayerCommandAsync(command).ConfigureAwait(false);
                }
            }
            catch
            {
                Interlocked.Exchange(ref _commandPumpRunning, 0);
                var restart = false;
                lock (_commandLock)
                {
                    if (_commandQueue.Count > 0 && Interlocked.CompareExchange(ref _commandPumpRunning, 1, 0) == 0)
                    {
                        restart = true;
                    }
                }

                if (restart)
                {
                    AsyncTaskObserver.Observe(
                        Task.Run(ProcessPlayerCommandsAsync),
                        "VideoPlayerControl.CommandQueue");
                }

                throw;
            }
        }

        private async Task ExecutePlayerCommandAsync(PlayerCommand command)
        {
            var handle = command.Handle;
            switch (command.Kind)
            {
                case PlayerCommandKind.Play:
                    try
                    {
                        await WaitForPendingStopAsync(handle).ConfigureAwait(false);
                        if (Volatile.Read(ref handle.State) == 1 && ReferenceEquals(_handleSlot.ActiveHandle, handle))
                        {
                            handle.IsStopTransitionPending = false;
                            handle.Player.Play();
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug($"Error starting video playback: {ex.Message}");
                    }
                    finally
                    {
                        if (Volatile.Read(ref handle.LatestPlayCommandSeq) == command.Sequence)
                        {
                            handle.IsPlayTransitionPending = false;
                        }
                    }
                    break;

                case PlayerCommandKind.Pause:
                    try
                    {
                        if (Volatile.Read(ref handle.State) == 1 && ReferenceEquals(_handleSlot.ActiveHandle, handle))
                        {
                            handle.Player.Pause();
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug($"Error pausing video playback: {ex.Message}");
                    }
                    finally
                    {
                        if (Volatile.Read(ref handle.LatestPauseCommandSeq) == command.Sequence)
                        {
                            handle.IsPauseTransitionPending = false;
                        }
                    }
                    break;

                case PlayerCommandKind.Stop:
                    try
                    {
                        var stopTask = SharedTeardownQueue.EnqueueTeardownAsync(() =>
                        {
                            try
                            {
                                if (Volatile.Read(ref handle.State) == 1)
                                {
                                    VideoPreviewService.SafeStopPlayer(handle.Player);
                                }
                            }
                            finally
                            {
                                handle.IsStopTransitionPending = false;
                            }
                        });
                        try
                        {
                            await stopTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    }
                    finally
                    {
                        command.Completion?.TrySetResult();
                    }
                    break;

                case PlayerCommandKind.Seek:
                    PendingSeekRequest? pending;
                    lock (_pendingSeekLock)
                    {
                        if (!ReferenceEquals(_handleSlot.ActiveHandle, handle)
                            || Volatile.Read(ref handle.State) != 1
                            || _pendingSeek == null
                            || !ReferenceEquals(_pendingSeek.Handle, handle))
                        {
                            break;
                        }

                        pending = _pendingSeek;
                        _pendingSeek = null;
                    }

                    var target = pending.Percent;
                    var currentSeekGen = pending.SeekGeneration;

                    await WaitForPendingStopAsync(handle).ConfigureAwait(false);
                    if (!ReferenceEquals(_handleSlot.ActiveHandle, handle) || Volatile.Read(ref handle.State) != 1)
                    {
                        break;
                    }

                    try
                    {
                        handle.IsStopTransitionPending = false;
                        VideoPreviewService.SafeSeekPlayer(handle.Player, target);

                        // Post FIFO seek barrier BEFORE ShowFrameAtCurrentPosition so all stale pre-seek frames
                        // already queued on the UI dispatcher are drained before the barrier opens, while the
                        // seeked paused frame (or first post-seek playback frame) arrives after the barrier.
                        Dispatcher.UIThread.Post(() =>
                        {
                            _timeline.MarkSeekBarrierReached(currentSeekGen, Environment.TickCount64);
                        });

                        if (!handle.Player.IsPlaying
                            && !handle.IsPlayTransitionPending
                            && Volatile.Read(ref handle.State) == 1)
                        {
                            handle.Player.ShowFrameAtCurrentPosition();
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug($"Error seeking video player: {ex.Message}");
                        Dispatcher.UIThread.Post(() =>
                        {
                            _timeline.MarkSeekBarrierReached(currentSeekGen, Environment.TickCount64);
                        });
                    }
                    break;
            }
        }

        private static async Task WaitForPendingStopAsync(PlayerHandle handle)
        {
            var pendingStop = Volatile.Read(ref handle.PendingStopTask);
            if (pendingStop == null || pendingStop.IsCompleted)
            {
                return;
            }

            try
            {
                await pendingStop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Debug($"Error awaiting pending video stop transition: {ex.Message}");
            }
        }

        public void ToggleMute()
        {
            if (ActivePlayer != null)
            {
                if (Volume > 0)
                {
                    _previousVolume = Volume;
                    Volume = 0;
                }
                else
                {
                    Volume = _previousVolume;
                }
            }
        }

        private void Cleanup()
        {
            ResetMedia();

            DisposeVideoRenderer();

            _isInitialized = false;
        }
    }
}
