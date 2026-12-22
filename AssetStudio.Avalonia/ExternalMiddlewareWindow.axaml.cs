#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Middleware;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public sealed partial class ExternalMiddlewareWindow : Window
{
    private readonly bool _autoScanOnOpen;
    private readonly IDialogService _dialogService;

    private DispatcherTimer? _audioTimer;
    private DispatcherTimer? _videoTimer;
    private bool _isUpdatingAudioSlider;
    private bool _isUpdatingVideoSlider;
    private bool _isClosed;

    public ExternalMiddlewareWindow()
        : this(new ExternalMiddlewareViewModel(), autoScanOnOpen: false, dialogService: null)
    {
    }

    public ExternalMiddlewareWindow(ExternalMiddlewareViewModel viewModel, bool autoScanOnOpen = false)
        : this(viewModel, autoScanOnOpen, dialogService: null)
    {
    }

    internal ExternalMiddlewareWindow(
        ExternalMiddlewareViewModel viewModel,
        bool autoScanOnOpen,
        IDialogService? dialogService)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _autoScanOnOpen = autoScanOnOpen;
        _dialogService = dialogService ?? new AvaloniaDialogService(this);

        InitializeComponent();
        InitializeMediaControls();
        ViewModel.SessionService.AttachPlaybackHost(new WindowPlaybackHostAdapter(this), ViewModel);

        DataContext = ViewModel;

        ViewModel.PickFolderAsync = PickFolderAsync;
        ViewModel.ShowMessageAsync = _dialogService.ShowMessageAsync;
        ViewModel.ShowErrorAsync = _dialogService.ShowErrorAsync;
        ViewModel.OpenFolderInShell = OpenFolderInShell;
        ViewModel.DispatchToUi = action => Dispatcher.UIThread.Post(action);
        ViewModel.ToggleAudioPlayPauseAsync = () => ViewModel.SessionService.ToggleAudioPlayPauseAsync(ViewModel);
        ViewModel.StopAudioPlayback = () => ViewModel.SessionService.StopAudioPlayback(ViewModel);
        ViewModel.ToggleVideoPlayPauseAsync = () => ViewModel.SessionService.ToggleVideoPlayPauseAsync(ViewModel);
        ViewModel.StopVideoPlayback = () => ViewModel.SessionService.StopVideoPlayback(ViewModel);
        ViewModel.PrepareVideoPreviewInteractiveAsync = () => ViewModel.SessionService.EnsureVideoPreviewPreparedAndOpenedAsync(ViewModel, autoPlay: false);
        ViewModel.RequestClose += OnRequestClose;
        ViewModel.PreviewSelectionChanged += OnPreviewSelectionChanged;
    }

    public ExternalMiddlewareViewModel ViewModel { get; }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (!_autoScanOnOpen || _isClosed)
        {
            return;
        }

        await AsyncTaskObserver.RunGuardedUiEventAsync(async () =>
        {
            if (!_isClosed && ViewModel.ScanCommand.CanExecute(null))
            {
                await ViewModel.ScanCommand.ExecuteAsync();
            }
        }, "ExternalMiddlewareWindow.OnOpened");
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
        ViewModel.ToggleAudioPlayPauseAsync = null;
        ViewModel.StopAudioPlayback = null;
        ViewModel.ToggleVideoPlayPauseAsync = null;
        ViewModel.StopVideoPlayback = null;
        ViewModel.PrepareVideoPreviewInteractiveAsync = null;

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

        if (AudioSeekSlider != null)
        {
            AudioSeekSlider.RemoveHandler(Thumb.DragStartedEvent, AudioSeekSlider_DragStarted);
            AudioSeekSlider.RemoveHandler(Thumb.DragCompletedEvent, AudioSeekSlider_DragCompleted);
        }

        if (VideoSeekSlider != null)
        {
            VideoSeekSlider.RemoveHandler(Thumb.DragStartedEvent, VideoSeekSlider_DragStarted);
            VideoSeekSlider.RemoveHandler(Thumb.DragCompletedEvent, VideoSeekSlider_DragCompleted);
        }

        if (ExternalVideoPlayer != null)
        {
            ExternalVideoPlayer.MediaEnded -= ExternalVideoPlayer_MediaEnded;
        }

        ViewModel.SessionService.CleanupPlaybackAndTempFiles();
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

    private void OnPreviewSelectionChanged()
        => ViewModel.SessionService.HandlePreviewSelectionChanged(ViewModel);

    private void OnRequestClose()
        => Close();

    private void AudioVolumeSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
        => ViewModel.SessionService.HandleAudioVolumeChanged(ViewModel, e.NewValue);

    private void AudioSeekSlider_DragStarted(object? sender, EventArgs e)
        => ViewModel.SessionService.BeginAudioSeekDrag();

    private void AudioSeekSlider_DragCompleted(object? sender, EventArgs e)
        => ViewModel.SessionService.CompleteAudioSeekDrag(ViewModel);

    private void AudioSeekSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingAudioSlider)
        {
            return;
        }

        ViewModel.SessionService.HandleAudioSeekValueChanged(ViewModel, e.NewValue);
    }

    private void AudioTimer_Tick(object? sender, EventArgs e)
        => ViewModel.SessionService.HandleAudioTimerTick(ViewModel);

    private void VideoVolumeSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
        => ViewModel.SessionService.HandleVideoVolumeChanged(ViewModel, e.NewValue);

    private void VideoSeekSlider_DragStarted(object? sender, EventArgs e)
        => ViewModel.SessionService.BeginVideoSeekDrag();

    private void VideoSeekSlider_DragCompleted(object? sender, EventArgs e)
        => ViewModel.SessionService.CompleteVideoSeekDrag();

    private void VideoSeekSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingVideoSlider)
        {
            return;
        }

        ViewModel.SessionService.HandleVideoSeekValueChanged(ViewModel, e.NewValue);
    }

    private void VideoTimer_Tick(object? sender, EventArgs e)
        => ViewModel.SessionService.HandleVideoTimerTick(ViewModel);

    private void ExternalVideoPlayer_MediaEnded(object? sender, EventArgs e)
        => ViewModel.SessionService.HandleVideoMediaEnded(ViewModel);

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

    private Task<string?> PickFolderAsync(string title, string? suggestedDirectory)
        => _dialogService.PickOpenFolderAsync(new FolderPickerRequest(
            title: title,
            allowMultiple: false,
            suggestedStartDirectory: suggestedDirectory));

    private void OpenFolderInShell(string path)
        => _ = _dialogService.OpenPathInExplorerAsync(path);

    private sealed class WindowPlaybackHostAdapter : IExternalMiddlewarePlaybackHost
    {
        private readonly ExternalMiddlewareWindow _window;

        public WindowPlaybackHostAdapter(ExternalMiddlewareWindow window)
        {
            _window = window;
        }

        public bool IsClosed => _window._isClosed;
        public bool HasVideoPlayer => _window.ExternalVideoPlayer != null;
        public bool VideoPlayerHasMediaLoaded => _window.ExternalVideoPlayer?.HasMediaLoaded == true;
        public bool VideoPlayerIsPlaying => _window.ExternalVideoPlayer?.IsPlaying == true;
        public string? VideoPlayerCurrentMediaPath => _window.ExternalVideoPlayer?.CurrentMediaPath;
        public long VideoPlayerPositionMs => _window.ExternalVideoPlayer?.Position ?? 0L;
        public long VideoPlayerDurationMs => _window.ExternalVideoPlayer?.Duration ?? 0L;

        public int VideoPlayerVolume
        {
            set
            {
                if (_window.ExternalVideoPlayer != null)
                {
                    _window.ExternalVideoPlayer.Volume = value;
                }
            }
        }

        public void PostToUi(Action action) => Dispatcher.UIThread.Post(action);
        public void StartAudioTimer() => _window._audioTimer?.Start();
        public void StopAudioTimer() => _window._audioTimer?.Stop();
        public void SetAudioSliderPermille(double permille) => _window.SetAudioSliderSafe(permille);
        public double? GetAudioSliderPermille() => _window.AudioSeekSlider?.Value;

        public void StartVideoTimer() => _window._videoTimer?.Start();
        public void StopVideoTimer() => _window._videoTimer?.Stop();
        public void SetVideoSliderPermille(double permille) => _window.SetVideoSliderSafe(permille);
        public double? GetVideoSliderPermille() => _window.VideoSeekSlider?.Value;

        public Task<bool> OpenVideoAsync(string filePath, CancellationToken cancellationToken)
            => _window.ExternalVideoPlayer != null
                ? _window.ExternalVideoPlayer.OpenAsync(filePath, cancellationToken)
                : Task.FromResult(false);

        public void PlayVideo() => _window.ExternalVideoPlayer?.Play();
        public void PauseVideo() => _window.ExternalVideoPlayer?.Pause();
        public void StopVideo() => _window.ExternalVideoPlayer?.Stop();
        public void SeekVideo(float normalizedPosition) => _window.ExternalVideoPlayer?.Seek(normalizedPosition);
        public void SetVideoFallbackDuration(long durationMs) => _window.ExternalVideoPlayer?.SetFallbackDuration(durationMs);

        public void ResetVideoMedia(Action? onTeardownCompleted)
        {
            if (_window.ExternalVideoPlayer != null)
            {
                _window.ExternalVideoPlayer.ResetMedia(onTeardownCompleted);
            }
            else
            {
                onTeardownCompleted?.Invoke();
            }
        }
    }
}
