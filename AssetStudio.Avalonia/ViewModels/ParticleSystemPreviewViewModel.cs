#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Input;
using AssetStudio.Avalonia.Services;
using SkiaSharp;

namespace AssetStudio.Avalonia.ViewModels;

public sealed class ParticleEmitterToggleItem : ViewModelBase
{
    private readonly Action<int, bool> _onEnabledChanged;
    private bool _isEnabled;
    private int _activeCount;

    public ParticleEmitterToggleItem(
        int index,
        string name,
        string moduleSummary,
        string blendLabel,
        bool isEnabled,
        Action<int, bool> onEnabledChanged)
    {
        Index = index;
        Name = name;
        ModuleSummary = moduleSummary;
        BlendLabel = blendLabel;
        _isEnabled = isEnabled;
        _onEnabledChanged = onEnabledChanged;
    }

    public int Index { get; }
    public string Name { get; }
    public string ModuleSummary { get; }
    public string BlendLabel { get; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value))
            {
                _onEnabledChanged(Index, value);
            }
        }
    }

    public int ActiveCount
    {
        get => _activeCount;
        private set => SetProperty(ref _activeCount, value);
    }

    public void UpdateActiveCount(int count)
    {
        ActiveCount = Math.Max(0, count);
    }
}

public sealed record ParticleSpeedOption(string DisplayName, double Multiplier);
public sealed record ParticleBlendOverrideOption(string DisplayName, ParticleBlendMode Mode);
public sealed record ParticleBackdropOption(string DisplayName, ParticleBackdropMode Mode);
public sealed record ParticlePreviewTargetOption(string Label, long PathId, string SourceFileKey);

/// <summary>
/// Pure MVVM ViewModel governing Interactive Unity ParticleSystem + ParticleSystemRenderer VFX Preview:
/// deterministic timeline playback/scrubbing, multi-emitter visibility toggles, 3D orbit/pan/zoom camera,
/// blend/backdrop overrides, and cross-platform SkiaSharp rendering (zero Avalonia UI dependencies).
/// </summary>
public sealed class ParticleSystemPreviewViewModel : ViewModelBase, IDisposable
{
    private readonly ParticleCameraState _camera = new();
    private readonly ParticleRenderOptions _renderOptions = new();
    private readonly ParticleSystemPreviewRenderer _renderer = new();
    private readonly object _renderSync = new();
    private double _uiStatsThrottleAccum;

    private ParticleEffectDocument? _document;
    private ParticleSystemSimulator? _simulator;
    private bool _isActive;
    private bool _isPlaying;
    private bool _isLooping = true;
    private double _playbackSpeed = 1.0;
    private ParticleSpeedOption _selectedSpeedOption;
    private ParticleBlendOverrideOption _selectedBlendOverrideOption;
    private ParticleBackdropOption _selectedBackdropOption;
    private double _currentTimeSeconds;
    private double _durationSeconds;
    private int _activeParticleCount;
    private string _title = string.Empty;
    private string _statusSummary = string.Empty;
    private string _diagnosticNotice = string.Empty;
    private bool _disposed;
    private bool _suppressTargetNotification;
    private ParticlePreviewTargetOption? _selectedTargetOption;

