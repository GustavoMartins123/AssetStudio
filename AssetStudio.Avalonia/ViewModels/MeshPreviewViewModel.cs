using System;
using System.Collections.Generic;
using System.Globalization;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class AnimationPlaybackSpeedOption
    {
        public AnimationPlaybackSpeedOption(double speed, string label)
        {
            Speed = speed;
            Label = label;
        }

        public double Speed { get; }
        public string Label { get; }
        public override string ToString() => Label;
    }

    public sealed class MeshBlendShapeChannelViewModel : ViewModelBase
    {
        private readonly Action<int, float>? _onWeightChanged;
        private double _weight;
        private bool _suppressNotification;

        public MeshBlendShapeChannelViewModel(
            int channelIndex,
            string meshName,
            string channelName,
            double defaultWeight,
            double minWeight,
            double maxWeight,
            bool prefixMeshName,
            Action<int, float>? onWeightChanged)
        {
            ChannelIndex = channelIndex;
            MeshName = meshName ?? string.Empty;
            ChannelName = channelName ?? string.Empty;
            DisplayName = prefixMeshName && !string.IsNullOrWhiteSpace(MeshName)
                ? $"{MeshName} · {ChannelName}"
                : ChannelName;
            DefaultWeight = double.IsFinite(defaultWeight) ? defaultWeight : 0.0;
            MinWeight = double.IsFinite(minWeight) ? minWeight : 0.0;
            MaxWeight = double.IsFinite(maxWeight) && maxWeight > MinWeight ? maxWeight : Math.Max(100.0, MinWeight + 100.0);
            _weight = Math.Clamp(DefaultWeight, MinWeight, MaxWeight);
            _onWeightChanged = onWeightChanged;
        }

        public int ChannelIndex { get; }
        public string MeshName { get; }
        public string ChannelName { get; }
        public string DisplayName { get; }
        public double DefaultWeight { get; }
        public double MinWeight { get; }
        public double MaxWeight { get; }

        public double Weight
        {
            get => _weight;
            set
            {
                var clamped = double.IsFinite(value) ? Math.Clamp(value, MinWeight, MaxWeight) : 0.0;
                if (Math.Abs(_weight - clamped) <= 1e-4)
                {
                    return;
                }

                _weight = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FormattedWeightText));
                if (!_suppressNotification)
                {
                    _onWeightChanged?.Invoke(ChannelIndex, (float)clamped);
                }
            }
        }

        public string FormattedWeightText => $"{Math.Round(_weight):0}%";

        internal void SetWeightSilently(double value)
        {
            var clamped = double.IsFinite(value) ? Math.Clamp(value, MinWeight, MaxWeight) : 0.0;
            if (Math.Abs(_weight - clamped) <= 1e-4)
            {
                return;
            }

            _suppressNotification = true;
            try
            {
                _weight = clamped;
                OnPropertyChanged(nameof(Weight));
                OnPropertyChanged(nameof(FormattedWeightText));
            }
            finally
            {
                _suppressNotification = false;
            }
        }
    }

    public sealed class MeshPreviewViewModel : ViewModelBase
    {
        public const int WireframeModeCount = 3;
        public const double MinBoneScale = 0.1;
        public const double MaxBoneScale = 5.0;
        public const double DefaultBoneScale = 1.0;
        public const double MinMeshDensityPercent = 1.0;
        public const double MaxMeshDensityPercent = 100.0;
        public const double DefaultMeshDensityPercent = 100.0;
        public const double MinPlaybackSpeed = 0.1;
        public const double MaxPlaybackSpeed = 4.0;
        public const double DefaultPlaybackSpeed = 1.0;
        public const double DefaultSampleRate = 30.0;
        public const string DefaultFormattedTimeText = "00:00.00 / 00:00.00";
        public const string DefaultFormattedFrameText = "Frame: 0/0";

        private readonly Action<Action> _dispatchToUi;
        private readonly object _stateLock = new();
        private readonly AnimationRigPreviewCache _rigCache = new();

        private int _wireframeMode;
        private int _shadeMode;
        private int _normalMode;
        private bool _showNormals;
        private bool _showAxes = true;
        private bool _showMesh = true;
        private bool _showSkeleton = true;
        private bool _skeletonXRay = true;
        private bool _showMaterials = true;
        private bool _useTextures = true;
        private bool _showFullModelGroup = true;
        private bool _hasMultiPartModelGroup;
        private int _modelGroupPartCount;
        private bool _includeInactiveFullObjectParts;
        private int _hiddenInactivePartCount;
        private int _totalInactivePartCount;
        private MeshPreviewViewPreset _viewPreset = MeshPreviewViewPreset.Auto;
        private double _boneScale = DefaultBoneScale;
        private double _meshDensityPercent = DefaultMeshDensityPercent;
        private bool _isGeometryControlsVisible;
        private bool _isBoneControlsVisible;
        private bool _isControlsExpanded = true;
        private string _meshSummaryText = string.Empty;
        private string _associatedMaterialsSummary = string.Empty;
        private string _rigSummaryText = string.Empty;
        private bool _isAnimationLoaded;
        private bool _isPlaying;
        private bool _isLooping = true;
        private double _currentTimeSeconds;
        private double _durationSeconds;
        private double _playbackSpeed = DefaultPlaybackSpeed;
        private double _sampleRate = DefaultSampleRate;
        private int _currentFrame;
        private int _totalFrames;
        private string _formattedTimeText = DefaultFormattedTimeText;
        private string _formattedFrameText = DefaultFormattedFrameText;
        private string _activeClipName = string.Empty;
        private string _activeAvatarName = string.Empty;
        private string _activeMeshName = string.Empty;
        private PreviewCandidateItem? _selectedAnimation;
        private MeshMaterialPreviewSlot? _selectedMaterialSlot;
        private AnimationPlaybackSpeedOption _selectedPlaybackSpeedOption;
        private string _blendShapeFilterText = string.Empty;
        private bool _isBlendShapesExpanded = true;

        private static readonly IReadOnlyList<AnimationPlaybackSpeedOption> DefaultPlaybackSpeedOptions = new[]
        {
            new AnimationPlaybackSpeedOption(0.25, "0.25x"),
            new AnimationPlaybackSpeedOption(0.5, "0.5x"),
            new AnimationPlaybackSpeedOption(1.0, "1x"),
            new AnimationPlaybackSpeedOption(1.5, "1.5x"),
            new AnimationPlaybackSpeedOption(2.0, "2x"),
        };

        public MeshPreviewViewModel(Action<Action>? dispatchToUi = null)
        {
            _dispatchToUi = dispatchToUi ?? (static action => action());
            AvailableAnimations = new BulkObservableCollection<PreviewCandidateItem>();
            MaterialSlots = new BulkObservableCollection<MeshMaterialPreviewSlot>();
            BlendShapes = new BulkObservableCollection<MeshBlendShapeChannelViewModel>();
            FilteredBlendShapes = new BulkObservableCollection<MeshBlendShapeChannelViewModel>();
            _selectedPlaybackSpeedOption = DefaultPlaybackSpeedOptions[2];
        }

        internal AnimationRigPreviewCache RigCache => _rigCache;

        public BulkObservableCollection<PreviewCandidateItem> AvailableAnimations { get; }

        public BulkObservableCollection<MeshMaterialPreviewSlot> MaterialSlots { get; }

        public BulkObservableCollection<MeshBlendShapeChannelViewModel> BlendShapes { get; }

        public BulkObservableCollection<MeshBlendShapeChannelViewModel> FilteredBlendShapes { get; }

        public IReadOnlyList<AnimationPlaybackSpeedOption> PlaybackSpeedOptions => DefaultPlaybackSpeedOptions;

        public bool HasBlendShapes => BlendShapes.Count > 0;

        public bool IsBlendShapesExpanded
        {
            get => _isBlendShapesExpanded;
            set
            {
                if (SetProperty(ref _isBlendShapesExpanded, value))
                {
                    OnPropertyChanged(nameof(BlendShapesToggleGlyph));
                }
            }
        }

        public string BlendShapesToggleGlyph => _isBlendShapesExpanded ? "▾" : "▸";

        public string BlendShapesHeaderText =>
            string.IsNullOrWhiteSpace(_blendShapeFilterText)
                ? $"BlendShapes ({BlendShapes.Count})"
                : $"BlendShapes ({FilteredBlendShapes.Count}/{BlendShapes.Count})";

        public string BlendShapeFilterText
        {
            get => _blendShapeFilterText;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _blendShapeFilterText, normalized))
                {
                    ApplyBlendShapeFilterCore();
                }
            }
        }

        public int WireframeMode
        {
            get => _wireframeMode;
            set
            {
                var normalized = NormalizeWireframeMode(value);
                if (SetProperty(ref _wireframeMode, normalized))
                {
                    OnPropertyChanged(nameof(IsWireframeEnabled));
                }
            }
        }

        public bool IsWireframeEnabled => _wireframeMode != 0;

        public int ShadeMode
        {
            get => _shadeMode;
            set
            {
                var normalized = value <= 0 ? 0 : 1;
                SetProperty(ref _shadeMode, normalized);
            }
        }

        public int NormalMode
        {
            get => _normalMode;
            set
            {
                var normalized = value <= 0 ? 0 : 1;
                if (SetProperty(ref _normalMode, normalized))
                {
                    SetProperty(ref _showNormals, normalized != 0, nameof(ShowNormals));
                }
            }
        }

        public bool ShowNormals
        {
            get => _showNormals;
            set
            {
                if (SetProperty(ref _showNormals, value))
                {
                    SetProperty(ref _normalMode, value ? 1 : 0, nameof(NormalMode));
                }
            }
        }

        public bool ShowAxes
        {
            get => _showAxes;
            set => SetProperty(ref _showAxes, value);
        }

        public bool ShowMesh
        {
            get => _showMesh;
            set => SetProperty(ref _showMesh, value);
        }

        public bool ShowSkeleton
        {
            get => _showSkeleton;
            set
            {
                if (SetProperty(ref _showSkeleton, value))
                {
                    OnPropertyChanged(nameof(IsBoneSizeVisible));
                }
            }
        }

        public bool SkeletonXRay
        {
            get => _skeletonXRay;
            set => SetProperty(ref _skeletonXRay, value);
        }

        public bool ToggleShowSkeleton()
        {
            ShowSkeleton = !_showSkeleton;
            return _showSkeleton;
        }

        public bool ToggleShowMesh()
        {
            ShowMesh = !_showMesh;
            return _showMesh;
        }

        public bool ToggleSkeletonXRay()
        {
            SkeletonXRay = !_skeletonXRay;
            return _skeletonXRay;
        }

        public bool ShowMaterials
        {
            get => _showMaterials;
            set => SetProperty(ref _showMaterials, value);
        }

        public bool UseTextures
        {
            get => _useTextures;
            set => SetProperty(ref _useTextures, value);
        }

        public bool ShowFullModelGroup
        {
            get => _showFullModelGroup;
            set => SetProperty(ref _showFullModelGroup, value);
        }

        public bool IncludeInactiveFullObjectParts
        {
            get => _includeInactiveFullObjectParts;
            set
            {
                if (SetProperty(ref _includeInactiveFullObjectParts, value))
                {
                    OnPropertyChanged(nameof(FullModelGroupToggleLabel));
                    OnPropertyChanged(nameof(ShowIncludeInactivePartsOption));
                }
            }
        }

        public int HiddenInactivePartCount
        {
            get => _hiddenInactivePartCount;
            set
            {
                var safe = Math.Max(0, value);
                if (SetProperty(ref _hiddenInactivePartCount, safe))
                {
                    OnPropertyChanged(nameof(FullModelGroupToggleLabel));
                    OnPropertyChanged(nameof(ShowIncludeInactivePartsOption));
                }
            }
        }

        public bool ShowIncludeInactivePartsOption =>
            _hasMultiPartModelGroup && (_hiddenInactivePartCount > 0 || _totalInactivePartCount > 0);

        public bool HasMultiPartModelGroup
        {
            get => _hasMultiPartModelGroup;
            set
            {
                if (SetProperty(ref _hasMultiPartModelGroup, value))
                {
                    OnPropertyChanged(nameof(FullModelGroupToggleLabel));
                    OnPropertyChanged(nameof(ShowIncludeInactivePartsOption));
                }
            }
        }

        public int ModelGroupPartCount
        {
            get => _modelGroupPartCount;
            set
            {
                var safe = Math.Max(0, value);
                if (SetProperty(ref _modelGroupPartCount, safe))
                {
                    OnPropertyChanged(nameof(FullModelGroupToggleLabel));
                }
            }
        }

        public string FullModelGroupToggleLabel
        {
            get
            {
                if (!_includeInactiveFullObjectParts && _hiddenInactivePartCount > 0)
                {
                    var partWord = _modelGroupPartCount == 1 ? "part" : "parts";
                    return string.Create(
                        CultureInfo.InvariantCulture,
                        $"Full Object ({_modelGroupPartCount} {partWord}, {_hiddenInactivePartCount} inactive hidden)");
                }

                return _modelGroupPartCount > 1
                    ? string.Create(CultureInfo.InvariantCulture, $"Full Object ({_modelGroupPartCount} parts)")
                    : "Full Object";
            }
        }

        public bool ToggleShowFullModelGroup()
        {
            ShowFullModelGroup = !_showFullModelGroup;
            return _showFullModelGroup;
        }

        public void SetModelGroupContext(
            bool hasMultiPartGroup,
            int partCount,
            int hiddenInactivePartCount = 0,
            int totalInactivePartCount = 0)
        {
            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    var safeCount = hasMultiPartGroup ? Math.Max(0, partCount) : 0;
                    var safeHidden = hasMultiPartGroup ? Math.Max(0, hiddenInactivePartCount) : 0;
                    var safeTotalInactive = hasMultiPartGroup ? Math.Max(safeHidden, Math.Max(0, totalInactivePartCount)) : 0;
                    var totalParts = safeCount + safeHidden;

                    ModelGroupPartCount = safeCount;
                    HiddenInactivePartCount = safeHidden;
                    _totalInactivePartCount = safeTotalInactive;
                    HasMultiPartModelGroup = hasMultiPartGroup && (safeCount > 1 || totalParts > 1);
                    OnPropertyChanged(nameof(ShowIncludeInactivePartsOption));
                    OnPropertyChanged(nameof(FullModelGroupToggleLabel));
                }
            });
        }

        public void ClearModelGroupContext()
        {
            SetModelGroupContext(hasMultiPartGroup: false, partCount: 0, hiddenInactivePartCount: 0, totalInactivePartCount: 0);
        }

        public MeshPreviewViewPreset ViewPreset
        {
            get => _viewPreset;
            set
            {
                var safePreset = Enum.IsDefined(value) ? value : MeshPreviewViewPreset.Auto;
                SetProperty(ref _viewPreset, safePreset);
            }
        }

        public double BoneScale
        {
            get => _boneScale;
            set
            {
                var clamped = ClampBoneScale(value);
                if (SetProperty(ref _boneScale, clamped))
                {
                    OnPropertyChanged(nameof(FormattedBoneScaleText));
                }
            }
        }

        public string FormattedBoneScaleText =>
            string.Create(CultureInfo.InvariantCulture, $"{_boneScale:0.0}x");

        public double MeshDensityPercent
        {
            get => _meshDensityPercent;
            set
            {
                var clamped = ClampMeshDensityPercent(value);
                if (SetProperty(ref _meshDensityPercent, clamped))
                {
                    OnPropertyChanged(nameof(FormattedMeshDensityText));
                }
            }
        }

        public string FormattedMeshDensityText =>
            _meshDensityPercent >= MaxMeshDensityPercent
                ? "Original"
                : string.Create(CultureInfo.InvariantCulture, $"{_meshDensityPercent:0}%");

        public bool IsGeometryControlsVisible
        {
            get => _isGeometryControlsVisible;
            set => SetProperty(ref _isGeometryControlsVisible, value);
        }

        public bool IsBoneControlsVisible
        {
            get => _isBoneControlsVisible;
            set
            {
                if (SetProperty(ref _isBoneControlsVisible, value))
                {
                    OnPropertyChanged(nameof(IsBoneSizeVisible));
                }
            }
        }

        public bool IsBoneSizeVisible => _isBoneControlsVisible && _showSkeleton;

        public bool IsControlsExpanded
        {
            get => _isControlsExpanded;
            set
            {
                if (SetProperty(ref _isControlsExpanded, value))
                {
                    OnPropertyChanged(nameof(ControlsToggleGlyph));
                }
            }
        }

        public string ControlsToggleGlyph => _isControlsExpanded ? "▲" : "▼";

        public bool ToggleControlsExpanded()
        {
            IsControlsExpanded = !_isControlsExpanded;
            return _isControlsExpanded;
        }

        public string MeshSummaryText
        {
            get => _meshSummaryText;
            set => SetProperty(ref _meshSummaryText, value ?? string.Empty);
        }

        public string AssociatedMaterialsSummary
        {
            get => _associatedMaterialsSummary;
            set => SetProperty(ref _associatedMaterialsSummary, value ?? string.Empty);
        }

        public string RigSummaryText
        {
            get => _rigSummaryText;
            set => SetProperty(ref _rigSummaryText, value ?? string.Empty);
        }

        public bool IsAnimationLoaded
        {
            get => _isAnimationLoaded;
            set
            {
                if (SetProperty(ref _isAnimationLoaded, value))
                {
                    if (!value && _isPlaying)
                    {
                        SetProperty(ref _isPlaying, false, nameof(IsPlaying));
                        OnPropertyChanged(nameof(PlayPauseButtonText));
                    }

                    OnPropertyChanged(nameof(IsPaused));
                }
            }
        }

        public bool IsPlaying
        {
            get => _isPlaying;
            set
            {
                var effective = _isAnimationLoaded && value;
                if (SetProperty(ref _isPlaying, effective))
                {
                    OnPropertyChanged(nameof(IsPaused));
                    OnPropertyChanged(nameof(PlayPauseButtonText));
                }
            }
        }

        public bool IsPaused => _isAnimationLoaded && !_isPlaying;

        public string PlayPauseButtonText => _isPlaying ? "Pause" : "Play";

        public bool IsLooping
        {
            get => _isLooping;
            set => SetProperty(ref _isLooping, value);
        }

        public double CurrentTimeSeconds
        {
            get => _currentTimeSeconds;
            set => ApplyCurrentTimeCore(value, updateFrameFromTime: true);
        }

        public double DurationSeconds
        {
            get => _durationSeconds;
            set
            {
                var clampedDuration = SanitizeNonNegative(value);
                if (SetProperty(ref _durationSeconds, clampedDuration))
                {
                    if (_currentTimeSeconds > clampedDuration)
                    {
                        SetProperty(ref _currentTimeSeconds, clampedDuration, nameof(CurrentTimeSeconds));
                    }

                    UpdateFormattedTimeAndFrameCore(updateFrameFromTime: _totalFrames > 0);
                }
            }
        }

        public double PlaybackSpeed
        {
            get => _playbackSpeed;
            set
            {
                var clamped = ClampPlaybackSpeed(value);
                if (SetProperty(ref _playbackSpeed, clamped))
                {
                    var match = FindClosestSpeedOption(clamped);
                    if (!ReferenceEquals(_selectedPlaybackSpeedOption, match))
                    {
                        _selectedPlaybackSpeedOption = match;
                        OnPropertyChanged(nameof(SelectedPlaybackSpeedOption));
                    }
                }
            }
        }

        public AnimationPlaybackSpeedOption SelectedPlaybackSpeedOption
        {
            get => _selectedPlaybackSpeedOption;
            set
            {
                if (value == null || ReferenceEquals(_selectedPlaybackSpeedOption, value))
                {
                    return;
                }

                _selectedPlaybackSpeedOption = value;
                OnPropertyChanged();
                PlaybackSpeed = value.Speed;
            }
        }

        private static AnimationPlaybackSpeedOption FindClosestSpeedOption(double speed)
        {
            AnimationPlaybackSpeedOption best = DefaultPlaybackSpeedOptions[2];
            double bestDiff = double.MaxValue;
            for (int i = 0; i < DefaultPlaybackSpeedOptions.Count; i++)
            {
                var candidate = DefaultPlaybackSpeedOptions[i];
                var diff = Math.Abs(candidate.Speed - speed);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = candidate;
                }
            }

            return best;
        }

        public void ToggleBlendShapesExpanded()
        {
            IsBlendShapesExpanded = !IsBlendShapesExpanded;
        }

        public void SetBlendShapes(IReadOnlyList<MeshBlendShapeChannelViewModel>? channels)
        {
            _dispatchToUi(() =>
            {
                var items = channels ?? Array.Empty<MeshBlendShapeChannelViewModel>();
                BlendShapes.ReplaceAll(items);
                _blendShapeFilterText = string.Empty;
                OnPropertyChanged(nameof(BlendShapeFilterText));
                ApplyBlendShapeFilterCore();
                OnPropertyChanged(nameof(HasBlendShapes));
                OnPropertyChanged(nameof(BlendShapesHeaderText));
            });
        }

        public void ClearBlendShapes()
        {
            if (BlendShapes.Count == 0 && string.IsNullOrEmpty(_blendShapeFilterText))
            {
                return;
            }

            SetBlendShapes(null);
        }

        public void ResetAllBlendShapeValuesSilently(bool toDefaultWeights = false)
        {
            for (int i = 0; i < BlendShapes.Count; i++)
            {
                var ch = BlendShapes[i];
                ch.SetWeightSilently(toDefaultWeights ? ch.DefaultWeight : 0.0);
            }
        }

        private void ApplyBlendShapeFilterCore()
        {
            if (BlendShapes.Count == 0)
            {
                FilteredBlendShapes.Clear();
                OnPropertyChanged(nameof(BlendShapesHeaderText));
                return;
            }

            var query = _blendShapeFilterText.Trim();
            if (string.IsNullOrEmpty(query))
            {
                FilteredBlendShapes.ReplaceAll(BlendShapes);
            }
            else
            {
                var filtered = new List<MeshBlendShapeChannelViewModel>();
                for (int i = 0; i < BlendShapes.Count; i++)
                {
                    var ch = BlendShapes[i];
                    if (ch.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || ch.ChannelName.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || ch.MeshName.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        filtered.Add(ch);
                    }
                }

                FilteredBlendShapes.ReplaceAll(filtered);
            }

            OnPropertyChanged(nameof(BlendShapesHeaderText));
        }

        public double SampleRate
        {
            get => _sampleRate;
            set
            {
                var safeRate = double.IsFinite(value) && value > 0.0 ? value : DefaultSampleRate;
                if (SetProperty(ref _sampleRate, safeRate))
                {
                    UpdateFormattedTimeAndFrameCore(updateFrameFromTime: _totalFrames > 0);
                }
            }
        }

        public int CurrentFrame
        {
            get => _currentFrame;
            set
            {
                var maxFrame = Math.Max(0, _totalFrames);
                var clampedFrame = Math.Clamp(value, 0, maxFrame);
                if (SetProperty(ref _currentFrame, clampedFrame))
                {
                    FormattedFrameText = FormatFrameDisplay(_currentFrame, _totalFrames);
                }
            }
        }

        public int TotalFrames
        {
            get => _totalFrames;
            set
            {
                var safeTotal = Math.Max(0, value);
                if (SetProperty(ref _totalFrames, safeTotal))
                {
                    if (_currentFrame > safeTotal)
                    {
                        SetProperty(ref _currentFrame, safeTotal, nameof(CurrentFrame));
                    }

                    FormattedFrameText = FormatFrameDisplay(_currentFrame, _totalFrames);
                }
            }
        }

        public string FormattedTimeText
        {
            get => _formattedTimeText;
            private set => SetProperty(ref _formattedTimeText, value ?? DefaultFormattedTimeText);
        }

        public string FormattedFrameText
        {
            get => _formattedFrameText;
            private set => SetProperty(ref _formattedFrameText, value ?? DefaultFormattedFrameText);
        }

        public string ActiveClipName
        {
            get => _activeClipName;
            set => SetProperty(ref _activeClipName, value ?? string.Empty);
        }

        public string ActiveAvatarName
        {
            get => _activeAvatarName;
            set => SetProperty(ref _activeAvatarName, value ?? string.Empty);
        }

        public string ActiveMeshName
        {
            get => _activeMeshName;
            set => SetProperty(ref _activeMeshName, value ?? string.Empty);
        }

        public PreviewCandidateItem? SelectedAnimation
        {
            get => _selectedAnimation;
            set => SetProperty(ref _selectedAnimation, value);
        }

        public bool HasAvailableAnimations => AvailableAnimations.Count > 0;

        public MeshMaterialPreviewSlot? SelectedMaterialSlot
        {
            get => _selectedMaterialSlot;
            set => SetProperty(ref _selectedMaterialSlot, value);
        }

        public bool HasMaterialSlots => MaterialSlots.Count > 0;

        public static string FormatTimeComponent(double seconds)
        {
            var safeSeconds = SanitizeNonNegative(seconds);
            var totalCentiseconds = (long)Math.Round(safeSeconds * 100.0, MidpointRounding.AwayFromZero);
            var minutes = totalCentiseconds / 6000;
            var sec = (totalCentiseconds / 100) % 60;
            var centiseconds = totalCentiseconds % 100;
            return string.Create(CultureInfo.InvariantCulture, $"{minutes:D2}:{sec:D2}.{centiseconds:D2}");
        }

        public static string FormatAnimationTime(double currentSeconds, double durationSeconds)
        {
            return $"{FormatTimeComponent(currentSeconds)} / {FormatTimeComponent(durationSeconds)}";
        }

        public static string FormatFrameDisplay(int currentFrame, int totalFrames)
        {
            var safeTotal = Math.Max(0, totalFrames);
            var safeCurrent = Math.Clamp(currentFrame, 0, safeTotal);
            return string.Create(CultureInfo.InvariantCulture, $"Frame: {safeCurrent}/{safeTotal}");
        }

        public int ToggleWireframe()
        {
            WireframeMode = (_wireframeMode + 1) % WireframeModeCount;
            return _wireframeMode;
        }

        public int ToggleShadeMode()
        {
            ShadeMode = _shadeMode == 0 ? 1 : 0;
            UseTextures = _shadeMode == 0;
            return _shadeMode;
        }

        public bool ToggleNormals()
        {
            ShowNormals = !_showNormals;
            return _showNormals;
        }

        public bool ToggleAxes()
        {
            ShowAxes = !_showAxes;
            return _showAxes;
        }

        public bool ToggleSkeleton()
        {
            ShowSkeleton = !_showSkeleton;
            return _showSkeleton;
        }

        public bool ToggleMaterials()
        {
            ShowMaterials = !_showMaterials;
            return _showMaterials;
        }

        public bool ToggleUseTextures()
        {
            UseTextures = !_useTextures;
            ShadeMode = _useTextures ? 0 : 1;
            return _useTextures;
        }

        public bool TogglePlayPause()
        {
            if (!_isAnimationLoaded)
            {
                return false;
            }

            if (_isPlaying)
            {
                Pause();
            }
            else
            {
                Play();
            }

            return _isPlaying;
        }

        public bool Play()
        {
            if (!_isAnimationLoaded)
            {
                return false;
            }

            if (!_isLooping && _durationSeconds > 0.0 && _currentTimeSeconds >= _durationSeconds)
            {
                ApplyCurrentTimeCore(0.0, updateFrameFromTime: true);
            }

            IsPlaying = true;
            return true;
        }

        public void Pause()
        {
            IsPlaying = false;
        }

        public void Restart()
        {
            if (!_isAnimationLoaded)
            {
                return;
            }

            ApplyCurrentTimeCore(0.0, updateFrameFromTime: true);
            IsPlaying = true;
        }

        public double Seek(double seconds)
        {
            double target;
            if (double.IsNaN(seconds) || double.IsNegativeInfinity(seconds))
            {
                target = 0.0;
            }
            else if (double.IsPositiveInfinity(seconds))
            {
                target = _durationSeconds;
            }
            else
            {
                target = Math.Clamp(seconds, 0.0, _durationSeconds);
            }

            ApplyCurrentTimeCore(target, updateFrameFromTime: true);
            return _currentTimeSeconds;
        }

        public void SeekFrame(int currentFrame, int? totalFrames = null)
        {
            _dispatchToUi(() =>
            {
                if (totalFrames.HasValue)
                {
                    var safeTotal = Math.Max(0, totalFrames.Value);
                    SetProperty(ref _totalFrames, safeTotal, nameof(TotalFrames));
                    if (_sampleRate > 0.0 && safeTotal > 0 && _durationSeconds <= 0.0)
                    {
                        SetProperty(ref _durationSeconds, safeTotal / _sampleRate, nameof(DurationSeconds));
                    }
                }

                var maxFrame = Math.Max(0, _totalFrames);
                var clampedFrame = Math.Clamp(currentFrame, 0, maxFrame);
                SetProperty(ref _currentFrame, clampedFrame, nameof(CurrentFrame));

                if (_sampleRate > 0.0)
                {
                    var timeFromFrame = _durationSeconds > 0.0
                        ? Math.Clamp(clampedFrame / _sampleRate, 0.0, _durationSeconds)
                        : clampedFrame / _sampleRate;
                    SetProperty(ref _currentTimeSeconds, timeFromFrame, nameof(CurrentTimeSeconds));
                }

                FormattedFrameText = FormatFrameDisplay(_currentFrame, _totalFrames);
                FormattedTimeText = FormatAnimationTime(_currentTimeSeconds, _durationSeconds);
            });
        }

        /// <summary>
        /// Synchronizes frame index and exact monotonic playback time from <c>FrameTimelineClock</c> without
        /// re-deriving seconds from <c>frame / SampleRate</c> (critical for uneven 2D keyframe intervals).
        /// </summary>
        public void SyncFromTimeline(int currentFrame, int totalFrames, double currentTimeSeconds, double? durationSeconds = null)
        {
            _dispatchToUi(() =>
            {
                var safeTotal = Math.Max(0, totalFrames);
                SetProperty(ref _totalFrames, safeTotal, nameof(TotalFrames));

                if (durationSeconds.HasValue)
                {
                    var safeDur = SanitizeNonNegative(durationSeconds.Value);
                    SetProperty(ref _durationSeconds, safeDur, nameof(DurationSeconds));
                }
                else if (_sampleRate > 0.0 && safeTotal > 0 && _durationSeconds <= 0.0)
                {
                    SetProperty(ref _durationSeconds, safeTotal / _sampleRate, nameof(DurationSeconds));
                }

                var maxFrame = Math.Max(0, _totalFrames);
                var clampedFrame = Math.Clamp(currentFrame, 0, maxFrame);
                SetProperty(ref _currentFrame, clampedFrame, nameof(CurrentFrame));

                var safeTime = SanitizeNonNegative(currentTimeSeconds);
                if (_durationSeconds > 0.0)
                {
                    safeTime = Math.Clamp(safeTime, 0.0, _durationSeconds);
                }

                SetProperty(ref _currentTimeSeconds, safeTime, nameof(CurrentTimeSeconds));
                FormattedFrameText = FormatFrameDisplay(_currentFrame, _totalFrames);
                FormattedTimeText = FormatAnimationTime(_currentTimeSeconds, _durationSeconds);
            });
        }

        public double AdvanceTime(double deltaSeconds)
        {
            if (!_isAnimationLoaded || !_isPlaying || !double.IsFinite(deltaSeconds) || deltaSeconds <= 0.0)
            {
                return _currentTimeSeconds;
            }

            if (_durationSeconds <= 0.0)
            {
                ApplyCurrentTimeCore(0.0, updateFrameFromTime: true);
                return _currentTimeSeconds;
            }

            var scaledDelta = deltaSeconds * _playbackSpeed;
            var nextTime = _currentTimeSeconds + scaledDelta;

            if (_isLooping)
            {
                nextTime %= _durationSeconds;
                if (nextTime < 0.0)
                {
                    nextTime += _durationSeconds;
                }

                ApplyCurrentTimeCore(nextTime, updateFrameFromTime: true);
            }
            else
            {
                if (nextTime >= _durationSeconds)
                {
                    ApplyCurrentTimeCore(_durationSeconds, updateFrameFromTime: true);
                    IsPlaying = false;
                }
                else
                {
                    ApplyCurrentTimeCore(nextTime, updateFrameFromTime: true);
                }
            }

            return _currentTimeSeconds;
        }

        public double SetPlaybackSpeed(double speed)
        {
            PlaybackSpeed = speed;
            return _playbackSpeed;
        }

        public void SetAnimationState(
            bool isLoaded,
            string? clipName = null,
            string? avatarName = null,
            double durationSeconds = 0.0,
            double currentTimeSeconds = 0.0,
            bool isPlaying = false,
            bool? isLooping = null,
            double? playbackSpeed = null,
            int totalFrames = 0,
            double sampleRate = DefaultSampleRate,
            IReadOnlyList<PreviewCandidateItem>? availableAnimations = null,
            PreviewCandidateItem? selectedAnimation = null)
        {
            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    var safeRate = double.IsFinite(sampleRate) && sampleRate > 0.0 ? sampleRate : DefaultSampleRate;
                    SetProperty(ref _sampleRate, safeRate, nameof(SampleRate));

                    if (!isLoaded)
                    {
                        IsAnimationLoaded = false;
                        IsPlaying = false;
                        SetProperty(ref _durationSeconds, 0.0, nameof(DurationSeconds));
                        SetProperty(ref _currentTimeSeconds, 0.0, nameof(CurrentTimeSeconds));
                        SetProperty(ref _totalFrames, 0, nameof(TotalFrames));
                        SetProperty(ref _currentFrame, 0, nameof(CurrentFrame));
                        ActiveClipName = string.Empty;
                        ActiveAvatarName = string.Empty;
                        FormattedTimeText = DefaultFormattedTimeText;
                        FormattedFrameText = DefaultFormattedFrameText;
                        if (availableAnimations != null)
                        {
                            SetAvailableAnimationsCore(availableAnimations, selectedAnimation);
                        }
                        return;
                    }

                    var safeFrames = Math.Max(0, totalFrames);
                    var safeDuration = SanitizeNonNegative(durationSeconds);
                    if (safeDuration <= 0.0 && safeFrames > 0)
                    {
                        safeDuration = safeFrames / safeRate;
                    }
                    else if (safeFrames == 0 && safeDuration > 0.0)
                    {
                        safeFrames = Math.Max(1, (int)Math.Round(safeDuration * safeRate, MidpointRounding.AwayFromZero));
                    }

                    if (isLooping.HasValue)
                    {
                        IsLooping = isLooping.Value;
                    }

                    if (playbackSpeed.HasValue)
                    {
                        PlaybackSpeed = playbackSpeed.Value;
                    }

                    ActiveClipName = clipName ?? string.Empty;
                    if (avatarName != null)
                    {
                        ActiveAvatarName = avatarName;
                    }

                    SetProperty(ref _totalFrames, safeFrames, nameof(TotalFrames));
                    SetProperty(ref _durationSeconds, safeDuration, nameof(DurationSeconds));
                    IsAnimationLoaded = true;
                    ApplyCurrentTimeCore(currentTimeSeconds, updateFrameFromTime: true);
                    IsPlaying = isPlaying;

                    if (availableAnimations != null)
                    {
                        SetAvailableAnimationsCore(availableAnimations, selectedAnimation);
                    }
                    else if (selectedAnimation != null)
                    {
                        SelectedAnimation = selectedAnimation;
                    }
                }
            });
        }

        public void SetAvailableAnimations(
            IReadOnlyList<PreviewCandidateItem>? animations,
            PreviewCandidateItem? selectedAnimation = null)
        {
            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    SetAvailableAnimationsCore(animations, selectedAnimation);
                }
            });
        }

        private void SetAvailableAnimationsCore(
            IReadOnlyList<PreviewCandidateItem>? animations,
            PreviewCandidateItem? selectedAnimation)
        {
            var prevHas = HasAvailableAnimations;
            var items = animations ?? Array.Empty<PreviewCandidateItem>();
            if (items.Count == 0)
            {
                SelectedAnimation = null;
                if (AvailableAnimations.Count > 0)
                {
                    AvailableAnimations.Clear();
                }
            }
            else
            {
                AvailableAnimations.ReplaceAll(items);
                PreviewCandidateItem? effective = null;
                if (selectedAnimation != null)
                {
                    for (var i = 0; i < AvailableAnimations.Count; i++)
                    {
                        if (ReferenceEquals(AvailableAnimations[i], selectedAnimation))
                        {
                            effective = AvailableAnimations[i];
                            break;
                        }
                    }
                }

                effective ??= AvailableAnimations[0];
                SelectedAnimation = effective;
            }

            if (HasAvailableAnimations != prevHas)
            {
                OnPropertyChanged(nameof(HasAvailableAnimations));
            }
        }

        public void SetMeshAndRigSummary(
            string? meshSummary,
            string? associatedMaterialsSummary = null,
            string? rigSummary = null,
            string? meshName = null,
            string? avatarName = null)
        {
            _dispatchToUi(() =>
            {
                if (meshSummary != null)
                {
                    MeshSummaryText = meshSummary;
                }

                if (associatedMaterialsSummary != null)
                {
                    AssociatedMaterialsSummary = associatedMaterialsSummary;
                }

                if (rigSummary != null)
                {
                    RigSummaryText = rigSummary;
                }

                if (meshName != null)
                {
                    ActiveMeshName = meshName;
                }

                if (avatarName != null)
                {
                    ActiveAvatarName = avatarName;
                }
            });
        }

        public void SetMaterialSlots(IReadOnlyList<MeshMaterialPreviewSlot>? slots, int selectedIndex = 0)
        {
            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    var prevHas = HasMaterialSlots;
                    var items = slots ?? Array.Empty<MeshMaterialPreviewSlot>();
                    if (items.Count == 0)
                    {
                        SelectedMaterialSlot = null;
                        if (MaterialSlots.Count > 0)
                        {
                            MaterialSlots.Clear();
                        }
                    }
                    else
                    {
                        MaterialSlots.ReplaceAll(items);
                        var idx = Math.Clamp(selectedIndex, 0, MaterialSlots.Count - 1);
                        SelectedMaterialSlot = MaterialSlots[idx];
                    }

                    if (HasMaterialSlots != prevHas)
                    {
                        OnPropertyChanged(nameof(HasMaterialSlots));
                    }
                }
            });
        }

        public void ClearMaterialSlots()
        {
            SetMaterialSlots(null);
        }

        public void Reset()
        {
            _rigCache.Clear();
            _dispatchToUi(() =>
            {
                lock (_stateLock)
                {
                    WireframeMode = 0;
                    ShadeMode = 0;
                    ShowNormals = false;
                    ShowAxes = true;
                    ShowMesh = true;
                    ShowSkeleton = true;
                    SkeletonXRay = true;
                    ShowMaterials = true;
                    UseTextures = true;
                    ShowFullModelGroup = true;
                    HasMultiPartModelGroup = false;
                    ModelGroupPartCount = 0;
                    ViewPreset = MeshPreviewViewPreset.Auto;
                    BoneScale = DefaultBoneScale;
                    MeshDensityPercent = DefaultMeshDensityPercent;
                    IsGeometryControlsVisible = false;
                    IsBoneControlsVisible = false;
                    MeshSummaryText = string.Empty;
                    AssociatedMaterialsSummary = string.Empty;
                    RigSummaryText = string.Empty;
                    IsPlaying = false;
                    IsAnimationLoaded = false;
                    IsLooping = true;
                    SetProperty(ref _durationSeconds, 0.0, nameof(DurationSeconds));
                    SetProperty(ref _currentTimeSeconds, 0.0, nameof(CurrentTimeSeconds));
                    PlaybackSpeed = DefaultPlaybackSpeed;
                    SetProperty(ref _sampleRate, DefaultSampleRate, nameof(SampleRate));
                    SetProperty(ref _totalFrames, 0, nameof(TotalFrames));
                    SetProperty(ref _currentFrame, 0, nameof(CurrentFrame));
                    FormattedTimeText = DefaultFormattedTimeText;
                    FormattedFrameText = DefaultFormattedFrameText;
                    ActiveClipName = string.Empty;
                    ActiveAvatarName = string.Empty;
                    ActiveMeshName = string.Empty;
                    SetAvailableAnimationsCore(null, null);
                    SetMaterialSlots(null);
                    bool hadBlendShapes = BlendShapes.Count > 0 || FilteredBlendShapes.Count > 0 || !string.IsNullOrEmpty(_blendShapeFilterText);
                    if (BlendShapes.Count > 0)
                    {
                        BlendShapes.Clear();
                    }
                    if (FilteredBlendShapes.Count > 0)
                    {
                        FilteredBlendShapes.Clear();
                    }
                    SetProperty(ref _blendShapeFilterText, string.Empty, nameof(BlendShapeFilterText));
                    if (hadBlendShapes)
                    {
                        OnPropertyChanged(nameof(HasBlendShapes));
                        OnPropertyChanged(nameof(BlendShapesHeaderText));
                    }
                }
            });
        }

        private void ApplyCurrentTimeCore(double rawSeconds, bool updateFrameFromTime)
        {
            var clamped = Math.Clamp(SanitizeNonNegative(rawSeconds), 0.0, _durationSeconds);
            SetProperty(ref _currentTimeSeconds, clamped, nameof(CurrentTimeSeconds));
            UpdateFormattedTimeAndFrameCore(updateFrameFromTime);
        }

        private void UpdateFormattedTimeAndFrameCore(bool updateFrameFromTime)
        {
            FormattedTimeText = FormatAnimationTime(_currentTimeSeconds, _durationSeconds);
            if (updateFrameFromTime && _totalFrames > 0 && _sampleRate > 0.0)
            {
                var computedFrame = (int)Math.Round(_currentTimeSeconds * _sampleRate, MidpointRounding.AwayFromZero);
                var clampedFrame = Math.Clamp(computedFrame, 0, _totalFrames);
                SetProperty(ref _currentFrame, clampedFrame, nameof(CurrentFrame));
            }

            FormattedFrameText = FormatFrameDisplay(_currentFrame, _totalFrames);
        }

        private static int NormalizeWireframeMode(int mode)
        {
            var mod = mode % WireframeModeCount;
            return mod < 0 ? mod + WireframeModeCount : mod;
        }

        private static double ClampBoneScale(double scale)
        {
            if (!double.IsFinite(scale))
            {
                return DefaultBoneScale;
            }

            return Math.Clamp(scale, MinBoneScale, MaxBoneScale);
        }

        private static double ClampMeshDensityPercent(double density)
        {
            if (!double.IsFinite(density))
            {
                return DefaultMeshDensityPercent;
            }

            return Math.Clamp(density, MinMeshDensityPercent, MaxMeshDensityPercent);
        }

        private static double ClampPlaybackSpeed(double speed)
        {
            if (double.IsNaN(speed))
            {
                return DefaultPlaybackSpeed;
            }

            if (double.IsNegativeInfinity(speed))
            {
                return MinPlaybackSpeed;
            }

            if (double.IsPositiveInfinity(speed))
            {
                return MaxPlaybackSpeed;
            }

            return Math.Clamp(speed, MinPlaybackSpeed, MaxPlaybackSpeed);
        }

        private static double SanitizeNonNegative(double value)
        {
            if (!double.IsFinite(value) || value < 0.0)
            {
                return 0.0;
            }

            return value;
        }
    }
}
