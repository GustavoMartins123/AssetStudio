#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using AssetStudio.Avalonia.Services;
using AssetStudio.Live2D;
using SkiaSharp;

namespace AssetStudio.Avalonia.ViewModels;

public sealed class Live2DParameterSliderItem : ViewModelBase
{
    private float _value;
    private readonly Action<string, float> _onValueChanged;

    public Live2DParameterSliderItem(CubismParameterSpec spec, Action<string, float> onValueChanged)
    {
        Id = spec.Id;
        MinValue = spec.MinValue;
        MaxValue = spec.MaxValue;
        DefaultValue = spec.DefaultValue;
        _value = spec.DefaultValue;
        _onValueChanged = onValueChanged;
    }

    public string Id { get; }
    public float MinValue { get; }
    public float MaxValue { get; }
    public float DefaultValue { get; }

    public double Value
    {
        get => _value;
        set
        {
            float clamped = Math.Clamp((float)value, MinValue, MaxValue);
            if (SetProperty(ref _value, clamped))
            {
                OnPropertyChanged(nameof(ValueText));
                _onValueChanged(Id, clamped);
            }
        }
    }

    public string ValueText => string.Create(CultureInfo.InvariantCulture, $"{_value:F2}");

    public void ResetToDefaultSilent()
    {
        if (SetProperty(ref _value, DefaultValue))
        {
            OnPropertyChanged(nameof(ValueText));
        }
    }
}

public sealed record Live2DChoiceOption(string DisplayName, int Index);

/// <summary>
/// Pure MVVM ViewModel governing Interactive Live2D GUI Preview: model selection,
/// expression/motion playback, timeline scrubbing, pointer gaze following, manual parameter
/// sliders, zoom/pan, and cross-platform SkiaSharp frame rendering (zero Avalonia imports).
/// </summary>
public sealed class Live2DPreviewViewModel : ViewModelBase, IDisposable
{
    private readonly List<Live2DLoadedModelBundle> _models = new();
    private readonly Dictionary<string, float> _manualOverrides = new(StringComparer.Ordinal);
    private bool _isActive;
    private Live2DChoiceOption? _selectedModelOption;
    private Live2DChoiceOption? _selectedExpressionOption;
    private Live2DChoiceOption? _selectedMotionOption;
    private bool _isPlaying;
    private bool _isLooping = true;
    private double _currentTimeSeconds;
    private double _durationSeconds;
    private bool _enableMouseGaze = true;
    private float _gazeX;
    private float _gazeY;
    private double _zoom = 1.0;
    private float _panX;
    private float _panY;
    private string _statusSummary = string.Empty;

    public Live2DPreviewViewModel()
    {
        ModelOptions = new BulkObservableCollection<Live2DChoiceOption>();
        ExpressionOptions = new BulkObservableCollection<Live2DChoiceOption>();
        MotionOptions = new BulkObservableCollection<Live2DChoiceOption>();
        Parameters = new BulkObservableCollection<Live2DParameterSliderItem>();

        TogglePlayPauseCommand = new RelayCommand(TogglePlayPause);
        ResetPoseCommand = new RelayCommand(ResetPose);
        ResetViewCommand = new RelayCommand(ResetView);
        CloseLive2DPreviewCommand = new RelayCommand(() =>
        {
            IsActive = false;
            CloseRequested?.Invoke();
        });
    }

    public event Action? FrameInvalidated;
    public event Action? CloseRequested;

    public BulkObservableCollection<Live2DChoiceOption> ModelOptions { get; }
    public BulkObservableCollection<Live2DChoiceOption> ExpressionOptions { get; }
    public BulkObservableCollection<Live2DChoiceOption> MotionOptions { get; }
    public BulkObservableCollection<Live2DParameterSliderItem> Parameters { get; }