    public ParticleSystemPreviewViewModel()
    {
        Emitters = new BulkObservableCollection<ParticleEmitterToggleItem>();
        TargetOptions = new BulkObservableCollection<ParticlePreviewTargetOption>();

        SpeedOptions = new[]
        {
            new ParticleSpeedOption("0.25x", 0.25),
            new ParticleSpeedOption("0.5x", 0.5),
            new ParticleSpeedOption("1.0x", 1.0),
            new ParticleSpeedOption("2.0x", 2.0)
        };
        _selectedSpeedOption = SpeedOptions[2];

        BlendOverrideOptions = new[]
        {
            new ParticleBlendOverrideOption("Auto", ParticleBlendMode.Auto),
            new ParticleBlendOverrideOption("Alpha", ParticleBlendMode.AlphaBlend),
            new ParticleBlendOverrideOption("Additive", ParticleBlendMode.Additive),
            new ParticleBlendOverrideOption("Multiply", ParticleBlendMode.Multiply),
            new ParticleBlendOverrideOption("Premul", ParticleBlendMode.PremultipliedAlpha)
        };
        _selectedBlendOverrideOption = BlendOverrideOptions[0];

        BackdropOptions = new[]
        {
            new ParticleBackdropOption("Dark", ParticleBackdropMode.Dark),
            new ParticleBackdropOption("Midnight", ParticleBackdropMode.Midnight),
            new ParticleBackdropOption("Slate", ParticleBackdropMode.Slate),
            new ParticleBackdropOption("Checker", ParticleBackdropMode.Checker)
        };
        _selectedBackdropOption = BackdropOptions[0];

        TogglePlayPauseCommand = new RelayCommand(TogglePlayPause);
        RestartCommand = new RelayCommand(Restart);
        ResetCameraCommand = new RelayCommand(ResetCamera);
        ExportPngCommand = new RelayCommand(() => ExportPngRequested?.Invoke());
        ExportUnityCommand = new RelayCommand(() => ExportUnityRequested?.Invoke());
        CloseCommand = new RelayCommand(() =>
        {
            IsActive = false;
            CloseRequested?.Invoke();
        });
    }

    public event Action? FrameInvalidated;
    public event Action? CloseRequested;
    public event Action? ExportPngRequested;
    public event Action? ExportUnityRequested;
    public event Action<ParticlePreviewTargetOption>? TargetOptionSelected;

    public BulkObservableCollection<ParticleEmitterToggleItem> Emitters { get; }
    public BulkObservableCollection<ParticlePreviewTargetOption> TargetOptions { get; }
    public IReadOnlyList<ParticleSpeedOption> SpeedOptions { get; }
    public IReadOnlyList<ParticleBlendOverrideOption> BlendOverrideOptions { get; }
    public IReadOnlyList<ParticleBackdropOption> BackdropOptions { get; }

    public ICommand TogglePlayPauseCommand { get; }
    public ICommand RestartCommand { get; }
    public ICommand ResetCameraCommand { get; }
    public ICommand ExportPngCommand { get; }
    public ICommand ExportUnityCommand { get; }
    public ICommand CloseCommand { get; }

    public bool HasMultipleTargets => TargetOptions.Count > 1;

    public ParticlePreviewTargetOption? SelectedTargetOption
    {
        get => _selectedTargetOption;
        set
        {
            if (SetProperty(ref _selectedTargetOption, value) && !_suppressTargetNotification && value != null)
            {
                TargetOptionSelected?.Invoke(value);
            }
        }
    }

    public void SetTargetOptions(IReadOnlyList<ParticlePreviewTargetOption> options, int selectedIndex = 0)
    {
        _suppressTargetNotification = true;
        try
        {
            TargetOptions.ReplaceAll(options ?? Array.Empty<ParticlePreviewTargetOption>());
            _selectedTargetOption = TargetOptions.Count > 0
                ? TargetOptions[Math.Clamp(selectedIndex, 0, TargetOptions.Count - 1)]
                : null;
            OnPropertyChanged(nameof(SelectedTargetOption));
            OnPropertyChanged(nameof(HasMultipleTargets));
        }
        finally
        {
            _suppressTargetNotification = false;
        }
    }

    public ParticleCameraState Camera => _camera;

