using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FFmpegVideoPlayer.Core;
using Avalonia.FFmpegVideoPlayer;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Multimedia;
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
            Seek,
            RestartLoop
        }

        private readonly record struct PlayerCommand(
            PlayerCommandKind Kind,
            PlayerHandle Handle,
            long Sequence,
            TaskCompletionSource? Completion,
            TaskCompletionSource<bool>? BoolCompletion = null,
            CancellationToken CommandToken = default)
        {
            public PlayerCommand(
                PlayerCommandKind kind,
                PlayerHandle handle,
                long sequence,
                TaskCompletionSource? completion)
                : this(kind, handle, sequence, completion, null, default)
            {
            }
        }

        private sealed class PendingFrame : IDisposable
        {
            private FrameEventArgs? _frame;

            public PendingFrame(PlayerHandle handle, FrameEventArgs frame, double fallbackPositionMs)
            {
                Handle = handle;
                _frame = frame;
                FallbackPositionMs = fallbackPositionMs;
            }

            public PlayerHandle Handle { get; }
            public double FallbackPositionMs { get; }
            public FrameEventArgs? Frame => Volatile.Read(ref _frame);

            public void Dispose()
            {
                Interlocked.Exchange(ref _frame, null)?.Dispose();
            }
        }

        private sealed record PendingPositionUpdate(
            PlayerHandle Handle,
            double ReportedPositionMs,
            bool IsPlaying);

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
        private readonly object _thumbnailPoolLock = new();
        private CancellationTokenSource? _openCts;
        private long _commandSequence;
        private int _commandPumpRunning;
        private bool _lastEnqueuedWasSeek;
        private PlayerHandle? _lastEnqueuedSeekHandle;
        private VideoRendererSlot? _videoRendererSlot;
        private VideoFrameBufferPool? _thumbnailPool;
        private WriteableBitmap? _thumbnailBitmap;
        private Image? _thumbnailImage;
        private PendingFrame? _pendingFrame;
        private int _frameDispatchPending;
        private PendingPositionUpdate? _pendingPosition;
        private int _positionDispatchPending;
        private int _cachedDisplayMaxWidth;
        private int _cachedDisplayMaxHeight;
        private Border? _videoBorder;
        private string? _currentMediaPath;
        private volatile bool _hasMediaLoaded;
        private volatile bool _isInitialized;
        private bool _isPropertyChangedSubscribed;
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
            _isPropertyChangedSubscribed = true;
        }

        private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        {
            if (!_isPropertyChangedSubscribed)
            {
                PropertyChanged += OnPropertyChanged;
                _isPropertyChangedSubscribed = true;
            }

            if (!string.IsNullOrEmpty(Source))
            {
                InitializePlayer();
            }
        }

        private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        {
            Cleanup();
        }

        private VideoFrameBufferPool GetOrCreateThumbnailPool()
        {
            lock (_thumbnailPoolLock)
            {
                return _thumbnailPool ??= new VideoFrameBufferPool();
            }
        }

        private void DisposeThumbnailPool()
        {
            VideoFrameBufferPool? pool;
            lock (_thumbnailPoolLock)
            {
                pool = _thumbnailPool;
                _thumbnailPool = null;
            }
            pool?.Dispose();
        }

        private const int DefaultUnlaidOutThumbnailWidth = 1280;
        private const int DefaultUnlaidOutThumbnailHeight = 720;

        private void CaptureDisplayPixelBounds()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                return;
            }

            if (Bounds.Width > 0 && Bounds.Height > 0)
            {
                double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
                int maxW = Math.Max(1, (int)Math.Ceiling(Bounds.Width * scaling));
                int maxH = Math.Max(1, (int)Math.Ceiling(Bounds.Height * scaling));
                Volatile.Write(ref _cachedDisplayMaxWidth, maxW);
                Volatile.Write(ref _cachedDisplayMaxHeight, maxH);
            }
            else
            {
                Volatile.Write(ref _cachedDisplayMaxWidth, DefaultUnlaidOutThumbnailWidth);
                Volatile.Write(ref _cachedDisplayMaxHeight, DefaultUnlaidOutThumbnailHeight);
            }
        }

        private FFmpegMediaPlayer CreateMediaPlayerInstance()
        {
            Func<int, int, IAudioPlayer?> func = _audioPlayerFactoryFunc ??
                ((sr, ch) => PlatformAudioBackendFactory.Default.TryCreateStreamingPlayer(
                    sr,
                    ch,
                    message => Logger.Warning($"Failed to initialize audio player for video: {message}")));

            var mediaPlayer = new FFmpegMediaPlayer(static action => action(), func);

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

        private void EnsureInitializedForMedia()
        {
            if (_isInitialized)
            {
                return;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                InitializePlayer();
            }
            else
            {
                Dispatcher.UIThread.Post(InitializePlayer);
            }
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
                IsVisible = true;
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
            if (_thumbnailImage != null)
            {
                _thumbnailImage.Source = null;
            }
            DisposeThumbnailBitmapOnUi();

            var slot = AcquireVideoRendererSlot();
            if (slot == null)
            {
                return;
            }

            try
            {
                if (_videoBorder != null && slot.Renderer is Control rendererControl && !ReferenceEquals(_videoBorder.Child, rendererControl))
                {
                    _videoBorder.Child = rendererControl;
                }
                slot.Renderer.Clear();
            }
            finally
            {
                slot.Release();
            }
        }

        private void DisposeThumbnailBitmapOnUi()
        {
            var bitmap = Interlocked.Exchange(ref _thumbnailBitmap, null);
            if (bitmap == null)
            {
                return;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                bitmap.Dispose();
            }
            else
            {
                Dispatcher.UIThread.Post(bitmap.Dispose);
            }
        }

        private void ClearThumbnailPresentation()
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                if (_thumbnailImage != null)
                {
                    _thumbnailImage.Source = null;
                }
                Interlocked.Exchange(ref _thumbnailBitmap, null)?.Dispose();
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_thumbnailImage != null)
                    {
                        _thumbnailImage.Source = null;
                    }
                    Interlocked.Exchange(ref _thumbnailBitmap, null)?.Dispose();
                });
            }
        }

        private unsafe void PresentPooledThumbnailOnUi(PooledVideoFrame pooledFrame)
        {
            int width = pooledFrame.Width;
            int height = pooledFrame.Height;
            int stride = pooledFrame.Stride;
            if (width <= 0 || height <= 0 || stride <= 0)
            {
                return;
            }

            if (_thumbnailBitmap == null
                || _thumbnailBitmap.PixelSize.Width != width
                || _thumbnailBitmap.PixelSize.Height != height)
            {
                _thumbnailBitmap?.Dispose();
                _thumbnailBitmap = new WriteableBitmap(
                    new PixelSize(width, height),
                    new Vector(96, 96),
                    PixelFormat.Bgra8888,
                    AlphaFormat.Unpremul);
            }

            using (var fb = _thumbnailBitmap.Lock())
            {
                ReadOnlySpan<byte> src = pooledFrame.Span;
                int copyRowBytes = Math.Min(stride, fb.RowBytes);
                int rows = Math.Min(height, _thumbnailBitmap.PixelSize.Height);
                byte* dstBase = (byte*)fb.Address;

                if (stride == fb.RowBytes && copyRowBytes == stride && rows == height)
                {
                    long totalBytes = (long)stride * height;
                    fixed (byte* srcPtr = src)
                    {
                        Buffer.MemoryCopy(srcPtr, dstBase, totalBytes, totalBytes);
                    }
                }
                else
                {
                    fixed (byte* srcBase = src)
                    {
                        for (int y = 0; y < rows; y++)
                        {
                            Buffer.MemoryCopy(
                                srcBase + ((long)y * stride),
                                dstBase + ((long)y * fb.RowBytes),
                                fb.RowBytes,
                                copyRowBytes);
                        }
                    }
                }
            }

            if (_thumbnailImage == null)
            {
                _thumbnailImage = new Image
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    Stretch = VideoStretch
                };
            }
            else if (_thumbnailImage.Stretch != VideoStretch)
            {
                _thumbnailImage.Stretch = VideoStretch;
            }

            if (!ReferenceEquals(_thumbnailImage.Source, _thumbnailBitmap))
            {
                _thumbnailImage.Source = _thumbnailBitmap;
            }

            if (_videoBorder != null && !ReferenceEquals(_videoBorder.Child, _thumbnailImage))
            {
                _videoBorder.Child = _thumbnailImage;
            }

            _thumbnailImage.InvalidateVisual();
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
                if (!string.IsNullOrEmpty(text))
                {
                    if (!_isInitialized)
                    {
                        InitializePlayer();
                    }
                    else
                    {
                        AsyncTaskObserver.Observe(OpenAsync(text), "VideoPlayerControl.SourceChangedOpen");
                    }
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
                    if (_thumbnailImage != null)
                    {
                        _thumbnailImage.Stretch = stretch;
                    }
                }
            }
            else if (e.Property == RenderingModeProperty)
            {
                if (_isInitialized)
                {
                    SetupVideoRenderer();
                }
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
            var handle = _handleSlot.ActiveHandle;
            if (handle == null
                || Volatile.Read(ref handle.State) != 1
                || handle.IsStopTransitionPending
                || !ReferenceEquals(sender, handle.Player))
            {
                return;
            }

            var lengthMs = handle.Player.Length;
            if (lengthMs > 0)
            {
                _timeline.SetDurationMs(lengthMs);
            }

            double reportedMs = lengthMs > 0
                ? Math.Max(0.0, e.Position * (double)lengthMs)
                : VideoPreviewService.TryGetPlayerPositionMs(handle.Player);

            bool isPlaying = IsPlaying;
            if (Dispatcher.UIThread.CheckAccess()
                && Volatile.Read(ref _positionDispatchPending) == 0
                && Volatile.Read(ref _pendingPosition) == null)
            {
                ApplyPositionUpdateOnUi(handle, reportedMs, isPlaying);
                return;
            }

            Volatile.Write(ref _pendingPosition, new PendingPositionUpdate(handle, reportedMs, isPlaying));
            if (Interlocked.CompareExchange(ref _positionDispatchPending, 1, 0) == 0)
            {
                Dispatcher.UIThread.Post(DrainPendingPosition);
            }
        }

        private void DrainPendingPosition()
        {
            while (true)
            {
                var pending = Interlocked.Exchange(ref _pendingPosition, null);
                if (pending == null)
                {
                    Interlocked.Exchange(ref _positionDispatchPending, 0);
                    if (Volatile.Read(ref _pendingPosition) != null
                        && Interlocked.CompareExchange(ref _positionDispatchPending, 1, 0) == 0)
                    {
                        continue;
                    }
                    return;
                }

                ApplyPositionUpdateOnUi(pending.Handle, pending.ReportedPositionMs, pending.IsPlaying);
                Interlocked.Exchange(ref _positionDispatchPending, 0);
                if (Volatile.Read(ref _pendingPosition) != null
                    && Interlocked.CompareExchange(ref _positionDispatchPending, 1, 0) == 0)
                {
                    Dispatcher.UIThread.Post(DrainPendingPosition);
                }
                return;
            }
        }

        private void ApplyPositionUpdateOnUi(PlayerHandle handle, double reportedMs, bool isPlaying)
        {
            if (!IsSenderActivePlayer(handle.Player))
            {
                return;
            }

            if (_timeline.OnPositionChangedFromPlayer(reportedMs, isPlaying, out var effectiveMs))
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

        private void ClearPendingFramesAndPosition()
        {
            Interlocked.Exchange(ref _pendingFrame, null)?.Dispose();
            Volatile.Write(ref _pendingPosition, null);
        }

        private void OnFrameReady(object? sender, FrameEventArgs e)
        {
            var handle = _handleSlot.ActiveHandle;
            if (handle == null
                || Volatile.Read(ref handle.State) == 2
                || handle.IsStopTransitionPending
                || !ReferenceEquals(sender, handle.Player))
            {
                e.Dispose();
                return;
            }

            double fallbackMs = VideoPreviewService.TryGetPlayerPositionMs(handle.Player);
            var incoming = new PendingFrame(handle, e, fallbackMs);

            if (Dispatcher.UIThread.CheckAccess()
                && Volatile.Read(ref _frameDispatchPending) == 0
                && Volatile.Read(ref _pendingFrame) == null)
            {
                RenderPendingFrameOnUi(incoming);
                return;
            }

            var superseded = Interlocked.Exchange(ref _pendingFrame, incoming);
            superseded?.Dispose();

            if (Interlocked.CompareExchange(ref _frameDispatchPending, 1, 0) == 0)
            {
                Dispatcher.UIThread.Post(DrainPendingFrame);
            }
        }

        private void DrainPendingFrame()
        {
            while (true)
            {
                var pending = Interlocked.Exchange(ref _pendingFrame, null);
                if (pending == null)
                {
                    Interlocked.Exchange(ref _frameDispatchPending, 0);
                    if (Volatile.Read(ref _pendingFrame) != null
                        && Interlocked.CompareExchange(ref _frameDispatchPending, 1, 0) == 0)
                    {
                        continue;
                    }
                    return;
                }

                RenderPendingFrameOnUi(pending);
                Interlocked.Exchange(ref _frameDispatchPending, 0);
                if (Volatile.Read(ref _pendingFrame) != null
                    && Interlocked.CompareExchange(ref _frameDispatchPending, 1, 0) == 0)
                {
                    Dispatcher.UIThread.Post(DrainPendingFrame);
                }
                return;
            }
        }

        private void RenderPendingFrameOnUi(PendingFrame pending)
        {
            try
            {
                var handle = pending.Handle;
                var current = _handleSlot.ActiveHandle;
                if (!ReferenceEquals(current, handle)
                    || Volatile.Read(ref handle.State) == 2
                    || handle.IsStopTransitionPending)
                {
                    return;
                }

                var frame = pending.Frame;
                if (frame == null)
                {
                    return;
                }

                var rendererSlot = AcquireVideoRendererSlot();
                if (rendererSlot != null)
                {
                    try
                    {
                        if (_videoBorder != null
                            && rendererSlot.Renderer is Control rendererControl
                            && !ReferenceEquals(_videoBorder.Child, rendererControl))
                        {
                            _videoBorder.Child = rendererControl;
                            if (_thumbnailImage != null)
                            {
                                _thumbnailImage.Source = null;
                            }
                            Interlocked.Exchange(ref _thumbnailBitmap, null)?.Dispose();
                        }
                        rendererSlot.Renderer.RenderFrame(frame.Data, frame.Width, frame.Height, frame.Stride);
                    }
                    finally
                    {
                        rendererSlot.Release();
                    }
                }

                if (Volatile.Read(ref handle.State) == 1
                    && _timeline.OnFramePresented(pending.FallbackPositionMs, out var effectiveMs))
                {
                    PositionUpdated?.Invoke(this, effectiveMs);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_frameRenderErrorLogged)
                {
                    _frameRenderErrorLogged = true;
                    Logger.Warning($"Failed to render video frame (suppressing future render errors): {ex.Message}");
                }
            }
            finally
            {
                pending.Dispose();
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
            ClearPendingFramesAndPosition();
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

        public Task<bool> TryDisplayFastThumbnailAsync(
            string filePath,
            TimeSpan position,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filePath) || cancellationToken.IsCancellationRequested || !File.Exists(filePath))
            {
                return Task.FromResult(false);
            }

            if (!IsVisible)
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    IsVisible = true;
                }
                else
                {
                    Dispatcher.UIThread.Post(() => IsVisible = true);
                }
            }

            CaptureDisplayPixelBounds();
            int maxWidth = Volatile.Read(ref _cachedDisplayMaxWidth);
            int maxHeight = Volatile.Read(ref _cachedDisplayMaxHeight);
            long expectedGeneration = BeginOpenGeneration(cancellationToken, out var thumbCts);

            return DisplayFastThumbnailCoreAsync(
                filePath,
                seekableStream: null,
                position,
                maxWidth,
                maxHeight,
                expectedGeneration,
                thumbCts);
        }

        public Task<bool> TryDisplayFastThumbnailAsync(
            Stream seekableStream,
            TimeSpan position,
            CancellationToken cancellationToken = default)
        {
            if (seekableStream == null
                || !seekableStream.CanRead
                || !seekableStream.CanSeek
                || cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(false);
            }

            if (!IsVisible)
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    IsVisible = true;
                }
                else
                {
                    Dispatcher.UIThread.Post(() => IsVisible = true);
                }
            }

            CaptureDisplayPixelBounds();
            int maxWidth = Volatile.Read(ref _cachedDisplayMaxWidth);
            int maxHeight = Volatile.Read(ref _cachedDisplayMaxHeight);
            long expectedGeneration = BeginOpenGeneration(cancellationToken, out var thumbCts);

            return DisplayFastThumbnailCoreAsync(
                filePath: null,
                seekableStream,
                position,
                maxWidth,
                maxHeight,
                expectedGeneration,
                thumbCts);
        }

        private async Task<bool> DisplayFastThumbnailCoreAsync(
            string? filePath,
            Stream? seekableStream,
            TimeSpan position,
            int maxWidth,
            int maxHeight,
            long expectedGeneration,
            CancellationTokenSource thumbCts)
        {
            PooledVideoFrame? pooledFrame = null;
            try
            {
                var token = thumbCts.Token;
                var pool = GetOrCreateThumbnailPool();

                VideoThumbnailMetadata? metadata = null;
                string? error = null;
                bool extracted = await Task.Run(() =>
                {
                    if (token.IsCancellationRequested || _handleSlot.CurrentGeneration != expectedGeneration)
                    {
                        return false;
                    }

                    return seekableStream != null
                        ? VideoPreviewService.TryExtractFastThumbnail(
                            seekableStream,
                            position,
                            maxWidth,
                            maxHeight,
                            pool,
                            out pooledFrame,
                            out metadata,
                            out error,
                            token)
                        : VideoPreviewService.TryExtractFastThumbnail(
                            filePath!,
                            position,
                            maxWidth,
                            maxHeight,
                            pool,
                            out pooledFrame,
                            out metadata,
                            out error,
                            token);
                }, token).ConfigureAwait(false);

                if (!extracted
                    || pooledFrame == null
                    || token.IsCancellationRequested
                    || _handleSlot.CurrentGeneration != expectedGeneration)
                {
                    if (!extracted && !string.IsNullOrWhiteSpace(error))
                    {
                        Logger.Debug($"Fast video thumbnail extraction failed: {error}");
                    }
                    return false;
                }

                if (metadata != null && metadata.DurationSeconds > 0.0)
                {
                    _timeline.SetDurationMs((long)Math.Round(metadata.DurationSeconds * 1000.0));
                }

                var frameToPresent = pooledFrame;
                if (Dispatcher.UIThread.CheckAccess())
                {
                    if (!token.IsCancellationRequested && _handleSlot.CurrentGeneration == expectedGeneration)
                    {
                        PresentPooledThumbnailOnUi(frameToPresent);
                        return true;
                    }
                    return false;
                }

                bool presented = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || _handleSlot.CurrentGeneration != expectedGeneration)
                    {
                        return false;
                    }

                    PresentPooledThumbnailOnUi(frameToPresent);
                    return true;
                });
                return presented;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Debug($"Fast video thumbnail display failed: {ex.Message}");
                return false;
            }
            finally
            {
                pooledFrame?.Dispose();
                ReleaseOpenCts(thumbCts);
            }
        }

        private async Task<bool> TryDisplayFirstFrameThumbnailAsync(string path, long expectedGeneration, CancellationToken cancellationToken)
        {
            PooledVideoFrame? pooledFrame = null;
            try
            {
                int maxWidth = Volatile.Read(ref _cachedDisplayMaxWidth);
                int maxHeight = Volatile.Read(ref _cachedDisplayMaxHeight);
                var pool = GetOrCreateThumbnailPool();

                if (!VideoPreviewService.TryExtractFastThumbnail(
                    path,
                    TimeSpan.Zero,
                    maxWidth,
                    maxHeight,
                    pool,
                    out pooledFrame,
                    out var metadata,
                    out _,
                    cancellationToken)
                    || pooledFrame == null)
                {
                    return false;
                }

                if (cancellationToken.IsCancellationRequested || _handleSlot.CurrentGeneration != expectedGeneration)
                {
                    return false;
                }

                if (metadata != null && metadata.DurationSeconds > 0.0)
                {
                    _timeline.SetDurationMs((long)Math.Round(metadata.DurationSeconds * 1000.0));
                }

                if (Dispatcher.UIThread.CheckAccess())
                {
                    PresentPooledThumbnailOnUi(pooledFrame);
                    return true;
                }

                PooledVideoFrame frameForUi = pooledFrame;
                pooledFrame = null;
                int frameReleased = 0;
                void ReleaseFrameOnce()
                {
                    if (Interlocked.Exchange(ref frameReleased, 1) == 0)
                    {
                        frameForUi.Dispose();
                    }
                }

                DispatcherOperation<bool> op;
                try
                {
                    op = Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        try
                        {
                            if (cancellationToken.IsCancellationRequested || _handleSlot.CurrentGeneration != expectedGeneration)
                            {
                                return false;
                            }

                            PresentPooledThumbnailOnUi(frameForUi);
                            return true;
                        }
                        finally
                        {
                            ReleaseFrameOnce();
                        }
                    }, DispatcherPriority.Normal, cancellationToken);
                }
                catch
                {
                    ReleaseFrameOnce();
                    throw;
                }

                Task<bool> opTask = op.GetTask();
                _ = opTask.ContinueWith(
                    static (_, state) => ((Action)state!)(),
                    (Action)ReleaseFrameOnce,
                    CancellationToken.None,
                    TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                return await opTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Debug($"Fast first-frame thumbnail fallback triggered for '{path}': {ex.Message}");
                return false;
            }
            finally
            {
                pooledFrame?.Dispose();
            }
        }

        public async Task<bool> OpenAsync(string path, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(path) || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            if (!_isInitialized)
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    InitializePlayer();
                }
                else
                {
                    await Dispatcher.UIThread.InvokeAsync(InitializePlayer);
                }
            }

            CaptureDisplayPixelBounds();
            var expectedGeneration = BeginOpenGeneration(cancellationToken, out var openCts);
            try
            {
                var openToken = openCts.Token;
                return await Task.Run(() => OpenCoreAsync(path, expectedGeneration, openToken), openToken).ConfigureAwait(false);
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

            if (Dispatcher.UIThread.CheckAccess())
            {
                if (!_isInitialized)
                {
                    InitializePlayer();
                }

                CaptureDisplayPixelBounds();
                var expectedGeneration = BeginOpenGeneration(CancellationToken.None, out var openCts);
                var openToken = openCts.Token;
                AsyncTaskObserver.Observe(
                    Task.Run(async () =>
                    {
                        try
                        {
                            await OpenCoreAsync(path, expectedGeneration, openToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            ReleaseOpenCts(openCts);
                        }
                    }),
                    "VideoPlayerControl.Open");
                return;
            }

            DispatcherOperation? initOperation = !_isInitialized
                ? Dispatcher.UIThread.InvokeAsync(InitializePlayer)
                : null;
            var bgGeneration = BeginOpenGeneration(CancellationToken.None, out var bgOpenCts);
            var bgOpenToken = bgOpenCts.Token;
            AsyncTaskObserver.Observe(
                Task.Run(async () =>
                {
                    try
                    {
                        if (initOperation != null)
                        {
                            await initOperation;
                        }

                        if (bgOpenToken.IsCancellationRequested || _handleSlot.CurrentGeneration != bgGeneration)
                        {
                            return;
                        }

                        if (!Dispatcher.UIThread.CheckAccess())
                        {
                            await Dispatcher.UIThread.InvokeAsync(CaptureDisplayPixelBounds);
                        }
                        else
                        {
                            CaptureDisplayPixelBounds();
                        }

                        if (bgOpenToken.IsCancellationRequested || _handleSlot.CurrentGeneration != bgGeneration)
                        {
                            return;
                        }

                        await OpenCoreAsync(path, bgGeneration, bgOpenToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        ReleaseOpenCts(bgOpenCts);
                    }
                }),
                "VideoPlayerControl.Open");
        }

        private async Task<bool> OpenCoreAsync(string path, long expectedGeneration, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path)
                || cancellationToken.IsCancellationRequested
                || _handleSlot.CurrentGeneration != expectedGeneration)
            {
                return false;
            }

            FFmpegRuntime.Initialize();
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
                    if (_autoPlayCached
                        || (!await TryDisplayFirstFrameThumbnailAsync(path, expectedGeneration, cancellationToken).ConfigureAwait(false)
                            && !cancellationToken.IsCancellationRequested
                            && Volatile.Read(ref handle.State) == 0
                            && _handleSlot.CurrentGeneration == expectedGeneration))
                    {
                        player.DecodeFirstFrame();
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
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
            EnsureInitializedForMedia();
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

        public Task<bool> TryRestartLoopAsync(CancellationToken cancellationToken = default)
        {
            var handle = _handleSlot.ActiveHandle;
            if (handle == null || Volatile.Read(ref handle.State) != 1)
            {
                return Task.FromResult(false);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<bool>(cancellationToken);
            }

            ClearPendingFramesAndPosition();
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var seq = Interlocked.Increment(ref _commandSequence);
            Volatile.Write(ref handle.LatestPlayCommandSeq, seq);
            handle.IsPauseTransitionPending = false;
            handle.IsPlayTransitionPending = true;
            EnqueueCommand(new PlayerCommand(PlayerCommandKind.RestartLoop, handle, seq, Completion: null, BoolCompletion: tcs, CommandToken: cancellationToken));
            return cancellationToken.CanBeCanceled ? tcs.Task.WaitAsync(cancellationToken) : tcs.Task;
        }

        public void Stop()
        {
            lock (_pendingSeekLock)
            {
                _pendingSeek = null;
            }
            ClearPendingFramesAndPosition();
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
            ClearPendingFramesAndPosition();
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
            List<TaskCompletionSource<bool>>? boolCompletions = null;
            lock (_commandLock)
            {
                while (_commandQueue.Count > 0)
                {
                    var cmd = _commandQueue.Dequeue();
                    if (cmd.Completion != null)
                    {
                        (completions ??= new List<TaskCompletionSource>()).Add(cmd.Completion);
                    }
                    if (cmd.BoolCompletion != null)
                    {
                        (boolCompletions ??= new List<TaskCompletionSource<bool>>()).Add(cmd.BoolCompletion);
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

            if (boolCompletions != null)
            {
                for (var i = 0; i < boolCompletions.Count; i++)
                {
                    boolCompletions[i].TrySetCanceled();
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
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Logger.Debug($"Error seeking video player: {ex.Message}");
                        Dispatcher.UIThread.Post(() =>
                        {
                            _timeline.MarkSeekBarrierReached(currentSeekGen, Environment.TickCount64);
                        });
                    }
                    break;

                case PlayerCommandKind.RestartLoop:
                    bool restarted = false;
                    bool cancelled = false;
                    try
                    {
                        await WaitForPendingStopAsync(handle).ConfigureAwait(false);
                        if (command.CommandToken.IsCancellationRequested)
                        {
                            cancelled = true;
                        }
                        else if (ReferenceEquals(_handleSlot.ActiveHandle, handle)
                            && Volatile.Read(ref handle.State) == 1)
                        {
                            handle.IsStopTransitionPending = false;
                            handle.IsPauseTransitionPending = false;
                            VideoPreviewService.SafeSeekPlayer(handle.Player, 0f);
                            long effectiveLength = handle.Player.Length > 0 ? handle.Player.Length : _timeline.DurationMs;
                            _timeline.OnMediaOpened(effectiveLength);
                            handle.Player.Play();
                            restarted = handle.Player.IsPlaying;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Logger.Debug($"Fast video loop restart failed; caller may fall back to reopen: {ex.Message}");
                    }
                    finally
                    {
                        if (Volatile.Read(ref handle.LatestPlayCommandSeq) == command.Sequence)
                        {
                            handle.IsPlayTransitionPending = false;
                        }

                        if (cancelled)
                        {
                            command.BoolCompletion?.TrySetCanceled(command.CommandToken.CanBeCanceled ? command.CommandToken : default);
                        }
                        else
                        {
                            command.BoolCompletion?.TrySetResult(restarted);
                        }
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
            ClearPendingFramesAndPosition();
            ClearThumbnailPresentation();
            DisposeThumbnailPool();
            DisposeVideoRenderer();

            if (_videoBorder != null)
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    _videoBorder.Child = null;
                }
                else
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_videoBorder != null)
                        {
                            _videoBorder.Child = null;
                        }
                    });
                }
            }

            if (_isPropertyChangedSubscribed)
            {
                PropertyChanged -= OnPropertyChanged;
                _isPropertyChangedSubscribed = false;
            }

            _isInitialized = false;
        }
    }
}