    public ICommand TogglePlayPauseCommand { get; }
    public ICommand ResetPoseCommand { get; }
    public ICommand ResetViewCommand { get; }
    public ICommand CloseLive2DPreviewCommand { get; }

    public Live2DLoadedModelBundle? ActiveBundle =>
        _selectedModelOption != null && (uint)_selectedModelOption.Index < (uint)_models.Count
            ? _models[_selectedModelOption.Index]
            : null;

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

    public Live2DChoiceOption? SelectedModelOption
    {
        get => _selectedModelOption;
        set
        {
            if (SetProperty(ref _selectedModelOption, value))
            {
                BindActiveModelState();
                FrameInvalidated?.Invoke();
            }
        }
    }

    public Live2DChoiceOption? SelectedExpressionOption
    {
        get => _selectedExpressionOption;
        set
        {
            if (SetProperty(ref _selectedExpressionOption, value))
            {
                FrameInvalidated?.Invoke();
            }
        }
    }

    public Live2DChoiceOption? SelectedMotionOption
    {
        get => _selectedMotionOption;
        set
        {
            if (SetProperty(ref _selectedMotionOption, value))
            {
                var motion = GetActiveMotion();
                DurationSeconds = motion?.Duration ?? 0.0;
                CurrentTimeSeconds = 0.0;
                IsPlaying = motion != null && motion.Duration > 0.0;
                FrameInvalidated?.Invoke();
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
        set => SetProperty(ref _isLooping, value);
    }

    public double CurrentTimeSeconds
    {
        get => _currentTimeSeconds;
        set
        {
            double clamped = _durationSeconds > 0.0 ? Math.Clamp(value, 0.0, _durationSeconds) : 0.0;
            if (SetProperty(ref _currentTimeSeconds, clamped))
            {
                OnPropertyChanged(nameof(TimeDisplayText));
                FrameInvalidated?.Invoke();
            }
        }
    }

    public double DurationSeconds
    {
        get => _durationSeconds;
        private set
        {
            if (SetProperty(ref _durationSeconds, Math.Max(0.0, value)))
            {
                OnPropertyChanged(nameof(TimeDisplayText));
                OnPropertyChanged(nameof(HasActiveMotionDuration));
            }
        }
    }

    public bool HasActiveMotionDuration => _durationSeconds > 0.0;

    public string TimeDisplayText => string.Create(
        CultureInfo.InvariantCulture,
        $"{_currentTimeSeconds:F2}s / {_durationSeconds:F2}s");

    public bool EnableMouseGaze
    {
        get => _enableMouseGaze;
        set
        {
            if (SetProperty(ref _enableMouseGaze, value))
            {
                if (!value)
                {
                    _gazeX = 0f;
                    _gazeY = 0f;
                }
                FrameInvalidated?.Invoke();
            }
        }
    }

    public double Zoom
    {
        get => _zoom;
        set
        {
            double clamped = Math.Clamp(value, 0.25, 6.0);
            if (SetProperty(ref _zoom, clamped))
            {
                OnPropertyChanged(nameof(ZoomText));
                FrameInvalidated?.Invoke();
            }
        }
    }

    public float PanX
    {
        get => _panX;
        set
        {
            float safe = float.IsFinite(value) ? value : 0f;
            if (SetProperty(ref _panX, safe))
            {
                FrameInvalidated?.Invoke();
            }
        }
    }

    public float PanY
    {
        get => _panY;
        set
        {
            float safe = float.IsFinite(value) ? value : 0f;
            if (SetProperty(ref _panY, safe))
            {
                FrameInvalidated?.Invoke();
            }
        }
    }

    public void SetViewport(float panX, float panY, double zoom)
    {
        float safePanX = float.IsFinite(panX) ? panX : 0f;
        float safePanY = float.IsFinite(panY) ? panY : 0f;
        double clampedZoom = double.IsFinite(zoom) ? Math.Clamp(zoom, 0.25, 6.0) : 1.0;

        bool changed = SetProperty(ref _panX, safePanX, nameof(PanX));
        changed |= SetProperty(ref _panY, safePanY, nameof(PanY));
        if (SetProperty(ref _zoom, clampedZoom, nameof(Zoom)))
        {
            OnPropertyChanged(nameof(ZoomText));
            changed = true;
        }

        if (changed)
        {
            FrameInvalidated?.Invoke();
        }
    }

    public string ZoomText => string.Create(CultureInfo.InvariantCulture, $"{_zoom * 100.0:F0}%");

    public string StatusSummary
    {
        get => _statusSummary;
        private set => SetProperty(ref _statusSummary, value);
    }

    public void LoadModels(IReadOnlyList<Live2DLoadedModelBundle> bundles, int initialModelIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(bundles);
        DisposeModels();
        _models.AddRange(bundles);

        var options = _models
            .Select((m, idx) => new Live2DChoiceOption(m.DisplayLabel, idx))
            .ToList();
        ModelOptions.ReplaceAll(options);

        if (options.Count > 0)
        {
            int idx = Math.Clamp(initialModelIndex, 0, options.Count - 1);
            SelectedModelOption = options[idx];
            IsActive = true;
        }
        else
        {
            SelectedModelOption = null;
            IsActive = false;
        }
    }

    public void SetGazeNormalized(float normalizedX, float normalizedY)
    {
        if (!_enableMouseGaze) return;
        float gx = Math.Clamp(normalizedX, -1f, 1f);
        float gy = Math.Clamp(normalizedY, -1f, 1f);
        if (MathF.Abs(gx - _gazeX) > 0.005f || MathF.Abs(gy - _gazeY) > 0.005f)
        {
            _gazeX = gx;
            _gazeY = gy;
            FrameInvalidated?.Invoke();
        }
    }

    public void ApplyPanDelta(float deltaX, float deltaY)
    {
        if (!float.IsFinite(deltaX) || !float.IsFinite(deltaY))
        {
            return;
        }

        _panX += deltaX;
        _panY += deltaY;
        OnPropertyChanged(nameof(PanX));
        OnPropertyChanged(nameof(PanY));
        FrameInvalidated?.Invoke();
    }

    public void StepFrame(double deltaSeconds)
    {
        if (!_isActive || !_isPlaying || _durationSeconds <= 0.0 || deltaSeconds <= 0.0)
        {
            return;
        }

        double next = _currentTimeSeconds + deltaSeconds;
        if (next > _durationSeconds)
        {
            if (_isLooping)
            {
                next %= _durationSeconds;
            }
            else
            {
                next = _durationSeconds;
                IsPlaying = false;
            }
        }
        CurrentTimeSeconds = next;
    }

    public Live2DEvaluatedPose? EvaluateCurrentPose()
    {
        var bundle = ActiveBundle;
        if (bundle == null) return null;
        return Live2DInteractiveEvaluator.EvaluatePose(
            bundle.Model,
            GetActiveMotion(),
            _currentTimeSeconds,
            GetActiveExpression(),
            _manualOverrides,
            _enableMouseGaze,
            _gazeX,
            _gazeY);
    }

    public SKBitmap? RenderCurrentFrame(int width, int height)
    {
        var bundle = ActiveBundle;
        var pose = EvaluateCurrentPose();
        if (bundle == null || pose == null) return null;
        return Live2DInteractiveEvaluator.RenderFrame(
            bundle.Model,
            bundle.Textures,
            pose,
            width,
            height,
            (float)_zoom,
            _panX,
            _panY);
    }

    public void TogglePlayPause()
    {
        if (_durationSeconds <= 0.0) return;
        IsPlaying = !IsPlaying;
    }

    public void ResetPose()
    {
        _manualOverrides.Clear();
        _gazeX = 0f;
        _gazeY = 0f;
        foreach (var p in Parameters)
        {
            p.ResetToDefaultSilent();
        }
        if (ExpressionOptions.Count > 0) SelectedExpressionOption = ExpressionOptions[0];
        CurrentTimeSeconds = 0.0;
        FrameInvalidated?.Invoke();
    }

    public void ResetView()
    {
        SetViewport(0f, 0f, 1.0);
    }

    private void BindActiveModelState()
    {
        _manualOverrides.Clear();
        _panX = 0f;
        _panY = 0f;
        _zoom = 1.0;
        OnPropertyChanged(nameof(PanX));
        OnPropertyChanged(nameof(PanY));
        OnPropertyChanged(nameof(Zoom));
        OnPropertyChanged(nameof(ZoomText));

        var bundle = ActiveBundle;
        if (bundle == null)
        {
            ExpressionOptions.Clear();
            MotionOptions.Clear();
            Parameters.Clear();
            StatusSummary = "No Live2D model loaded.";
            DurationSeconds = 0.0;
            CurrentTimeSeconds = 0.0;
            IsPlaying = false;
            return;
        }

        var expOpts = new List<Live2DChoiceOption> { new("(None)", -1) };
        for (int i = 0; i < bundle.Expressions.Count; i++)
            expOpts.Add(new Live2DChoiceOption(bundle.Expressions[i].Name, i));
        ExpressionOptions.ReplaceAll(expOpts);
        _selectedExpressionOption = expOpts[0];
        OnPropertyChanged(nameof(SelectedExpressionOption));

        var motOpts = new List<Live2DChoiceOption> { new("(None)", -1) };
        for (int i = 0; i < bundle.Motions.Count; i++)
            motOpts.Add(new Live2DChoiceOption($"{bundle.Motions[i].Name} ({bundle.Motions[i].Duration:F1}s)", i));
        MotionOptions.ReplaceAll(motOpts);
        _selectedMotionOption = motOpts.Count > 1 ? motOpts[1] : motOpts[0];
        OnPropertyChanged(nameof(SelectedMotionOption));

        var activeMotion = GetActiveMotion();
        DurationSeconds = activeMotion?.Duration ?? 0.0;
        CurrentTimeSeconds = 0.0;
        IsPlaying = activeMotion != null && activeMotion.Duration > 0.0;

        var sliders = bundle.Model.Parameters
            .Select(p => new Live2DParameterSliderItem(p, OnParameterSliderChanged))
            .ToList();
        Parameters.ReplaceAll(sliders);

        string geomStatus = bundle.Model.HasDecodedGeometry
            ? $"{bundle.Model.Drawables.Count} drawables"
            : "texture fallback";
        StatusSummary = $"{bundle.Model.Header.CubismVersionLabel} • {geomStatus} • {bundle.Textures.Count} tex • {bundle.Expressions.Count} exp • {bundle.Motions.Count} motion(s)";
    }

    private void OnParameterSliderChanged(string paramId, float value)
    {
        _manualOverrides[paramId] = value;
        FrameInvalidated?.Invoke();
    }

    private Live2DExpressionData? GetActiveExpression()
    {
        var bundle = ActiveBundle;
        if (bundle == null || _selectedExpressionOption == null || _selectedExpressionOption.Index < 0) return null;
        return _selectedExpressionOption.Index < bundle.Expressions.Count ? bundle.Expressions[_selectedExpressionOption.Index] : null;
    }

    private Live2DMotionData? GetActiveMotion()
    {
        var bundle = ActiveBundle;
        if (bundle == null || _selectedMotionOption == null || _selectedMotionOption.Index < 0) return null;
        return _selectedMotionOption.Index < bundle.Motions.Count ? bundle.Motions[_selectedMotionOption.Index] : null;
    }

    private void DisposeModels()
    {
        foreach (var m in _models) m.Dispose();
        _models.Clear();
    }

    public void Dispose()
    {
        IsPlaying = false;
        DisposeModels();
    }
}