    public ParticleEffectDocument? Document
    {
        get => _document;
        private set => SetProperty(ref _document, value);
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (SetProperty(ref _isActive, value) && !value)
            {
                IsPlaying = false;
            }
        }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (SetProperty(ref _isPlaying, value))
            {
                OnPropertyChanged(nameof(PlayPauseButtonText));
            }
        }
    }

    public string PlayPauseButtonText => _isPlaying ? "Pause" : "Play";

    public bool IsLooping
    {
        get => _isLooping;
        set
        {
            if (SetProperty(ref _isLooping, value))
            {
                lock (_renderSync)
                {
                    if (_simulator != null)
                    {
                        _simulator.IsLooping = value;
                    }
                }
            }
        }
    }

    public double PlaybackSpeed
    {
        get => _playbackSpeed;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, 0.05, 8.0) : 1.0;
            if (SetProperty(ref _playbackSpeed, clamped))
            {
                for (int i = 0; i < SpeedOptions.Count; i++)
                {
                    if (Math.Abs(SpeedOptions[i].Multiplier - clamped) < 1e-4)
                    {
                        if (!ReferenceEquals(_selectedSpeedOption, SpeedOptions[i]))
                        {
                            _selectedSpeedOption = SpeedOptions[i];
                            OnPropertyChanged(nameof(SelectedSpeedOption));
                        }
                        break;
                    }
                }
            }
        }
    }

    public ParticleSpeedOption SelectedSpeedOption
    {
        get => _selectedSpeedOption;
        set
        {
            if (value == null) return;
            if (SetProperty(ref _selectedSpeedOption, value))
            {
                PlaybackSpeed = value.Multiplier;
            }
        }
    }

    public double CurrentTimeSeconds
    {
        get => _currentTimeSeconds;
        set
        {
            double clamped = _durationSeconds > 0.0
                ? Math.Clamp(double.IsFinite(value) ? value : 0.0, 0.0, _durationSeconds)
                : 0.0;
            if (Math.Abs(clamped - _currentTimeSeconds) <= 1e-6)
            {
                return;
            }

            _currentTimeSeconds = clamped;
            lock (_renderSync)
            {
                if (_simulator != null)
                {
                    _simulator.SeekTo((float)clamped);
                }
            }
            if (_simulator != null)
            {
                SyncEmitterStats();
            }

            OnPropertyChanged(nameof(CurrentTimeSeconds));
            OnPropertyChanged(nameof(TimeDisplayText));
            FrameInvalidated?.Invoke();
        }
    }

    public double DurationSeconds
    {
        get => _durationSeconds;
        private set
        {
            double safe = double.IsFinite(value) ? Math.Max(0.0, value) : 0.0;
            if (SetProperty(ref _durationSeconds, safe))
            {
                OnPropertyChanged(nameof(TimeDisplayText));
            }
        }
    }

    public string TimeDisplayText => string.Create(
        CultureInfo.InvariantCulture,
        $"{_currentTimeSeconds:F2}s / {_durationSeconds:F2}s");

    public bool ShowGrid
    {
        get => _renderOptions.ShowGrid;
        set
        {
            bool changed;
            lock (_renderSync)
            {
                changed = _renderOptions.ShowGrid != value;
                if (changed) _renderOptions.ShowGrid = value;
            }
            if (changed)
            {
                OnPropertyChanged(nameof(ShowGrid));
                FrameInvalidated?.Invoke();
            }
        }
    }

    public bool ShowEmitterShapes
    {
        get => _renderOptions.ShowEmitterShapes;
        set
        {
            bool changed;
            lock (_renderSync)
            {
                changed = _renderOptions.ShowEmitterShapes != value;
                if (changed) _renderOptions.ShowEmitterShapes = value;
            }
            if (changed)
            {
                OnPropertyChanged(nameof(ShowEmitterShapes));
                FrameInvalidated?.Invoke();
            }
        }
    }

    public ParticleBlendMode BlendOverride
    {
        get => _renderOptions.BlendOverride;
        set
        {
            bool changed;
            lock (_renderSync)
            {
                changed = _renderOptions.BlendOverride != value;
                if (changed) _renderOptions.BlendOverride = value;
            }
            if (changed)
            {
                OnPropertyChanged(nameof(BlendOverride));
                for (int i = 0; i < BlendOverrideOptions.Count; i++)
                {
                    if (BlendOverrideOptions[i].Mode == value)
                    {
                        _selectedBlendOverrideOption = BlendOverrideOptions[i];
                        OnPropertyChanged(nameof(SelectedBlendOverrideOption));
                        break;
                    }
                }
                FrameInvalidated?.Invoke();
            }
        }
    }

    public ParticleBlendOverrideOption SelectedBlendOverrideOption
    {
        get => _selectedBlendOverrideOption;
        set
        {
            if (value == null) return;
            if (SetProperty(ref _selectedBlendOverrideOption, value))
            {
                BlendOverride = value.Mode;
            }
        }
    }

    public ParticleBackdropMode Backdrop
    {
        get => _renderOptions.Backdrop;
        set
        {
            bool changed;
            lock (_renderSync)
            {
                changed = _renderOptions.Backdrop != value;
                if (changed) _renderOptions.Backdrop = value;
            }
            if (changed)
            {
                OnPropertyChanged(nameof(Backdrop));
                for (int i = 0; i < BackdropOptions.Count; i++)
                {
                    if (BackdropOptions[i].Mode == value)
                    {
                        _selectedBackdropOption = BackdropOptions[i];
                        OnPropertyChanged(nameof(SelectedBackdropOption));
                        break;
                    }
                }
                FrameInvalidated?.Invoke();
            }
        }
    }

    public ParticleBackdropOption SelectedBackdropOption
    {
        get => _selectedBackdropOption;
        set
        {
            if (value == null) return;
            if (SetProperty(ref _selectedBackdropOption, value))
            {
                Backdrop = value.Mode;
            }
        }
    }

    public int ActiveParticleCount
    {
        get => _activeParticleCount;
        private set => SetProperty(ref _activeParticleCount, value);
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string StatusSummary
    {
        get => _statusSummary;
        private set => SetProperty(ref _statusSummary, value);
    }

    public string DiagnosticNotice
    {
        get => _diagnosticNotice;
        private set
        {
            if (SetProperty(ref _diagnosticNotice, value))
            {
                OnPropertyChanged(nameof(HasDiagnosticNotice));
            }
        }
    }

    public bool HasDiagnosticNotice => !string.IsNullOrWhiteSpace(_diagnosticNotice);

    public void LoadDocument(ParticleEffectDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ObjectDisposedException.ThrowIf(_disposed, this);

        ParticleEffectDocument? previous;
        ParticleSystemSimulator simulator;
        lock (_renderSync)
        {
            previous = _document;
            if (previous != null && !ReferenceEquals(previous, doc))
            {
                _renderer.ClearTextureCache();
            }
            _document = doc;
            simulator = new ParticleSystemSimulator(doc)
            {
                IsLooping = _isLooping
            };
            _simulator = simulator;
            _camera.FrameBounds(doc.BoundsCenter, doc.BoundsRadius);
        }
        if (previous != null && !ReferenceEquals(previous, doc))
        {
            previous.Dispose();
        }
        OnPropertyChanged(nameof(Document));

        var items = new List<ParticleEmitterToggleItem>(doc.Emitters.Count);
        for (int i = 0; i < doc.Emitters.Count; i++)
        {
            var e = doc.Emitters[i];
            items.Add(new ParticleEmitterToggleItem(
                i,
                e.Name,
                e.ModuleSummary,
                FormatBlendLabel(e.DetectedBlendMode),
                simulator.IsEmitterEnabled(i),
                OnEmitterToggled));
        }
        Emitters.ReplaceAll(items);

        DurationSeconds = doc.SuggestedDuration;
        _currentTimeSeconds = 0.0;
        _uiStatsThrottleAccum = 0.0;
        OnPropertyChanged(nameof(CurrentTimeSeconds));
        OnPropertyChanged(nameof(TimeDisplayText));

        Title = doc.Title;
        DiagnosticNotice = doc.DiagnosticNotice;

        SyncEmitterStats();
        IsActive = true;
        IsPlaying = true;
        FrameInvalidated?.Invoke();
    }

    public void StepFrame(double dt)
    {
        if (!_isActive || !_isPlaying || !double.IsFinite(dt) || dt <= 0.0)
        {
            return;
        }

        double scaledDt = Math.Min(dt, 0.25) * _playbackSpeed;
        if (scaledDt <= 0.0)
        {
            return;
        }

        int activeCount;
        lock (_renderSync)
        {
            if (_simulator == null)
            {
                return;
            }
            _simulator.Step((float)scaledDt);
            activeCount = _simulator.ActiveParticleCount;
        }

        bool stoppedAtEnd = false;
        double nextTime = _currentTimeSeconds + scaledDt;
        if (_durationSeconds > 0.0 && nextTime >= _durationSeconds)
        {
            if (_isLooping)
            {
                nextTime %= _durationSeconds;
            }
            else
            {
                nextTime = _durationSeconds;
                stoppedAtEnd = true;
                IsPlaying = false;
            }
        }

        _currentTimeSeconds = nextTime;
        ActiveParticleCount = activeCount;

        // Throttle text/slider layout notifications to ~15 Hz during smooth 60-144 FPS playback
        // while keeping the 3D particle canvas rendering at full compositor refresh rate.
        _uiStatsThrottleAccum += dt;
        if (_uiStatsThrottleAccum >= 0.066 || stoppedAtEnd)
        {
            _uiStatsThrottleAccum = 0.0;
            OnPropertyChanged(nameof(CurrentTimeSeconds));
            OnPropertyChanged(nameof(TimeDisplayText));
            SyncEmitterStats();
        }

        FrameInvalidated?.Invoke();
    }

    public bool LastFrameUsedGpu { get; private set; }

    public bool RenderToSkCanvas(SKCanvas canvas, int width, int height, bool isGpuCanvas)
    {
        if (_disposed || canvas == null)
        {
            return false;
        }

        lock (_renderSync)
        {
            if (_disposed || _simulator == null)
            {
                return false;
            }

            LastFrameUsedGpu = isGpuCanvas;
            _renderer.RenderToCanvas(canvas, _simulator, _camera, _renderOptions, width, height, isGpuCanvas);
            return true;
        }
    }

    public SKBitmap? RenderCurrentFrame(int width, int height)
    {
        if (_disposed)
        {
            return null;
        }

        lock (_renderSync)
        {
            if (_disposed || _simulator == null)
            {
                return null;
            }
            return _renderer.RenderFrame(_simulator, _camera, _renderOptions, width, height);
        }
    }

    public byte[]? RenderCurrentFrameToPngBytes(int width = 960, int height = 640)
    {
        using var bmp = RenderCurrentFrame(width, height);
        if (bmp == null)
        {
            return null;
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img?.Encode(SKEncodedImageFormat.Png, 95);
        return data?.ToArray();
    }

    public void OrbitDelta(double dx, double dy)
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) return;
        lock (_renderSync)
        {
            _camera.OrbitDelta((float)dx, (float)dy);
        }
        FrameInvalidated?.Invoke();
    }

    public void PanDelta(double dx, double dy)
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) return;
        lock (_renderSync)
        {
            _camera.PanDelta((float)dx, (float)dy);
        }
        FrameInvalidated?.Invoke();
    }

    public void ZoomDelta(double wheelDelta)
    {
        if (!double.IsFinite(wheelDelta)) return;
        lock (_renderSync)
        {
            _camera.ZoomDelta((float)wheelDelta);
        }
        FrameInvalidated?.Invoke();
    }

    public void ResetCamera()
    {
        lock (_renderSync)
        {
            if (_document != null)
            {
                _camera.FrameBounds(_document.BoundsCenter, _document.BoundsRadius);
            }
            else
            {
                _camera.FrameBounds(System.Numerics.Vector3.Zero, 3f);
            }
        }
        FrameInvalidated?.Invoke();
    }

    public void TogglePlayPause()
    {
        if (_simulator == null) return;
        if (!_isPlaying && !_isLooping && _durationSeconds > 0.0 && _currentTimeSeconds >= _durationSeconds - 1e-4)
        {
            Restart();
            return;
        }
        IsPlaying = !IsPlaying;
        if (!IsPlaying)
        {
            // Flush latest exact timestamp & stats when paused
            _uiStatsThrottleAccum = 0.0;
            OnPropertyChanged(nameof(CurrentTimeSeconds));
            OnPropertyChanged(nameof(TimeDisplayText));
            SyncEmitterStats();
        }
    }

    public void Restart()
    {
        lock (_renderSync)
        {
            if (_simulator == null) return;
            _simulator.Reset();
        }
        _currentTimeSeconds = 0.0;
        _uiStatsThrottleAccum = 0.0;
        OnPropertyChanged(nameof(CurrentTimeSeconds));
        OnPropertyChanged(nameof(TimeDisplayText));
        SyncEmitterStats();
        IsPlaying = true;
        FrameInvalidated?.Invoke();
    }

    public void Clear()
    {
        IsPlaying = false;
        IsActive = false;

        ParticleEffectDocument? prev;
        lock (_renderSync)
        {
            _renderer.ClearTextureCache();
            _simulator = null;
            prev = _document;
            _document = null;
        }
        OnPropertyChanged(nameof(Document));
        prev?.Dispose();

        Emitters.Clear();
        DurationSeconds = 0.0;
        _currentTimeSeconds = 0.0;
        _uiStatsThrottleAccum = 0.0;
        OnPropertyChanged(nameof(CurrentTimeSeconds));
        OnPropertyChanged(nameof(TimeDisplayText));
        ActiveParticleCount = 0;
        Title = string.Empty;
        StatusSummary = string.Empty;
        DiagnosticNotice = string.Empty;
    }

    private void OnEmitterToggled(int index, bool enabled)
    {
        lock (_renderSync)
        {
            if (_simulator == null) return;
            _simulator.SetEmitterEnabled(index, enabled);
        }
        SyncEmitterStats();
        FrameInvalidated?.Invoke();
    }

    private void SyncEmitterStats()
    {
        ParticleSystemSimulator? sim;
        ParticleEffectDocument? doc;
        lock (_renderSync)
        {
            sim = _simulator;
            doc = _document;
            if (sim == null || doc == null)
            {
                ActiveParticleCount = 0;
                StatusSummary = string.Empty;
                return;
            }

            int enabledCount = 0;
            for (int i = 0; i < Emitters.Count; i++)
            {
                bool isEnabled = sim.IsEmitterEnabled(i);
                if (isEnabled) enabledCount++;
                Emitters[i].UpdateActiveCount(sim.GetActiveParticleCount(i));
            }

            ActiveParticleCount = sim.ActiveParticleCount;
            int texCount = doc.Textures.Count;
            StatusSummary = string.Create(
                CultureInfo.InvariantCulture,
                $"{enabledCount}/{doc.Emitters.Count} emitter{(doc.Emitters.Count == 1 ? string.Empty : "s")} \u2022 {ActiveParticleCount} particles \u2022 {texCount} tex");
        }
    }

    private static string FormatBlendLabel(ParticleBlendMode blend) => blend switch
    {
        ParticleBlendMode.Additive => "Additive",
        ParticleBlendMode.Multiply => "Multiply",
        ParticleBlendMode.PremultipliedAlpha => "Premul",
        _ => "Alpha"
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        lock (_renderSync)
        {
            if (_disposed) return;
            _disposed = true;
            _renderer.Dispose();
        }
        Clear();
    }
}
