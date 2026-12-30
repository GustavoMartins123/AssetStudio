#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels;

public sealed class SceneLayerFilterItem : ViewModelBase
{
    private bool _isVisible = true;
    private readonly Action _onVisibilityChanged;

    public SceneLayerFilterItem(int layer, string name, int itemCount, Action onVisibilityChanged)
    {
        Layer = layer;
        Name = name;
        ItemCount = itemCount;
        _onVisibilityChanged = onVisibilityChanged;
    }

    public int Layer { get; }
    public string Name { get; }
    public int ItemCount { get; }
    public string DisplayLabel => $"{Layer}: {Name} ({ItemCount})";

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (SetProperty(ref _isVisible, value))
            {
                _onVisibilityChanged();
            }
        }
    }
}

/// <summary>
/// Pure MVVM ViewModel governing Full-Scene 3D Preview state: free-fly camera toggle,
/// 6-plane frustum culling, renderer/collider/trigger/inactive toggles, per-layer visibility,
/// and live culling statistics (zero Avalonia imports).
/// </summary>
public sealed record Scene3DScriptChoice(string Name, string SourceFileName, long PathId)
{
    public override string ToString() => Name;
}

public sealed record Scene3DCameraChoice(string Label, Scene3DCameraInfo? Camera, bool FromCurrentScene)
{
    internal static readonly Scene3DCameraChoice Studio = new("AssetStudio camera", null, true);
    public override string ToString() => Label;
}

public sealed partial class Scene3DPreviewViewModel : ViewModelBase
{
    private bool _isSceneModeActive;
    private bool _isLoading;
    private string _loadingTitle = string.Empty;
    private string _loadingStatusText = string.Empty;
    private double _loadingProgressPercent;
    private bool _isLoadingIndeterminate = true;
    private string _sceneTitle = string.Empty;
    private bool _isFreeCameraEnabled = true;
    private readonly Dictionary<string, Scene3DCameraChoice> _projectCameras = new(StringComparer.Ordinal);
    private string? _cameraProjectRoot;
    private Scene3DCameraChoice _selectedCamera = Scene3DCameraChoice.Studio;
    private int _selectedViewModeIndex;
    private bool _enableFrustumCulling = true;
    private bool _enableOcclusionCulling = true;
    private bool _enableLodGroups = true;
    private bool _showRenderers = true;
    private bool _showColliders;
    private bool _showTriggers = true;
    private bool _showInactiveObjects;
    private bool _showInactiveAutoEnabled;
    private double _cameraMoveSpeed = 8.0;
    private int _totalItemCount;
    private int _visibleItemCount;
    private int _culledByFrustumCount;
    private int _culledByOcclusionCount;
    private bool _isGpuOcclusionActive;
    private int _culledByFilterCount;
    private int _culledByLodCount;
    private string _cameraPositionText = "Pos: (0.0, 0.0, 0.0)";
    private string _shadingSummaryText = string.Empty;
    private int _selectedDisplayModeIndex;
    private bool _useSceneLights = true;
    private string _lightingSummaryText = "Lighting: Studio";
    private Scene3DPreviewSnapshot? _currentSnapshot;
    private int _pendingEditCount;
    private int _queuedEditCount;
    private string _selectedItemEditBadge = string.Empty;
    private Scene3DScriptChoice? _selectedScriptChoice;
    private Scene3DRenderItem? _selectedItem;
    private string _selectedItemName = string.Empty;
    private string _selectedItemHierarchyPath = string.Empty;
    private string _selectedItemMaterialSummary = string.Empty;
    private string _selectedItemShadingModeBadge = string.Empty;
    private string _selectedItemFeaturesText = string.Empty;
    private bool _isTransformGizmoActive;
    private Scene3DGizmoSpace _gizmoSpace = Scene3DGizmoSpace.World;
    private bool _isWalkModeEnabled;
    private bool _isThirdPersonWalkCamera = true;
    private double _walkCapsuleHeight = 1.70;
    private double _walkCapsuleRadius = 0.32;
    private double _walkMoveSpeed = 4.5;
    private double _walkStepOffset = 0.42;
    private bool _walkUseVisualMeshFallback = true;
    private bool _useVisualMeshColliders;
    private uint _visibleLayerMask = uint.MaxValue;
    private bool _hasAllLayersHidden;
    private bool _showVolumeOverlay;
    private bool _showCameraOverlay;
    private bool _showLightOverlay;
    private int _selectedMeshDebugModeIndex;
    private int _selectedDiagnosticBufferModeIndex;
    private string _walkStatusText = string.Empty;
    private int _selectedWalkAvatarModeIndex;
    private int _selectedWalkAvatarShaderModeIndex;
    private int _selectedWalkAvatarOutlinePresetIndex = 2;
    private double _walkAvatarOutlineWidth = 0.0033;
    private string? _customWalkAvatarPath;
    private string _customWalkAvatarError = string.Empty;
    private bool _suppressBrowseOnCustomModeSelect;
    private bool _isControlsOverlayExpanded = true;
    private bool _isLayersExpanded = true;

    public Scene3DPreviewViewModel()
        : this(isShaderViewAvailable: null)
    {
    }

    internal Scene3DPreviewViewModel(Func<bool>? isShaderViewAvailable)
    {
        IsShaderViewAvailable = isShaderViewAvailable?.Invoke() ?? ShaderPreviewRendererFactory.Default.IsAvailable;
        LayerFilters = new BulkObservableCollection<SceneLayerFilterItem>();
        ResetCameraCommand = new RelayCommand(() => ResetCameraRequested?.Invoke());
        SelectAllLayersCommand = new RelayCommand(() => SetAllLayersVisible(true));
        ClearLayersCommand = new RelayCommand(() => SetAllLayersVisible(false));
        ExitSceneModeCommand = new RelayCommand(() =>
        {
            if (LeaveSceneGuardAsync != null)
            {
                _ = ExitSceneModeWithGuardAsync();
                return;
            }

            ExitSceneModeCore();
        });
        QueueAllEditsCommand = new RelayCommand(
            () => QueueAllEditsRequested?.Invoke(),
            () => HasPendingEdits);
        EditSelectedMeshCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null && CanInspectSelectedMesh)
                {
                    EditMeshRequested?.Invoke(_selectedItem);
                }
            },
            () => CanInspectSelectedMesh);
        EditSelectedTextureCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null && CanEditSelectedTexture)
                {
                    EditTextureRequested?.Invoke(_selectedItem);
                }
            },
            () => CanEditSelectedTexture);
        EditSelectedScriptCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null && CanEditSelectedTransform)
                {
                    EditScriptRequested?.Invoke(_selectedItem);
                }
            },
            () => CanEditSelectedTransform);
        AnimateSelectedCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null && CanEditSelectedTransform)
                {
                    AnimateRequested?.Invoke(_selectedItem);
                }
            },
            () => CanEditSelectedTransform);
        ToggleAnimationPauseCommand = new RelayCommand(
            () => AnimationPauseToggled?.Invoke(),
            () => IsAnimationPlaying && AnimationDuration > 0.0);
        StopAnimationCommand = new RelayCommand(
            () => StopAnimationRequested?.Invoke(),
            () => IsAnimationPlaying);
        PreviousAnimationFrameCommand = new RelayCommand(
            () => AnimationStepRequested?.Invoke(-1),
            () => CanStepAnimation);
        NextAnimationFrameCommand = new RelayCommand(
            () => AnimationStepRequested?.Invoke(1),
            () => CanStepAnimation);
        CancelLoadingCommand = new RelayCommand(() =>
        {
            IsLoading = false;
            LoadingStatusText = string.Empty;
            CancelLoadingRequested?.Invoke();
        });
        FocusSelectedInHierarchyCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null)
                {
                    FocusInHierarchyRequested?.Invoke(_selectedItem);
                }
            },
            () => CanFocusSelectedInHierarchy);
        InspectSelectedMeshCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null)
                {
                    InspectMeshRequested?.Invoke(_selectedItem);
                }
            },
            () => CanInspectSelectedMesh);
        InspectSelectedMaterialCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null)
                {
                    InspectMaterialRequested?.Invoke(_selectedItem);
                }
            },
            () => CanInspectSelectedMaterial);
        EditSelectedMaterialCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null && CanInspectSelectedMaterial)
                {
                    EditMaterialRequested?.Invoke(_selectedItem);
                }
            },
            () => CanInspectSelectedMaterial);
        EditSelectedTransformCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null && CanEditSelectedTransform)
                {
                    EditTransformRequested?.Invoke(_selectedItem);
                }
            },
            () => CanEditSelectedTransform);
        ExportSelectedItemCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null && CanExportSelectedItem)
                {
                    ExportSelectedItemRequested?.Invoke(_selectedItem);
                }
            },
            () => CanExportSelectedItem);
        InspectSelectedDumpCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null)
                {
                    InspectDumpRequested?.Invoke(_selectedItem);
                }
            },
            () => HasSelectedItem);
        InspectSelectedReferencesCommand = new RelayCommand(
            () =>
            {
                if (_selectedItem != null)
                {
                    InspectReferencesRequested?.Invoke(_selectedItem);
                }
            },
            () => HasSelectedItem);
        ClearSelectionCommand = new RelayCommand(
            () => ClearSelectionCore(raiseClearedEvent: true),
            () => HasSelectedItem);
        SetGizmoLocalSpaceCommand = new RelayCommand(
            () => GizmoSpaceChangedRequested?.Invoke(Scene3DGizmoSpace.Local),
            () => _isTransformGizmoActive);
        SetGizmoGlobalSpaceCommand = new RelayCommand(
            () => GizmoSpaceChangedRequested?.Invoke(Scene3DGizmoSpace.World),
            () => _isTransformGizmoActive);
        ToggleGizmoSpaceCommand = new RelayCommand(
            () => GizmoSpaceChangedRequested?.Invoke(_gizmoSpace == Scene3DGizmoSpace.Local ? Scene3DGizmoSpace.World : Scene3DGizmoSpace.Local),
            () => _isTransformGizmoActive);
        ToggleWalkModeCommand = new RelayCommand(
            () => IsWalkModeEnabled = !IsWalkModeEnabled,
            () => CanUseWalkMode);
        ToggleWalkPerspectiveCommand = new RelayCommand(
            () => IsThirdPersonWalkCamera = !IsThirdPersonWalkCamera,
            () => IsWalkModeEnabled);
        BrowseCustomWalkAvatarCommand = new RelayCommand(
            () => BrowseCustomWalkAvatarRequested?.Invoke(),
            () => IsWalkModeEnabled);
        TeleportWalkToSelectedCommand = new RelayCommand(
            () =>
            {
                if (_isWalkModeEnabled && _selectedItem != null)
                {
                    TeleportWalkToSelectedRequested?.Invoke(_selectedItem);
                }
            },
            () => _isWalkModeEnabled && HasSelectedItem);
        ToggleControlsOverlayCommand = new RelayCommand(
            () => IsControlsOverlayExpanded = !IsControlsOverlayExpanded);
        ToggleLayersExpandedCommand = new RelayCommand(
            () => IsLayersExpanded = !IsLayersExpanded);
        ToggleEffectsExpandedCommand = new RelayCommand(
            () => IsEffectsExpanded = !IsEffectsExpanded);
    }

    public event Action? FiltersChanged;
    public event Action? ResetCameraRequested;
    public event Action? CameraChanged;
    public event Action? ExitSceneModeRequested;
    public event Action? CancelLoadingRequested;
    public event Action<Scene3DGizmoSpace>? GizmoSpaceChangedRequested;
    public event Action<Scene3DRenderItem>? FocusInHierarchyRequested;
    public event Action<Scene3DRenderItem>? InspectMeshRequested;
    public event Action<Scene3DRenderItem>? InspectMaterialRequested;
    public event Action<Scene3DRenderItem>? EditMaterialRequested;
    public event Action<Scene3DRenderItem>? EditTransformRequested;
    public event Action<Scene3DRenderItem>? ExportSelectedItemRequested;
    public event Action<Scene3DRenderItem>? InspectDumpRequested;
    public event Action<Scene3DRenderItem>? InspectReferencesRequested;
    public event Action? SelectionCleared;
    public event Action? QueueAllEditsRequested;
    public event Action<Scene3DRenderItem>? EditMeshRequested;
    public event Action<Scene3DRenderItem>? EditTextureRequested;
    public event Action<Scene3DRenderItem>? EditScriptRequested;
    public event Action<Scene3DScriptChoice>? ScriptChoiceSelected;
    public event Action<Scene3DRenderItem>? AnimateRequested;
    public event Action<bool>? ShaderViewToggled;
    public event Action? ShaderViewSceneResetRequested;
    public event Action? ShaderOptionsChanged;
    public event Action<bool>? WalkModeChanged;
    public event Action? WalkSettingsChanged;
    public event Action? WalkAvatarChanged;
    public event Action? BrowseCustomWalkAvatarRequested;
    public event Action<Scene3DRenderItem>? TeleportWalkToSelectedRequested;
    public event Action? SpatialOverlaysChanged;
    public event Action<Scene3DMeshDebugMode>? MeshDebugModeChanged;
    public event Action<Scene3DDiagnosticBufferMode>? DiagnosticBufferModeChanged;

    private bool? _useOriginalShaders;
    private bool _enableShadows = true;
    private bool _enableSkybox = true;
    private bool _enableSceneFog = true;
    private string _shaderViewStatusText = string.Empty;

    public bool IsShaderViewAvailable { get; private set; }

    internal void RefreshShaderAvailability()
    {
        bool available = ShaderPreviewRendererFactory.Default.IsAvailable;
        if (available == IsShaderViewAvailable) return;
        IsShaderViewAvailable = available;
        OnPropertyChanged(nameof(IsShaderViewAvailable));
        OnPropertyChanged(nameof(CanToggleShaderView));
        OnPropertyChanged(nameof(IsShaderViewEnabled));
        OnPropertyChanged(nameof(UseOriginalShaders));
    }
    private bool IsUrpScene => _currentSnapshot?.Environment?.UsesUniversalPipeline == true;
    public bool CanToggleShaderView => IsShaderViewAvailable || UseOriginalShaders;
    public bool IsShaderViewEnabled => UseOriginalShaders && IsShaderViewAvailable && _currentSnapshot?.Environment?.OriginalShaderError == null;

    public bool UseOriginalShaders
    {
        get => _useOriginalShaders ?? (IsShaderViewAvailable || IsUrpScene);
        set
        {
            if (value == UseOriginalShaders || (value && !IsShaderViewAvailable))
                return;

            _useOriginalShaders = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsShaderViewEnabled));
            OnPropertyChanged(nameof(CanToggleShaderView));
            NotifyEffectPreviewAvailability();
            ShaderViewStatusText = string.Empty;
            ShaderViewToggled?.Invoke(IsShaderViewEnabled);
            UpdateInactiveShaderStatus();
        }
    }

    public bool EnableShadows
    {
        get => _enableShadows;
        set
        {
            if (SetProperty(ref _enableShadows, value))
            {
                ShaderOptionsChanged?.Invoke();
            }
        }
    }

    public bool EnableSkybox
    {
        get => _enableSkybox;
        set
        {
            if (SetProperty(ref _enableSkybox, value))
            {
                ShaderOptionsChanged?.Invoke();
            }
        }
    }

    public bool EnableSceneFog
    {
        get => _enableSceneFog;
        set
        {
            if (SetProperty(ref _enableSceneFog, value))
            {
                ShaderOptionsChanged?.Invoke();
            }
        }
    }

    public string ShaderViewStatusText
    {
        get => _shaderViewStatusText;
        set => SetProperty(ref _shaderViewStatusText, value ?? string.Empty);
    }

    public void ResetShaderViewForNewScene()
    {
        OnPropertyChanged(nameof(UseOriginalShaders));
        OnPropertyChanged(nameof(IsShaderViewEnabled));
        OnPropertyChanged(nameof(CanToggleShaderView));
        ShaderViewStatusText = string.Empty;
        ShaderViewSceneResetRequested?.Invoke();
        UpdateInactiveShaderStatus();
    }

    private void UpdateInactiveShaderStatus()
    {
        if (!IsSceneModeActive)
            return;
        if (!UseOriginalShaders)
            ShaderViewStatusText = "Original shaders off";
        else if (_currentSnapshot?.Environment?.OriginalShaderError is { } error)
            ShaderViewStatusText = $"Original shaders unavailable. {error} Switch off Shaders to inspect the scene.";
        else if (!IsShaderViewAvailable)
            ShaderViewStatusText = "URP shaders unavailable: no compatible GPU backend.";
    }
    public event Action<Scene3DAnimationChoice>? AnimationChoiceSelected;
    public event Action? AnimationPauseToggled;
    public event Action<double>? AnimationSeekRequested;
    public event Action<int>? AnimationStepRequested;
    public event Action<double>? AnimationSpeedChanged;
    public event Action<bool>? AnimationLoopChanged;
    public event Action? StopAnimationRequested;

    private Scene3DAnimationChoice? _selectedAnimationChoice;
    private bool _isAnimationPlaying;
    private bool _isAnimationPaused;
    private string _animationClipName = string.Empty;
    private string _animationStatusText = string.Empty;
    private double _animationDuration;
    private double _animationPosition;
    private int _animationFrameCount;
    private bool _animationLooping = true;
    private int _selectedAnimationSpeedIndex = 2;

    public RelayCommand AnimateSelectedCommand { get; }

    public RelayCommand ToggleAnimationPauseCommand { get; }

    public RelayCommand StopAnimationCommand { get; }
    public RelayCommand PreviousAnimationFrameCommand { get; }
    public RelayCommand NextAnimationFrameCommand { get; }

    public BulkObservableCollection<Scene3DAnimationChoice> AnimationChoices { get; } = new();

    public bool HasAnimationChoices => AnimationChoices.Count > 0;

    public Scene3DAnimationChoice? SelectedAnimationChoice
    {
        get => _selectedAnimationChoice;
        set
        {
            if (SetProperty(ref _selectedAnimationChoice, value) && value != null)
            {
                AnimationChoiceSelected?.Invoke(value);
            }
        }
    }

    public void SetAnimationChoices(IReadOnlyList<Scene3DAnimationChoice> choices, Scene3DAnimationChoice? selected = null)
    {
        AnimationChoices.Clear();
        foreach (var choice in choices ?? Array.Empty<Scene3DAnimationChoice>())
        {
            AnimationChoices.Add(choice);
        }

        _selectedAnimationChoice = selected;
        OnPropertyChanged(nameof(SelectedAnimationChoice));
        OnPropertyChanged(nameof(HasAnimationChoices));
    }

    public bool IsAnimationPlaying
    {
        get => _isAnimationPlaying;
        set
        {
            if (SetProperty(ref _isAnimationPlaying, value))
            {
                if (!value)
                {
                    IsAnimationPaused = false;
                }
                ToggleAnimationPauseCommand.NotifyCanExecuteChanged();
                StopAnimationCommand.NotifyCanExecuteChanged();
                PreviousAnimationFrameCommand.NotifyCanExecuteChanged();
                NextAnimationFrameCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsAnimationPaused
    {
        get => _isAnimationPaused;
        set
        {
            if (SetProperty(ref _isAnimationPaused, value))
            {
                OnPropertyChanged(nameof(AnimationPauseButtonText));
            }
        }
    }

    public string AnimationPauseButtonText => _isAnimationPaused ? "Resume" : "Pause";

    public string AnimationClipName
    {
        get => _animationClipName;
        set => SetProperty(ref _animationClipName, value);
    }

    public string AnimationStatusText
    {
        get => _animationStatusText;
        set => SetProperty(ref _animationStatusText, value ?? string.Empty);
    }

    public double AnimationDuration
    {
        get => _animationDuration;
        set
        {
            if (SetProperty(ref _animationDuration, value))
            {
                ToggleAnimationPauseCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(CanScrubAnimation));
            }
        }
    }

    public bool CanScrubAnimation => _animationDuration > 0.0;

    public double AnimationPosition
    {
        get => _animationPosition;
        set
        {
            if (IsAnimationPlaying && double.IsFinite(value) && SetProperty(ref _animationPosition, value))
            {
                AnimationSeekRequested?.Invoke(value);
            }
        }
    }

    public void SetAnimationPosition(double position) => SetProperty(ref _animationPosition, position, nameof(AnimationPosition));

    public int AnimationFrameCount
    {
        get => _animationFrameCount;
        set
        {
            if (SetProperty(ref _animationFrameCount, value))
            {
                PreviousAnimationFrameCommand.NotifyCanExecuteChanged();
                NextAnimationFrameCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private bool CanStepAnimation => IsAnimationPlaying && AnimationFrameCount > 1;

    public bool AnimationLooping
    {
        get => _animationLooping;
        set
        {
            if (SetProperty(ref _animationLooping, value))
            {
                AnimationLoopChanged?.Invoke(value);
            }
        }
    }

    private static readonly double[] AnimationSpeeds = { 0.25, 0.5, FrameTimelineClock.DefaultPlaybackSpeed, 1.5, 2.0 };

    public IReadOnlyList<string> AnimationSpeedLabels { get; } = Array.ConvertAll(AnimationSpeeds,
        static speed => string.Create(CultureInfo.InvariantCulture, $"{speed:0.##}×"));

    public double AnimationSpeed => AnimationSpeeds[_selectedAnimationSpeedIndex];

    public int SelectedAnimationSpeedIndex
    {
        get => _selectedAnimationSpeedIndex;
        set
        {
            if ((uint)value < (uint)AnimationSpeeds.Length && SetProperty(ref _selectedAnimationSpeedIndex, value))
            {
                AnimationSpeedChanged?.Invoke(AnimationSpeed);
            }
        }
    }

    public RelayCommand EditSelectedMeshCommand { get; }

    public RelayCommand EditSelectedTextureCommand { get; }

    public RelayCommand EditSelectedScriptCommand { get; }

    public BulkObservableCollection<Scene3DScriptChoice> ScriptChoices { get; } = new();

    public bool HasScriptChoices => ScriptChoices.Count > 0;

    public Scene3DScriptChoice? SelectedScriptChoice
    {
        get => _selectedScriptChoice;
        set
        {
            if (SetProperty(ref _selectedScriptChoice, value) && value != null)
            {
                ScriptChoiceSelected?.Invoke(value);
            }
        }
    }

    public void SetScriptChoices(IReadOnlyList<Scene3DScriptChoice> choices)
    {
        _selectedScriptChoice = null;
        OnPropertyChanged(nameof(SelectedScriptChoice));
        ScriptChoices.Clear();
        foreach (var choice in choices ?? Array.Empty<Scene3DScriptChoice>())
        {
            ScriptChoices.Add(choice);
        }
        OnPropertyChanged(nameof(HasScriptChoices));
    }

    public bool CanEditSelectedTexture =>
        _selectedItem != null && !_selectedItem.IsCollider && _selectedItem.TextureIndex >= 0;

    public int QueuedEditCount
    {
        get => _queuedEditCount;
        set
        {
            int clamped = Math.Max(0, value);
            if (SetProperty(ref _queuedEditCount, clamped))
            {
                OnPropertyChanged(nameof(HasQueuedEdits));
                OnPropertyChanged(nameof(QueuedEditsText));
            }
        }
    }

    public bool HasQueuedEdits => _queuedEditCount > 0;

    public string QueuedEditsText => _queuedEditCount == 1
        ? "1 in queue"
        : string.Create(CultureInfo.InvariantCulture, $"{_queuedEditCount} in queue");

    public string SelectedItemEditBadge
    {
        get => _selectedItemEditBadge;
        set
        {
            if (SetProperty(ref _selectedItemEditBadge, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasSelectedItemEditBadge));
            }
        }
    }

    public bool HasSelectedItemEditBadge => !string.IsNullOrEmpty(_selectedItemEditBadge);

    public Func<Task<bool>>? LeaveSceneGuardAsync { get; set; }

    public RelayCommand QueueAllEditsCommand { get; }

    public int PendingEditCount
    {
        get => _pendingEditCount;
        set
        {
            int clamped = Math.Max(0, value);
            if (SetProperty(ref _pendingEditCount, clamped))
            {
                OnPropertyChanged(nameof(HasPendingEdits));
                OnPropertyChanged(nameof(PendingEditsButtonText));
                QueueAllEditsCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasPendingEdits => _pendingEditCount > 0;

    public string PendingEditsButtonText => _pendingEditCount == 1
        ? "Queue 1 edit"
        : string.Create(CultureInfo.InvariantCulture, $"Queue {_pendingEditCount} edits");

    private async Task ExitSceneModeWithGuardAsync()
    {
        var guard = LeaveSceneGuardAsync;
        if (guard != null && !await guard())
        {
            return;
        }

        ExitSceneModeCore();
    }

    private void ExitSceneModeCore()
    {
        ResetEffects();
        ResetWalkAndOverlayState();
        IsControlsOverlayExpanded = true;
        IsLayersExpanded = true;
        ClearSelectionCore(raiseClearedEvent: true);
        IsLoading = false;
        IsSceneModeActive = false;
        ResetShaderViewForNewScene();
        ExitSceneModeRequested?.Invoke();
    }

    public BulkObservableCollection<SceneLayerFilterItem> LayerFilters { get; }

    public IReadOnlyList<string> DisplayModeOptions { get; } = new[]
    {
        "Lit PBR",
        "Albedo Only",
        "Wireframe",
        "Normals",
        "Shading Heatmap"
    };

    public IReadOnlyList<string> MeshDebugModeOptions { get; } = new[]
    {
        "Debug: Off",
        "UVs",
        "Tangents",
        "Bone Weights"
    };

    public IReadOnlyList<string> DiagnosticBufferModeOptions { get; } = new[]
    {
        "Buffer: Off",
        "Albedo",
        "Base Color",
        "Normals",
        "Tangents",
        "Bitangents",
        "Depth",
        "Linear Depth",
        "Object ID",
        "Material ID",
        "UV0",
        "UV1",
        "Metallic",
        "Roughness",
        "Smoothness",
        "Ambient Occlusion",
        "Emission",
        "Alpha",
        "Direct Lighting",
        "Indirect Lighting",
        "Shadow Mask",
        "Lightmaps",
        "Reflection Probes",
        "Motion Vectors",
        "GBuffer",
        "Pre-Post-Processing",
        "Post-Processing"
    };

    public IReadOnlyList<string> ShadingModeOptions { get; } = new[]
    {
        "Lit PBR",
        "Wireframe",
        "Shading Heatmap",
        "Bone Weights",
        "Albedo",
        "Base Color",
        "Normals",
        "Tangents",
        "Bitangents",
        "Depth",
        "Linear Depth",
        "Object ID",
        "Material ID",
        "UV0",
        "UV1",
        "Metallic",
        "Roughness",
        "Smoothness",
        "Ambient Occlusion",
        "Emission",
        "Alpha",
        "Direct Lighting",
        "Indirect Lighting",
        "Shadow Mask",
        "Lightmaps",
        "Reflection Probes",
        "Motion Vectors",
        "GBuffer",
        "Pre-Post-Processing",
        "Post-Processing"
    };

    public IReadOnlyList<string> WalkAvatarModeOptions { get; } = new[]
    {
        "Character",
        "Capsule",
        "Custom .glb"
    };

    public IReadOnlyList<string> WalkAvatarShaderModeOptions { get; } = new[]
    {
        "Toon",
        "PBR"
    };

    private static readonly double[] WalkAvatarOutlinePresetWidths = { 0.0, 0.0018, 0.0033, 0.0056 };

    public IReadOnlyList<string> WalkAvatarOutlinePresetOptions { get; } = new[]
    {
        "Outline: Off",
        "Outline: Thin",
        "Outline: Med",
        "Outline: Bold"
    };

    public RelayCommand ToggleWalkModeCommand { get; }
    public RelayCommand ToggleWalkPerspectiveCommand { get; }
    public RelayCommand BrowseCustomWalkAvatarCommand { get; }
    public RelayCommand TeleportWalkToSelectedCommand { get; }
    public RelayCommand ToggleControlsOverlayCommand { get; }
    public RelayCommand ToggleLayersExpandedCommand { get; }

    public bool IsControlsOverlayExpanded
    {
        get => _isControlsOverlayExpanded;
        set
        {
            if (SetProperty(ref _isControlsOverlayExpanded, value))
            {
                if (!value) IsEffectsExpanded = false;
                OnPropertyChanged(nameof(IsControlsOverlayCollapsed));
                OnPropertyChanged(nameof(ControlsOverlayToggleText));
                OnPropertyChanged(nameof(ControlsOverlayToggleToolTip));
            }
        }
    }

    public bool IsControlsOverlayCollapsed => !_isControlsOverlayExpanded;

    public string ControlsOverlayToggleText => _isControlsOverlayExpanded ? "Hide HUD ▴" : "Controls ▾";

    public string ControlsOverlayToggleToolTip => _isControlsOverlayExpanded
        ? "Hide Scene 3D controls overlay"
        : "Show Scene 3D controls overlay";

    public bool HasLayerFilters => LayerFilters.Count > 0;

    public bool IsLayersExpanded
    {
        get => _isLayersExpanded;
        set
        {
            if (SetProperty(ref _isLayersExpanded, value))
            {
                OnPropertyChanged(nameof(LayersToggleText));
                OnPropertyChanged(nameof(LayersToggleToolTip));
            }
        }
    }

    public string LayersToggleText => string.Create(
        CultureInfo.InvariantCulture,
        $"Layers ({LayerFilters.Count}) {(_isLayersExpanded ? "▴" : "▾")}");

    public string LayersToggleToolTip => _isLayersExpanded
        ? "Collapse scene layer filters"
        : "Expand scene layer filters";

    public ICommand ResetCameraCommand { get; }
    public ICommand SelectAllLayersCommand { get; }
    public ICommand ClearLayersCommand { get; }
    public ICommand ExitSceneModeCommand { get; }
    public ICommand CancelLoadingCommand { get; }
    public RelayCommand FocusSelectedInHierarchyCommand { get; }
    public RelayCommand InspectSelectedMeshCommand { get; }
    public RelayCommand InspectSelectedMaterialCommand { get; }
    public RelayCommand EditSelectedMaterialCommand { get; }
    public RelayCommand EditSelectedTransformCommand { get; }
    public RelayCommand ExportSelectedItemCommand { get; }
    public RelayCommand InspectSelectedDumpCommand { get; }
    public RelayCommand InspectSelectedReferencesCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }

    public Scene3DPreviewSnapshot? CurrentSnapshot => _currentSnapshot;
    internal string? ActiveSourcePath { get; private set; }
    internal event Action<string?>? ActiveSourceChanged;

    public bool IsSceneModeActive
    {
        get => _isSceneModeActive;
        set
        {
            if (SetProperty(ref _isSceneModeActive, value))
            {
                OnPropertyChanged(nameof(CameraRendererOverrideText));
                ActiveSourceChanged?.Invoke(value ? ActiveSourcePath : null);
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        set => SetProperty(ref _isLoading, value);
    }

    public string LoadingTitle
    {
        get => _loadingTitle;
        private set => SetProperty(ref _loadingTitle, value);
    }

    public string LoadingStatusText
    {
        get => _loadingStatusText;
        private set => SetProperty(ref _loadingStatusText, value);
    }

    public double LoadingProgressPercent
    {
        get => _loadingProgressPercent;
        private set => SetProperty(ref _loadingProgressPercent, value);
    }

    public bool IsLoadingIndeterminate
    {
        get => _isLoadingIndeterminate;
        private set => SetProperty(ref _isLoadingIndeterminate, value);
    }

    public void BeginLoading(string title, string initialStatus)
    {
        LoadingTitle = string.IsNullOrWhiteSpace(title) ? "Loading 3D Scene..." : title;
        LoadingStatusText = string.IsNullOrWhiteSpace(initialStatus) ? "Preparing scene..." : initialStatus;
        LoadingProgressPercent = 0;
        IsLoadingIndeterminate = true;
        IsLoading = true;
    }

    public void UpdateLoadingProgress(int percent, string status)
    {
        if (!string.IsNullOrWhiteSpace(status))
        {
            LoadingStatusText = status;
        }
        if (percent > 0)
        {
            IsLoadingIndeterminate = false;
            LoadingProgressPercent = Math.Clamp(percent, 0, 100);
        }
        else
        {
            IsLoadingIndeterminate = true;
            LoadingProgressPercent = 0;
        }
    }

    public void EndLoading()
    {
        IsLoading = false;
        LoadingStatusText = string.Empty;
        LoadingProgressPercent = 0;
        IsLoadingIndeterminate = true;
    }

    public string SceneTitle
    {
        get => _sceneTitle;
        private set => SetProperty(ref _sceneTitle, value);
    }

    public bool IsFreeCameraEnabled
    {
        get => _isFreeCameraEnabled;
        set
        {
            if (SetProperty(ref _isFreeCameraEnabled, value))
            {
                OnPropertyChanged(nameof(CameraModeBadgeText));
                FiltersChanged?.Invoke();
            }
        }
    }

    public BulkObservableCollection<Scene3DCameraChoice> CameraChoices { get; } = new();
    public int SelectedViewModeIndex
    {
        get => _selectedViewModeIndex;
        set
        {
            if (value is < 0 or > 2 || !SetProperty(ref _selectedViewModeIndex, value)) return;
            NotifyViewChanged();
        }
    }

    // Auto keeps the scene camera's native projection and transform, including isometric cameras.
    internal bool UsesPlanarNavigation => SelectedViewModeIndex == 1 || (SelectedViewModeIndex == 0 &&
        IsStudioCamera && _currentSnapshot?.Environment?.DefaultRenderer == PlayerRenderPipelineSettings.Renderer2D);
    internal bool ForcePerspective => SelectedViewModeIndex == 2;
    internal bool Uses2DRenderer => (SelectedCamera.Camera?.Renderer is { Length: > 0 } renderer
        ? renderer : _currentSnapshot?.Environment?.DefaultRenderer) == PlayerRenderPipelineSettings.Renderer2D;
    public string CameraRendererOverrideText => IsSceneModeActive && SelectedCamera.Camera?.Renderer is { Length: > 0 } name &&
        name != _currentSnapshot?.Environment?.DefaultRenderer ? $"  • Camera renderer: {name}" : string.Empty;
    public bool CanUseFreeCamera => (IsStudioCamera || ForcePerspective) && !UsesPlanarNavigation;
    public bool CanUseWalkMode => CanUseFreeCamera;

    public bool IsWalkModeEnabled
    {
        get => _isWalkModeEnabled;
        set
        {
            bool effective = value && CanUseWalkMode;
            if (SetProperty(ref _isWalkModeEnabled, effective))
            {
                // Default Vis Col ON upon entering Walk Mode so visual meshes act as responsive walkable colliders immediately;
                // exiting Walk Mode turns it off to release proximity bubble memory cleanly.
                if (effective && !_useVisualMeshColliders)
                {
                    _useVisualMeshColliders = true;
                    OnPropertyChanged(nameof(UseVisualMeshColliders));
                }
                else if (!effective && _useVisualMeshColliders)
                {
                    _useVisualMeshColliders = false;
                    OnPropertyChanged(nameof(UseVisualMeshColliders));
                }

                OnPropertyChanged(nameof(CameraModeBadgeText));
                OnPropertyChanged(nameof(WalkPerspectiveLabel));
                ToggleWalkPerspectiveCommand.NotifyCanExecuteChanged();
                BrowseCustomWalkAvatarCommand.NotifyCanExecuteChanged();
                TeleportWalkToSelectedCommand.NotifyCanExecuteChanged();
                FiltersChanged?.Invoke();
                WalkModeChanged?.Invoke(effective);
            }
        }
    }

    public bool IsThirdPersonWalkCamera
    {
        get => _isThirdPersonWalkCamera;
        set
        {
            if (SetProperty(ref _isThirdPersonWalkCamera, value))
            {
                OnPropertyChanged(nameof(WalkPerspectiveLabel));
                OnPropertyChanged(nameof(CameraModeBadgeText));
                WalkSettingsChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public string WalkPerspectiveLabel => _isThirdPersonWalkCamera ? "3rd Person" : "1st Person";

    public double WalkCapsuleHeight
    {
        get => _walkCapsuleHeight;
        set
        {
            double clamped = Math.Clamp(double.IsFinite(value) ? value : 1.75, 0.6, 5.0);
            if (SetProperty(ref _walkCapsuleHeight, clamped))
            {
                WalkSettingsChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public double WalkCapsuleRadius
    {
        get => _walkCapsuleRadius;
        set
        {
            double clamped = Math.Clamp(double.IsFinite(value) ? value : 0.35, 0.12, 1.5);
            if (SetProperty(ref _walkCapsuleRadius, clamped))
            {
                WalkSettingsChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public double WalkMoveSpeed
    {
        get => _walkMoveSpeed;
        set
        {
            double clamped = Math.Clamp(double.IsFinite(value) ? value : 4.5, 0.5, 40.0);
            if (SetProperty(ref _walkMoveSpeed, clamped))
            {
                OnPropertyChanged(nameof(WalkSpeedText));
                OnPropertyChanged(nameof(WalkSpeedToolTip));
                WalkSettingsChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public string WalkSpeedText => string.Create(CultureInfo.InvariantCulture, $"Walk: {_walkMoveSpeed:F1}");

    public string WalkSpeedToolTip => string.Create(
        CultureInfo.InvariantCulture,
        $"Walk speed: {_walkMoveSpeed:F1} m/s · Run (Shift): {_walkMoveSpeed * 2.0:F1} m/s");

    public int SelectedWalkAvatarShaderModeIndex
    {
        get => _selectedWalkAvatarShaderModeIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, WalkAvatarShaderModeOptions.Count - 1);
            if (SetProperty(ref _selectedWalkAvatarShaderModeIndex, clamped))
            {
                OnPropertyChanged(nameof(WalkAvatarShaderMode));
                OnPropertyChanged(nameof(IsWalkAvatarToonMode));
                WalkSettingsChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public WalkCharacterShadingMode WalkAvatarShaderMode
    {
        get => (WalkCharacterShadingMode)_selectedWalkAvatarShaderModeIndex;
        set => SelectedWalkAvatarShaderModeIndex = (int)value;
    }

    public bool IsWalkAvatarToonMode => WalkAvatarShaderMode == WalkCharacterShadingMode.Toon;

    public int SelectedWalkAvatarOutlinePresetIndex
    {
        get => _selectedWalkAvatarOutlinePresetIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, WalkAvatarOutlinePresetWidths.Length - 1);
            double presetWidth = WalkAvatarOutlinePresetWidths[clamped];
            bool idxChanged = SetProperty(ref _selectedWalkAvatarOutlinePresetIndex, clamped);
            bool widthChanged = Math.Abs(_walkAvatarOutlineWidth - presetWidth) > 1e-6;
            if (widthChanged)
            {
                _walkAvatarOutlineWidth = presetWidth;
                OnPropertyChanged(nameof(WalkAvatarOutlineWidth));
            }
            if (idxChanged || widthChanged)
            {
                WalkSettingsChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public double WalkAvatarOutlineWidth
    {
        get => _walkAvatarOutlineWidth;
        set
        {
            double clamped = Math.Clamp(double.IsFinite(value) ? value : 0.0033, 0.0, 0.008);
            if (SetProperty(ref _walkAvatarOutlineWidth, clamped))
            {
                int nearestPreset = FindNearestWalkOutlinePresetIndex(clamped);
                if (nearestPreset != _selectedWalkAvatarOutlinePresetIndex)
                {
                    _selectedWalkAvatarOutlinePresetIndex = nearestPreset;
                    OnPropertyChanged(nameof(SelectedWalkAvatarOutlinePresetIndex));
                }
                WalkSettingsChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    private static int FindNearestWalkOutlinePresetIndex(double width)
    {
        int bestIndex = 0;
        double bestDelta = double.MaxValue;
        for (int i = 0; i < WalkAvatarOutlinePresetWidths.Length; i++)
        {
            double delta = Math.Abs(WalkAvatarOutlinePresetWidths[i] - width);
            if (delta < bestDelta)
            {
                bestDelta = delta;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    public double WalkStepOffset
    {
        get => _walkStepOffset;
        set
        {
            double clamped = Math.Clamp(double.IsFinite(value) ? value : 0.42, 0.0, 1.2);
            if (SetProperty(ref _walkStepOffset, clamped))
            {
                WalkSettingsChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public bool WalkUseVisualMeshFallback
    {
        get => _walkUseVisualMeshFallback;
        set
        {
            if (SetProperty(ref _walkUseVisualMeshFallback, value))
            {
                WalkSettingsChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public bool UseVisualMeshColliders
    {
        get => _useVisualMeshColliders;
        set
        {
            if (SetProperty(ref _useVisualMeshColliders, value))
            {
                WalkSettingsChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public int SelectedWalkAvatarModeIndex
    {
        get => _selectedWalkAvatarModeIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, WalkAvatarModeOptions.Count - 1);
            if (SetProperty(ref _selectedWalkAvatarModeIndex, clamped))
            {
                if (clamped != (int)Scene3DWalkAvatarMode.CustomGlb && !string.IsNullOrEmpty(_customWalkAvatarError))
                {
                    _customWalkAvatarError = string.Empty;
                    OnPropertyChanged(nameof(CustomWalkAvatarError));
                }

                OnPropertyChanged(nameof(WalkAvatarMode));
                OnPropertyChanged(nameof(WalkAvatarToolTip));
                WalkAvatarChanged?.Invoke();
                WalkSettingsChanged?.Invoke();
                FiltersChanged?.Invoke();

                if (clamped == (int)Scene3DWalkAvatarMode.CustomGlb
                    && !_suppressBrowseOnCustomModeSelect
                    && string.IsNullOrWhiteSpace(_customWalkAvatarPath))
                {
                    BrowseCustomWalkAvatarRequested?.Invoke();
                }
            }
        }
    }

    public Scene3DWalkAvatarMode WalkAvatarMode
    {
        get => (Scene3DWalkAvatarMode)_selectedWalkAvatarModeIndex;
        set => SelectedWalkAvatarModeIndex = (int)value;
    }

    public string? CustomWalkAvatarPath => _customWalkAvatarPath;
    public string CustomWalkAvatarError => _customWalkAvatarError;

    public string WalkAvatarToolTip => WalkAvatarMode switch
    {
        Scene3DWalkAvatarMode.Capsule => "Procedural capsule avatar (0 bytes character memory retained)",
        Scene3DWalkAvatarMode.CustomGlb when !string.IsNullOrEmpty(_customWalkAvatarError) =>
            $"Custom .glb error: {_customWalkAvatarError}",
        Scene3DWalkAvatarMode.CustomGlb when !string.IsNullOrWhiteSpace(_customWalkAvatarPath) =>
            $"Custom .glb avatar: {System.IO.Path.GetFileName(_customWalkAvatarPath)}",
        Scene3DWalkAvatarMode.CustomGlb => "Select a custom .glb 3rd-person avatar via '...'",
        _ => "Built-in animated 3rd-person character avatar with Foot IK"
    };

    public void ApplyCustomWalkAvatarPath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        _customWalkAvatarPath = filePath;
        _customWalkAvatarError = string.Empty;
        OnPropertyChanged(nameof(CustomWalkAvatarPath));
        OnPropertyChanged(nameof(CustomWalkAvatarError));

        bool prevSuppress = _suppressBrowseOnCustomModeSelect;
        _suppressBrowseOnCustomModeSelect = true;
        try
        {
            if (_selectedWalkAvatarModeIndex != (int)Scene3DWalkAvatarMode.CustomGlb)
            {
                SetProperty(ref _selectedWalkAvatarModeIndex, (int)Scene3DWalkAvatarMode.CustomGlb, nameof(SelectedWalkAvatarModeIndex));
                OnPropertyChanged(nameof(WalkAvatarMode));
            }
        }
        finally
        {
            _suppressBrowseOnCustomModeSelect = prevSuppress;
        }

        OnPropertyChanged(nameof(WalkAvatarToolTip));
        WalkAvatarChanged?.Invoke();
        WalkSettingsChanged?.Invoke();
        FiltersChanged?.Invoke();
    }

    public void ResetCustomWalkAvatarSelectionIfEmpty()
    {
        if (_selectedWalkAvatarModeIndex == (int)Scene3DWalkAvatarMode.CustomGlb
            && string.IsNullOrWhiteSpace(_customWalkAvatarPath))
        {
            SelectedWalkAvatarModeIndex = (int)Scene3DWalkAvatarMode.Character;
        }
    }

    public void ReportCustomWalkAvatarLoadFailed(string? reason)
    {
        string clean = string.IsNullOrWhiteSpace(reason) ? "Unsupported or invalid .glb file" : reason.Trim();
        _customWalkAvatarError = clean;
        OnPropertyChanged(nameof(CustomWalkAvatarError));
        OnPropertyChanged(nameof(WalkAvatarToolTip));
        if (_isWalkModeEnabled)
        {
            UpdateWalkStatus($"Custom avatar failed ({clean})");
        }
    }

    internal uint VisibleLayerMask => _visibleLayerMask;
    internal bool HasAllLayersHidden => _hasAllLayersHidden;

    private void RefreshVisibleLayerMask()
    {
        if (LayerFilters.Count == 0)
        {
            _visibleLayerMask = uint.MaxValue;
            _hasAllLayersHidden = false;
            return;
        }

        uint mask = 0u;
        bool anyVisible = false;
        for (int i = 0; i < LayerFilters.Count; i++)
        {
            var layer = LayerFilters[i];
            if (layer.IsVisible)
            {
                mask |= 1u << (layer.Layer & 31);
                anyVisible = true;
            }
        }

        _visibleLayerMask = mask;
        _hasAllLayersHidden = !anyVisible;
    }

    public string WalkStatusText
    {
        get => _walkStatusText;
        private set
        {
            if (SetProperty(ref _walkStatusText, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasWalkStatusText));
            }
        }
    }

    public bool HasWalkStatusText => _isWalkModeEnabled && !string.IsNullOrEmpty(_walkStatusText);

    public void UpdateWalkStatus(string text)
    {
        WalkStatusText = text ?? string.Empty;
        OnPropertyChanged(nameof(HasWalkStatusText));
    }

    public bool ShowColliderOverlay
    {
        get => _showColliders;
        set => ShowColliders = value;
    }

    public bool ShowVolumeOverlay
    {
        get => _showVolumeOverlay;
        set
        {
            if (SetProperty(ref _showVolumeOverlay, value))
            {
                OnPropertyChanged(nameof(ActiveSpatialOverlayFlags));
                OnPropertyChanged(nameof(HasActiveSpatialOverlays));
                SpatialOverlaysChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public bool ShowCameraOverlay
    {
        get => _showCameraOverlay;
        set
        {
            if (SetProperty(ref _showCameraOverlay, value))
            {
                OnPropertyChanged(nameof(ActiveSpatialOverlayFlags));
                OnPropertyChanged(nameof(HasActiveSpatialOverlays));
                SpatialOverlaysChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public bool ShowLightOverlay
    {
        get => _showLightOverlay;
        set
        {
            if (SetProperty(ref _showLightOverlay, value))
            {
                OnPropertyChanged(nameof(ActiveSpatialOverlayFlags));
                OnPropertyChanged(nameof(HasActiveSpatialOverlays));
                SpatialOverlaysChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public Scene3DSpatialOverlayFlags ActiveSpatialOverlayFlags
    {
        get
        {
            var flags = Scene3DSpatialOverlayFlags.None;
            if (_showColliders) flags |= Scene3DSpatialOverlayFlags.Colliders;
            if (_showVolumeOverlay) flags |= Scene3DSpatialOverlayFlags.Volumes;
            if (_showCameraOverlay) flags |= Scene3DSpatialOverlayFlags.Cameras;
            if (_showLightOverlay) flags |= Scene3DSpatialOverlayFlags.Lights;
            return flags;
        }
    }

    public bool HasActiveSpatialOverlays => ActiveSpatialOverlayFlags != Scene3DSpatialOverlayFlags.None;

    public int SelectedMeshDebugModeIndex
    {
        get => _selectedMeshDebugModeIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, MeshDebugModeOptions.Count - 1);
            if (SetProperty(ref _selectedMeshDebugModeIndex, clamped))
            {
                OnPropertyChanged(nameof(MeshDebugMode));
                OnPropertyChanged(nameof(IsMeshDebugModeActive));
                OnPropertyChanged(nameof(MeshDebugLegendText));
                OnPropertyChanged(nameof(SelectedShadingModeIndex));
                OnPropertyChanged(nameof(ShadingModeLegendText));
                OnPropertyChanged(nameof(HasShadingModeLegendText));
                MeshDebugModeChanged?.Invoke(MeshDebugMode);
                FiltersChanged?.Invoke();
            }
        }
    }

    public Scene3DMeshDebugMode MeshDebugMode => (Scene3DMeshDebugMode)_selectedMeshDebugModeIndex;
    public bool IsMeshDebugModeActive => _selectedMeshDebugModeIndex != 0;

    public string MeshDebugLegendText => MeshDebugMode switch
    {
        Scene3DMeshDebugMode.Uvs => "UV0: Primary texture coordinates (red = U, green = V)",
        Scene3DMeshDebugMode.Tangents => "Tangents: World-space surface tangents",
        Scene3DMeshDebugMode.BoneWeights => "Bone Weights: Per-bone color blend on skinned meshes · Slate = unskinned",
        _ => string.Empty
    };

    public int SelectedDiagnosticBufferModeIndex
    {
        get => _selectedDiagnosticBufferModeIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, DiagnosticBufferModeOptions.Count - 1);
            if (SetProperty(ref _selectedDiagnosticBufferModeIndex, clamped))
            {
                OnPropertyChanged(nameof(DiagnosticBufferMode));
                OnPropertyChanged(nameof(IsDiagnosticBufferModeActive));
                OnPropertyChanged(nameof(DiagnosticBufferLegendText));
                OnPropertyChanged(nameof(SelectedShadingModeIndex));
                OnPropertyChanged(nameof(ShadingModeLegendText));
                OnPropertyChanged(nameof(HasShadingModeLegendText));
                DiagnosticBufferModeChanged?.Invoke(DiagnosticBufferMode);
                FiltersChanged?.Invoke();
            }
        }
    }

    public Scene3DDiagnosticBufferMode DiagnosticBufferMode => (Scene3DDiagnosticBufferMode)_selectedDiagnosticBufferModeIndex;
    public bool IsDiagnosticBufferModeActive => _selectedDiagnosticBufferModeIndex != 0;

    public int SelectedShadingModeIndex
    {
        get
        {
            if (_selectedDiagnosticBufferModeIndex > 0)
            {
                return 3 + _selectedDiagnosticBufferModeIndex;
            }
            if (_selectedMeshDebugModeIndex == (int)Scene3DMeshDebugMode.BoneWeights)
            {
                return 3;
            }
            if (_selectedMeshDebugModeIndex == (int)Scene3DMeshDebugMode.Uvs)
            {
                return 3 + (int)Scene3DDiagnosticBufferMode.Uv0;
            }
            if (_selectedMeshDebugModeIndex == (int)Scene3DMeshDebugMode.Tangents)
            {
                return 3 + (int)Scene3DDiagnosticBufferMode.Tangents;
            }
            return _selectedDisplayModeIndex switch
            {
                (int)Scene3DDisplayMode.Wireframe => 1,
                (int)Scene3DDisplayMode.ShadingHeatmap => 2,
                (int)Scene3DDisplayMode.AlbedoOnly => 3 + (int)Scene3DDiagnosticBufferMode.Albedo,
                (int)Scene3DDisplayMode.Normals => 3 + (int)Scene3DDiagnosticBufferMode.Normals,
                _ => 0
            };
        }
        set
        {
            int clamped = Math.Clamp(value, 0, ShadingModeOptions.Count - 1);
            int targetDisplay;
            int targetMeshDebug;
            int targetDiagnostic;
            if (clamped == 0)
            {
                targetDisplay = (int)Scene3DDisplayMode.LitPbr;
                targetMeshDebug = (int)Scene3DMeshDebugMode.None;
                targetDiagnostic = (int)Scene3DDiagnosticBufferMode.None;
            }
            else if (clamped == 1)
            {
                targetDisplay = (int)Scene3DDisplayMode.Wireframe;
                targetMeshDebug = (int)Scene3DMeshDebugMode.None;
                targetDiagnostic = (int)Scene3DDiagnosticBufferMode.None;
            }
            else if (clamped == 2)
            {
                targetDisplay = (int)Scene3DDisplayMode.ShadingHeatmap;
                targetMeshDebug = (int)Scene3DMeshDebugMode.None;
                targetDiagnostic = (int)Scene3DDiagnosticBufferMode.None;
            }
            else if (clamped == 3)
            {
                targetDisplay = (int)Scene3DDisplayMode.LitPbr;
                targetMeshDebug = (int)Scene3DMeshDebugMode.BoneWeights;
                targetDiagnostic = (int)Scene3DDiagnosticBufferMode.None;
            }
            else
            {
                targetDisplay = (int)Scene3DDisplayMode.LitPbr;
                targetMeshDebug = (int)Scene3DMeshDebugMode.None;
                targetDiagnostic = clamped - 3;
            }

            bool displayChanged = _selectedDisplayModeIndex != targetDisplay;
            bool meshDebugChanged = _selectedMeshDebugModeIndex != targetMeshDebug;
            bool diagnosticChanged = _selectedDiagnosticBufferModeIndex != targetDiagnostic;
            if (!displayChanged && !meshDebugChanged && !diagnosticChanged)
            {
                return;
            }

            _selectedDisplayModeIndex = targetDisplay;
            _selectedMeshDebugModeIndex = targetMeshDebug;
            _selectedDiagnosticBufferModeIndex = targetDiagnostic;

            if (displayChanged)
            {
                OnPropertyChanged(nameof(SelectedDisplayModeIndex));
                OnPropertyChanged(nameof(IsHeatmapModeActive));
            }
            if (meshDebugChanged)
            {
                OnPropertyChanged(nameof(SelectedMeshDebugModeIndex));
                OnPropertyChanged(nameof(MeshDebugMode));
                OnPropertyChanged(nameof(IsMeshDebugModeActive));
                OnPropertyChanged(nameof(MeshDebugLegendText));
            }
            if (diagnosticChanged)
            {
                OnPropertyChanged(nameof(SelectedDiagnosticBufferModeIndex));
                OnPropertyChanged(nameof(DiagnosticBufferMode));
                OnPropertyChanged(nameof(IsDiagnosticBufferModeActive));
                OnPropertyChanged(nameof(DiagnosticBufferLegendText));
            }

            OnPropertyChanged(nameof(SelectedShadingModeIndex));
            OnPropertyChanged(nameof(ShadingModeLegendText));
            OnPropertyChanged(nameof(HasShadingModeLegendText));

            if (meshDebugChanged)
            {
                MeshDebugModeChanged?.Invoke(MeshDebugMode);
            }
            if (diagnosticChanged)
            {
                DiagnosticBufferModeChanged?.Invoke(DiagnosticBufferMode);
            }
            FiltersChanged?.Invoke();
        }
    }

    public string ShadingModeLegendText =>
        IsDiagnosticBufferModeActive ? DiagnosticBufferLegendText
        : IsMeshDebugModeActive ? MeshDebugLegendText
        : IsHeatmapModeActive ? HeatmapLegendText
        : string.Empty;

    public bool HasShadingModeLegendText => !string.IsNullOrEmpty(ShadingModeLegendText);

    public string DiagnosticBufferLegendText => DiagnosticBufferMode switch
    {
        Scene3DDiagnosticBufferMode.Albedo => "Albedo: Diffuse surface albedo without lighting",
        Scene3DDiagnosticBufferMode.BaseColor => "Base Color: Unlit surface color before metallic weighting",
        Scene3DDiagnosticBufferMode.Normals => "Normals: World-space surface normals",
        Scene3DDiagnosticBufferMode.Tangents => "Tangents: World-space surface tangents",
        Scene3DDiagnosticBufferMode.Bitangents => "Bitangents: World-space surface bitangents",
        Scene3DDiagnosticBufferMode.Depth => "Depth: Hardware depth buffer (brighter = closer)",
        Scene3DDiagnosticBufferMode.LinearDepth => "Linear Depth: View-space distance normalized between near and far planes",
        Scene3DDiagnosticBufferMode.ObjectId => "Object ID: Distinct color per scene object",
        Scene3DDiagnosticBufferMode.MaterialId => "Material ID: Distinct color per material",
        Scene3DDiagnosticBufferMode.Uv0 => "UV0: Primary texture coordinates (red = U, green = V)",
        Scene3DDiagnosticBufferMode.Uv1 => "UV1: Secondary texture coordinates (red = U, green = V)",
        Scene3DDiagnosticBufferMode.Metallic => "Metallic: Surface metallic factor (black = non-metal, white = metal)",
        Scene3DDiagnosticBufferMode.Roughness => "Roughness: Surface roughness factor (black = smooth, white = rough)",
        Scene3DDiagnosticBufferMode.Smoothness => "Smoothness: Surface smoothness factor (black = rough, white = smooth)",
        Scene3DDiagnosticBufferMode.AmbientOcclusion => "Ambient Occlusion: Surface occlusion factor (white = unoccluded)",
        Scene3DDiagnosticBufferMode.Emission => "Emission: Self-illuminated surface color",
        Scene3DDiagnosticBufferMode.Alpha => "Alpha: Surface opacity (black = transparent, white = opaque)",
        Scene3DDiagnosticBufferMode.DirectLighting => "Direct Lighting: Contribution from direct lights and shadows",
        Scene3DDiagnosticBufferMode.IndirectLighting => "Indirect Lighting: Ambient, lightmap, and environment lighting",
        Scene3DDiagnosticBufferMode.ShadowMask => "Shadow Mask: Baked and real-time shadow attenuation",
        Scene3DDiagnosticBufferMode.Lightmaps => "Lightmaps: Baked irradiance map contribution",
        Scene3DDiagnosticBufferMode.ReflectionProbes => "Reflection Probes: Sampled environment reflection contribution",
        Scene3DDiagnosticBufferMode.MotionVectors => "Motion Vectors: Per-pixel movement between consecutive frames",
        Scene3DDiagnosticBufferMode.GBuffer => "GBuffer: 4-panel view (albedo, metallic/AO/smoothness, normals, emission/indirect)",
        Scene3DDiagnosticBufferMode.PrePostProcessing => "Pre-Post-Processing: Rendered scene before bloom, tone mapping, and effects",
        Scene3DDiagnosticBufferMode.PostPostProcessing => "Post-Processing: Final image after all post-processing effects",
        _ => string.Empty
    };

    private void ResetWalkAndOverlayState()
    {
        if (_isWalkModeEnabled)
        {
            _isWalkModeEnabled = false;
            OnPropertyChanged(nameof(IsWalkModeEnabled));
            OnPropertyChanged(nameof(CameraModeBadgeText));
            OnPropertyChanged(nameof(HasWalkStatusText));
            ToggleWalkPerspectiveCommand.NotifyCanExecuteChanged();
            BrowseCustomWalkAvatarCommand.NotifyCanExecuteChanged();
            TeleportWalkToSelectedCommand.NotifyCanExecuteChanged();
            WalkModeChanged?.Invoke(false);
        }
        if (_useVisualMeshColliders)
        {
            _useVisualMeshColliders = false;
            OnPropertyChanged(nameof(UseVisualMeshColliders));
        }
        if (!string.IsNullOrEmpty(_customWalkAvatarError))
        {
            _customWalkAvatarError = string.Empty;
            OnPropertyChanged(nameof(CustomWalkAvatarError));
            OnPropertyChanged(nameof(WalkAvatarToolTip));
        }
        WalkStatusText = string.Empty;

        bool hadOverlays = HasActiveSpatialOverlays;
        _showColliders = false;
        _showVolumeOverlay = false;
        _showCameraOverlay = false;
        _showLightOverlay = false;
        if (hadOverlays)
        {
            OnPropertyChanged(nameof(ShowColliders));
            OnPropertyChanged(nameof(ShowColliderOverlay));
            OnPropertyChanged(nameof(ShowVolumeOverlay));
            OnPropertyChanged(nameof(ShowCameraOverlay));
            OnPropertyChanged(nameof(ShowLightOverlay));
            OnPropertyChanged(nameof(ActiveSpatialOverlayFlags));
            OnPropertyChanged(nameof(HasActiveSpatialOverlays));
            SpatialOverlaysChanged?.Invoke();
        }

        bool viewModeReset = false;
        if (_selectedMeshDebugModeIndex != 0)
        {
            _selectedMeshDebugModeIndex = 0;
            OnPropertyChanged(nameof(SelectedMeshDebugModeIndex));
            OnPropertyChanged(nameof(MeshDebugMode));
            OnPropertyChanged(nameof(IsMeshDebugModeActive));
            OnPropertyChanged(nameof(MeshDebugLegendText));
            MeshDebugModeChanged?.Invoke(Scene3DMeshDebugMode.None);
            viewModeReset = true;
        }

        if (_selectedDiagnosticBufferModeIndex != 0)
        {
            _selectedDiagnosticBufferModeIndex = 0;
            OnPropertyChanged(nameof(SelectedDiagnosticBufferModeIndex));
            OnPropertyChanged(nameof(DiagnosticBufferMode));
            OnPropertyChanged(nameof(IsDiagnosticBufferModeActive));
            OnPropertyChanged(nameof(DiagnosticBufferLegendText));
            DiagnosticBufferModeChanged?.Invoke(Scene3DDiagnosticBufferMode.None);
            viewModeReset = true;
        }

        if (viewModeReset)
        {
            OnPropertyChanged(nameof(SelectedShadingModeIndex));
            OnPropertyChanged(nameof(ShadingModeLegendText));
            OnPropertyChanged(nameof(HasShadingModeLegendText));
        }
    }

    public Scene3DCameraChoice SelectedCamera
    {
        get => _selectedCamera;
        set
        {
            if (value == null || !SetProperty(ref _selectedCamera, value)) return;
            OnPropertyChanged(nameof(IsStudioCamera));
            RefreshEffects();
            NotifyViewChanged();
        }
    }

    private void NotifyViewChanged(bool raiseCameraChanged = true)
    {
        if (!CanUseWalkMode && _isWalkModeEnabled)
        {
            _isWalkModeEnabled = false;
            OnPropertyChanged(nameof(IsWalkModeEnabled));
            OnPropertyChanged(nameof(HasWalkStatusText));
            ToggleWalkPerspectiveCommand.NotifyCanExecuteChanged();
            BrowseCustomWalkAvatarCommand.NotifyCanExecuteChanged();
            TeleportWalkToSelectedCommand.NotifyCanExecuteChanged();
            WalkModeChanged?.Invoke(false);
        }
        OnPropertyChanged(nameof(CanUseFreeCamera));
        OnPropertyChanged(nameof(CanUseWalkMode));
        ToggleWalkModeCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CameraRendererOverrideText));
        OnPropertyChanged(nameof(CameraModeBadgeText));
        if (raiseCameraChanged)
        {
            CameraChanged?.Invoke();
        }
    }

    public bool IsStudioCamera => SelectedCamera.Camera == null;
    public string CameraModeBadgeText => UsesPlanarNavigation ? "2D · Pan / Zoom" :
        _isWalkModeEnabled
            ? (_isThirdPersonWalkCamera ? "Walk 3rd-Person (WASD+Space+V)" : "Walk 1st-Person (WASD+Space+V)")
            : (SelectedCamera.Camera?.Name ?? (_isFreeCameraEnabled ? "Free Cam (WASD+QE)" : "Orbit Cam"));

    public bool EnableFrustumCulling
    {
        get => _enableFrustumCulling;
        set
        {
            if (SetProperty(ref _enableFrustumCulling, value))
            {
                FiltersChanged?.Invoke();
            }
        }
    }

    public bool EnableOcclusionCulling
    {
        get => _enableOcclusionCulling;
        set
        {
            if (SetProperty(ref _enableOcclusionCulling, value))
            {
                FiltersChanged?.Invoke();
            }
        }
    }

    public bool EnableLodGroups
    {
        get => _enableLodGroups;
        set
        {
            if (SetProperty(ref _enableLodGroups, value))
            {
                OnPropertyChanged(nameof(StatsSummaryText));
                FiltersChanged?.Invoke();
            }
        }
    }

    public bool ShowRenderers
    {
        get => _showRenderers;
        set
        {
            if (SetProperty(ref _showRenderers, value))
            {
                FiltersChanged?.Invoke();
            }
        }
    }

    public bool ShowColliders
    {
        get => _showColliders;
        set
        {
            if (SetProperty(ref _showColliders, value))
            {
                OnPropertyChanged(nameof(ShowColliderOverlay));
                OnPropertyChanged(nameof(ActiveSpatialOverlayFlags));
                OnPropertyChanged(nameof(HasActiveSpatialOverlays));
                SpatialOverlaysChanged?.Invoke();
                FiltersChanged?.Invoke();
            }
        }
    }

    public bool ShowTriggers
    {
        get => _showTriggers;
        set
        {
            if (SetProperty(ref _showTriggers, value))
            {
                FiltersChanged?.Invoke();
            }
        }
    }

    public bool ShowInactiveObjects
    {
        get => _showInactiveObjects;
        set
        {
            _showInactiveAutoEnabled = false;
            if (SetProperty(ref _showInactiveObjects, value))
            {
                FiltersChanged?.Invoke();
            }
        }
    }

    public double CameraMoveSpeed
    {
        get => _cameraMoveSpeed;
        set
        {
            var clamped = Math.Clamp(value, 0.5, 200.0);
            if (SetProperty(ref _cameraMoveSpeed, clamped))
            {
                OnPropertyChanged(nameof(CameraSpeedText));
                FiltersChanged?.Invoke();
            }
        }
    }

    public string CameraSpeedText => string.Create(CultureInfo.InvariantCulture, $"Speed: {_cameraMoveSpeed:F1}");

    public int TotalItemCount
    {
        get => _totalItemCount;
        private set
        {
            if (SetProperty(ref _totalItemCount, value))
                OnPropertyChanged(nameof(StatsSummaryText));
        }
    }

    public int VisibleItemCount
    {
        get => _visibleItemCount;
        private set
        {
            if (SetProperty(ref _visibleItemCount, value))
                OnPropertyChanged(nameof(StatsSummaryText));
        }
    }

    public int CulledByFrustumCount
    {
        get => _culledByFrustumCount;
        private set
        {
            if (SetProperty(ref _culledByFrustumCount, value))
                OnPropertyChanged(nameof(StatsSummaryText));
        }
    }

    public int CulledByOcclusionCount
    {
        get => _culledByOcclusionCount;
        private set
        {
            if (SetProperty(ref _culledByOcclusionCount, value))
                OnPropertyChanged(nameof(StatsSummaryText));
        }
    }

    public int CulledByFilterCount
    {
        get => _culledByFilterCount;
        private set
        {
            if (SetProperty(ref _culledByFilterCount, value))
                OnPropertyChanged(nameof(StatsSummaryText));
        }
    }

    public int CulledByLodCount
    {
        get => _culledByLodCount;
        private set
        {
            if (SetProperty(ref _culledByLodCount, value))
                OnPropertyChanged(nameof(StatsSummaryText));
        }
    }

    public bool IsGpuOcclusionActive
    {
        get => _isGpuOcclusionActive;
        private set
        {
            if (SetProperty(ref _isGpuOcclusionActive, value))
                OnPropertyChanged(nameof(StatsSummaryText));
        }
    }

    public string StatsSummaryText
    {
        get
        {
            string occludedText = _isGpuOcclusionActive && _culledByOcclusionCount == 0
                ? "GPU"
                : _culledByOcclusionCount.ToString(CultureInfo.InvariantCulture);
            if (_culledByLodCount > 0)
            {
                string lodLabel = _enableLodGroups ? "LOD" : "LOD1+";
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"Visible: {_visibleItemCount}/{_totalItemCount} | Frustum: {_culledByFrustumCount} | Occluded: {occludedText} | Filtered: {_culledByFilterCount} | {lodLabel}: {_culledByLodCount}");
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"Visible: {_visibleItemCount}/{_totalItemCount} | Frustum: {_culledByFrustumCount} | Occluded: {occludedText} | Filtered: {_culledByFilterCount}");
        }
    }

    public string CameraPositionText
    {
        get => _cameraPositionText;
        private set => SetProperty(ref _cameraPositionText, value);
    }

    public string ShadingSummaryText
    {
        get => _shadingSummaryText;
        private set
        {
            if (SetProperty(ref _shadingSummaryText, value))
            {
                OnPropertyChanged(nameof(HasShadingSummary));
            }
        }
    }

    public bool HasShadingSummary => !string.IsNullOrEmpty(_shadingSummaryText);

    public int SelectedDisplayModeIndex
    {
        get => _selectedDisplayModeIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, DisplayModeOptions.Count - 1);
            if (SetProperty(ref _selectedDisplayModeIndex, clamped))
            {
                OnPropertyChanged(nameof(IsHeatmapModeActive));
                OnPropertyChanged(nameof(SelectedShadingModeIndex));
                OnPropertyChanged(nameof(ShadingModeLegendText));
                OnPropertyChanged(nameof(HasShadingModeLegendText));
                FiltersChanged?.Invoke();
            }
        }
    }

    public bool IsHeatmapModeActive => _selectedDisplayModeIndex == 4;

    public string HeatmapLegendText => "Heatmap: Green=PBR · Cyan=Toon · Amber=Unlit · Magenta=Fallback";

    public bool UseSceneLights
    {
        get => _useSceneLights;
        set
        {
            if (SetProperty(ref _useSceneLights, value))
            {
                FiltersChanged?.Invoke();
            }
        }
    }

    public string LightingSummaryText
    {
        get => _lightingSummaryText;
        private set => SetProperty(ref _lightingSummaryText, value);
    }

    public void UpdateLightingSummary(string summaryText)
    {
        LightingSummaryText = string.IsNullOrWhiteSpace(summaryText) ? "Lighting: Studio" : summaryText.Trim();
    }

    private bool _selectedItemHasResolvedMaterialFallback;

    public Scene3DRenderItem? SelectedItem
    {
        get => _selectedItem;
        private set
        {
            if (SetProperty(ref _selectedItem, value))
            {
                _selectedItemHasResolvedMaterialFallback = false;
                OnPropertyChanged(nameof(HasSelectedItem));
                OnPropertyChanged(nameof(CanFocusSelectedInHierarchy));
                OnPropertyChanged(nameof(CanInspectSelectedMesh));
                OnPropertyChanged(nameof(CanInspectSelectedMaterial));
                OnPropertyChanged(nameof(CanEditSelectedTransform));
                OnPropertyChanged(nameof(CanExportSelectedItem));
                OnPropertyChanged(nameof(CanEditSelectedTexture));
                SetScriptChoices(Array.Empty<Scene3DScriptChoice>());
                EditSelectedMeshCommand.NotifyCanExecuteChanged();
                EditSelectedTextureCommand.NotifyCanExecuteChanged();
                EditSelectedScriptCommand.NotifyCanExecuteChanged();
                AnimateSelectedCommand.NotifyCanExecuteChanged();
                FocusSelectedInHierarchyCommand.NotifyCanExecuteChanged();
                InspectSelectedMeshCommand.NotifyCanExecuteChanged();
                InspectSelectedMaterialCommand.NotifyCanExecuteChanged();
                EditSelectedMaterialCommand.NotifyCanExecuteChanged();
                EditSelectedTransformCommand.NotifyCanExecuteChanged();
                ExportSelectedItemCommand.NotifyCanExecuteChanged();
                InspectSelectedDumpCommand.NotifyCanExecuteChanged();
                InspectSelectedReferencesCommand.NotifyCanExecuteChanged();
                ClearSelectionCommand.NotifyCanExecuteChanged();
                TeleportWalkToSelectedCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasSelectedItem => _selectedItem != null;

    public string SelectedItemName
    {
        get => _selectedItemName;
        private set => SetProperty(ref _selectedItemName, value);
    }

    public string SelectedItemHierarchyPath
    {
        get => _selectedItemHierarchyPath;
        private set => SetProperty(ref _selectedItemHierarchyPath, value);
    }

    public string SelectedItemMaterialSummary
    {
        get => _selectedItemMaterialSummary;
        private set => SetProperty(ref _selectedItemMaterialSummary, value);
    }

    public string SelectedItemShadingModeBadge
    {
        get => _selectedItemShadingModeBadge;
        private set => SetProperty(ref _selectedItemShadingModeBadge, value);
    }

    public string SelectedItemFeaturesText
    {
        get => _selectedItemFeaturesText;
        private set
        {
            if (SetProperty(ref _selectedItemFeaturesText, value))
            {
                OnPropertyChanged(nameof(HasSelectedItemFeatures));
            }
        }
    }

    public bool HasSelectedItemFeatures => !string.IsNullOrEmpty(_selectedItemFeaturesText);

    public bool CanFocusSelectedInHierarchy =>
        _selectedItem != null && (_selectedItem.GameObjectPathId != 0 || !string.IsNullOrWhiteSpace(_selectedItem.HierarchyPath));

    public bool CanInspectSelectedMesh =>
        _selectedItem != null && !_selectedItem.IsCollider && (_selectedItem.MeshPathId != 0 || !string.IsNullOrWhiteSpace(_selectedItem.MeshSourceFileName));

    public bool CanInspectSelectedMaterial =>
        _selectedItem != null
        && !_selectedItem.IsCollider
        && (_selectedItem.MaterialPathId != 0
            || !string.IsNullOrWhiteSpace(_selectedItem.MaterialName)
            || _selectedItemHasResolvedMaterialFallback);

    public bool CanEditSelectedTransform =>
        _selectedItem != null && _selectedItem.GameObjectPathId != 0;

    public bool CanExportSelectedItem =>
        _selectedItem != null
        && !_selectedItem.IsCollider
        && (_selectedItem.GameObjectPathId != 0 || _selectedItem.MeshPathId != 0);

    public void UpdateSelectedItemResolvedMaterial(Scene3DRenderItem targetItem, string? materialName, string? shaderName = null)
    {
        if (targetItem == null || !ReferenceEquals(_selectedItem, targetItem) || targetItem.IsCollider)
        {
            return;
        }

        bool hasResolved = !string.IsNullOrWhiteSpace(materialName) || !string.IsNullOrWhiteSpace(shaderName);
        if (hasResolved && !_selectedItemHasResolvedMaterialFallback)
        {
            _selectedItemHasResolvedMaterialFallback = true;
            OnPropertyChanged(nameof(CanInspectSelectedMaterial));
            InspectSelectedMaterialCommand.NotifyCanExecuteChanged();
            EditSelectedMaterialCommand.NotifyCanExecuteChanged();
        }

        if (!string.IsNullOrWhiteSpace(materialName) && !string.IsNullOrWhiteSpace(shaderName))
        {
            SelectedItemMaterialSummary = $"{materialName} ({shaderName})";
        }
        else if (!string.IsNullOrWhiteSpace(materialName))
        {
            SelectedItemMaterialSummary = materialName;
        }
        else if (!string.IsNullOrWhiteSpace(shaderName))
        {
            SelectedItemMaterialSummary = shaderName;
        }
        else
        {
            SelectedItemMaterialSummary = "Unassigned Material";
        }
    }

    public void SelectPickedItem(Scene3DPickHit? hit)
        => SelectItem(hit?.Item);

    public void SelectItem(Scene3DRenderItem? item)
    {
        if (item == null)
        {
            ClearSelectionCore(raiseClearedEvent: false);
            return;
        }

        SelectedItem = item;
        SelectedItemName = string.IsNullOrWhiteSpace(item.Name) ? "Unnamed Object" : item.Name;
        SelectedItemHierarchyPath = string.IsNullOrWhiteSpace(item.HierarchyPath) ? SelectedItemName : item.HierarchyPath;

        if (item.IsCollider)
        {
            SelectedItemMaterialSummary = item.IsTrigger
                ? $"Trigger Collider ({item.ColliderKind?.ToString() ?? "Shape"})"
                : $"Collider ({item.ColliderKind?.ToString() ?? "Shape"})";
        }
        else if (!string.IsNullOrWhiteSpace(item.MaterialName) && !string.IsNullOrWhiteSpace(item.ShaderName))
        {
            SelectedItemMaterialSummary = $"{item.MaterialName} ({item.ShaderName})";
        }
        else if (!string.IsNullOrWhiteSpace(item.MaterialName))
        {
            SelectedItemMaterialSummary = item.MaterialName;
        }
        else if (!string.IsNullOrWhiteSpace(item.ShaderName))
        {
            SelectedItemMaterialSummary = item.ShaderName;
        }
        else
        {
            SelectedItemMaterialSummary = "Unassigned Material";
        }

        SelectedItemShadingModeBadge = FormatShadingModeBadge(item.ShadingMode);
        SelectedItemFeaturesText = BuildItemFeaturesText(item);
    }

    public static string FormatShadingModeBadge(Scene3DShadingMode mode) => mode switch
    {
        Scene3DShadingMode.PbrApproximation => "PBR Approximation",
        Scene3DShadingMode.ToonApproximation => "Toon Approximation",
        Scene3DShadingMode.Unlit => "Unlit",
        Scene3DShadingMode.BasicFallback => "Basic Fallback",
        _ => "Basic Fallback"
    };

    private static string BuildItemFeaturesText(Scene3DRenderItem item)
    {
        var tags = new List<string>(6);
        if (item.NormalTextureIndex >= 0) tags.Add("NormalMap");
        if (item.MaskTextureIndex >= 0)
        {
            tags.Add(item.MaskPackingKind switch
            {
                2 => "MaskMap (HDRP)",
                3 => "MaskMap (glTF)",
                4 => "OcclusionMap",
                _ => "MaskMap"
            });
        }
        if (item.EmissionTextureIndex >= 0 || item.EmissionColor.LengthSquared() > 1e-4f)
        {
            tags.Add(item.EmissionTextureIndex >= 0 ? "EmissionMap" : "Emission");
        }
        if (item.IsDoubleSided) tags.Add("Double-Sided");
        if (item.AlphaMode == 1) tags.Add("Cutout");
        else if (item.AlphaMode == 2) tags.Add("Transparent");
        return tags.Count > 0 ? string.Join(" · ", tags) : string.Empty;
    }

    private static string BuildShadingSummaryText(Scene3DPreviewSnapshot snapshot)
    {
        if (snapshot.Environment is { } env)
        {
            string? pipelineText = FormatEnvironmentPipelineBadge(env);
            if (!string.IsNullOrEmpty(pipelineText))
            {
                return pipelineText;
            }
        }
        var parts = new List<string>(4);
        if (snapshot.PbrItemCount > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{snapshot.PbrItemCount:N0} PBR"));
        if (snapshot.ToonItemCount > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{snapshot.ToonItemCount:N0} Toon"));
        if (snapshot.UnlitItemCount > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{snapshot.UnlitItemCount:N0} Unlit"));
        if (snapshot.FallbackItemCount > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{snapshot.FallbackItemCount:N0} Fallback"));
        return parts.Count > 0 ? $"Shading: {string.Join(" · ", parts)}" : string.Empty;
    }

    private static string? FormatEnvironmentPipelineBadge(Scene3DEnvironmentInfo env)
    {
        switch (env.PipelineDescriptor?.Family)
        {
            case RenderPipelineFamily.Hdrp:
                return "Pipeline: High Definition Render Pipeline";
            case RenderPipelineFamily.Lwrp:
                return "Pipeline: Lightweight Render Pipeline";
            case RenderPipelineFamily.Urp:
                return "Pipeline: Universal Render Pipeline";
            case RenderPipelineFamily.BuiltIn:
                return "Pipeline: Built-in";
            case RenderPipelineFamily.CustomSrp:
                return "Pipeline: Custom SRP";
        }

        string? activePipeline = env.ActiveRenderPipeline;
        string? volumeFamily = env.CameraVolumes?.PipelineFamilyName;
        string? label = !string.IsNullOrWhiteSpace(activePipeline)
            ? activePipeline.Trim()
            : (!string.IsNullOrWhiteSpace(volumeFamily)
                ? volumeFamily.Trim()
                : null);
        if (label != null)
        {
            if (label.Contains("High Definition", StringComparison.OrdinalIgnoreCase)
                || string.Equals(label, "HDRP", StringComparison.OrdinalIgnoreCase))
            {
                return "Pipeline: High Definition Render Pipeline";
            }
            if (label.Contains("Lightweight", StringComparison.OrdinalIgnoreCase)
                || string.Equals(label, "LWRP", StringComparison.OrdinalIgnoreCase))
            {
                return "Pipeline: Lightweight Render Pipeline";
            }
            if (label.Contains("Universal", StringComparison.OrdinalIgnoreCase)
                || string.Equals(label, "URP", StringComparison.OrdinalIgnoreCase))
            {
                return "Pipeline: Universal Render Pipeline";
            }
            if (string.Equals(label, "Built-in", StringComparison.OrdinalIgnoreCase)
                || string.Equals(label, "BuiltIn", StringComparison.OrdinalIgnoreCase))
            {
                return "Pipeline: Built-in";
            }
            if (label.Contains("Custom", StringComparison.OrdinalIgnoreCase))
            {
                return "Pipeline: Custom SRP";
            }
        }

        if (env.HdrpSettings.HasValue || env.HdrpVolumes != null)
        {
            return "Pipeline: High Definition Render Pipeline";
        }
        if (env.UsesUniversalPipeline)
        {
            return "Pipeline: Universal Render Pipeline";
        }
        return null;
    }

    private void ClearSelectionCore(bool raiseClearedEvent)
    {
        bool hadSelection = _selectedItem != null;
        SelectedItem = null;
        SelectedItemName = string.Empty;
        SelectedItemHierarchyPath = string.Empty;
        SelectedItemMaterialSummary = string.Empty;
        SelectedItemShadingModeBadge = string.Empty;
        SelectedItemFeaturesText = string.Empty;
        if (raiseClearedEvent && hadSelection)
        {
            SelectionCleared?.Invoke();
        }
    }

    public void LoadSnapshot(Scene3DPreviewSnapshot snapshot, string? projectRoot = null, bool raiseFiltersChanged = true) =>
        LoadSceneSnapshot(snapshot, projectRoot, null, raiseFiltersChanged);

    internal void LoadSceneSnapshot(Scene3DPreviewSnapshot snapshot, string? projectRoot, string? sourcePath, bool raiseFiltersChanged)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ActiveSourcePath = sourcePath;
        if (IsSceneModeActive) ActiveSourceChanged?.Invoke(sourcePath);
        projectRoot = UnityPlayerScope.GetDataDirectory(sourcePath) ?? projectRoot;
        ResetEffects();
        ClearSelectionCore(raiseClearedEvent: false);
        _currentSnapshot = snapshot;
        if (!string.Equals(_cameraProjectRoot, projectRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            _projectCameras.Clear();
        _cameraProjectRoot = projectRoot;
        var choices = new List<Scene3DCameraChoice> { Scene3DCameraChoice.Studio };
        var localIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var camera in snapshot.Environment?.Cameras ?? [])
        {
            string id = camera.Source.EffectiveUniqueId;
            string projection = camera.OrthographicSize.HasValue ? "Orthographic" : "Perspective";
            string renderer = camera.Renderer.Length > 0 ? $" · {camera.Renderer}" : string.Empty;
            string label = $"{camera.Name} · {projection}{renderer} ({camera.Source.SourceFileName} #{camera.Source.PathId})";
            if (!camera.IsActive) label += " [inactive]";
            if (camera.IsOverlay) label += " [overlay]";
            localIds.Add(id);
            choices.Add(new(label, camera, true));
            _projectCameras[id] = new($"{snapshot.SceneTitle} / {label}", camera, false);
        }
        foreach (var (id, choice) in _projectCameras)
            if (!localIds.Contains(id)) choices.Add(choice);
        CameraChoices.ReplaceAll(choices);
        // Keep scene loading in the navigable AssetStudio camera. A scene
        // camera is still available in the picker, but selecting it becomes
        // an explicit action instead of silently disabling free navigation.
        if (raiseFiltersChanged)
        {
            SelectedCamera = Scene3DCameraChoice.Studio;
            OnPropertyChanged(nameof(SelectedCamera));
            OnPropertyChanged(nameof(CanUseFreeCamera));
            OnPropertyChanged(nameof(CameraRendererOverrideText));
        }
        else
        {
            _selectedCamera = Scene3DCameraChoice.Studio;
            OnPropertyChanged(nameof(SelectedCamera));
            OnPropertyChanged(nameof(IsStudioCamera));
            NotifyViewChanged(raiseCameraChanged: false);
        }
        SceneTitle = snapshot.SceneTitle;
        ShadingSummaryText = BuildShadingSummaryText(snapshot);
        TotalItemCount = snapshot.Items.Count;
        VisibleItemCount = snapshot.Items.Count;
        CulledByFrustumCount = 0;
        CulledByOcclusionCount = 0;
        IsGpuOcclusionActive = false;
        CulledByFilterCount = 0;
        CulledByLodCount = 0;

        var layerItems = snapshot.Layers
            .Select(l => new SceneLayerFilterItem(l.Layer, l.Name, l.ItemCount, () =>
            {
                RefreshVisibleLayerMask();
                FiltersChanged?.Invoke();
            }))
            .ToList();
        LayerFilters.ReplaceAll(layerItems);
        OnPropertyChanged(nameof(HasLayerFilters));
        OnPropertyChanged(nameof(LayersToggleText));
        RefreshVisibleLayerMask();
        if (snapshot.Items.Count > 0 && snapshot.Items.All(static it => !it.IsActive))
        {
            if (!_showInactiveObjects)
            {
                _showInactiveAutoEnabled = true;
                SetProperty(ref _showInactiveObjects, true, nameof(ShowInactiveObjects));
            }
        }
        else if (_showInactiveAutoEnabled)
        {
            _showInactiveAutoEnabled = false;
            SetProperty(ref _showInactiveObjects, false, nameof(ShowInactiveObjects));
        }
        IsLoading = false;
        LoadingStatusText = string.Empty;
        IsSceneModeActive = true;
        ResetShaderViewForNewScene();
        if (raiseFiltersChanged)
        {
            FiltersChanged?.Invoke();
        }
    }

    public void ClearScene(bool clearProjectCameras = false)
    {
        ResetEffects();
        ResetWalkAndOverlayState();
        IsControlsOverlayExpanded = true;
        IsLayersExpanded = true;
        ClearSelectionCore(raiseClearedEvent: false);
        _currentSnapshot = null;
        bool hadActiveSource = ActiveSourcePath != null;
        ActiveSourcePath = null;
        if (hadActiveSource) ActiveSourceChanged?.Invoke(null);
        if (clearProjectCameras) _projectCameras.Clear();
        CameraChoices.Clear();
        if (!ReferenceEquals(_selectedCamera, Scene3DCameraChoice.Studio))
        {
            _selectedCamera = Scene3DCameraChoice.Studio;
            OnPropertyChanged(nameof(SelectedCamera));
            OnPropertyChanged(nameof(IsStudioCamera));
            NotifyViewChanged(raiseCameraChanged: false);
        }
        SceneTitle = string.Empty;
        ShadingSummaryText = string.Empty;
        LightingSummaryText = "Lighting: Studio";
        TotalItemCount = 0;
        VisibleItemCount = 0;
        CulledByFrustumCount = 0;
        CulledByOcclusionCount = 0;
        IsGpuOcclusionActive = false;
        CulledByFilterCount = 0;
        CulledByLodCount = 0;
        LayerFilters.Clear();
        OnPropertyChanged(nameof(HasLayerFilters));
        OnPropertyChanged(nameof(LayersToggleText));
        RefreshVisibleLayerMask();
        _showInactiveAutoEnabled = false;
        SetProperty(ref _showInactiveObjects, false, nameof(ShowInactiveObjects));
        IsLoading = false;
        LoadingTitle = string.Empty;
        LoadingStatusText = string.Empty;
        IsSceneModeActive = false;
        ResetShaderViewForNewScene();
    }

    public Scene3DFilterOptions CreateFilterOptions()
    {
        HashSet<int>? visibleLayers = null;
        uint cameraMask = SelectedCamera.Camera?.CullingMask ?? uint.MaxValue;
        if (LayerFilters.Count > 0)
        {
            visibleLayers = new HashSet<int>();
            foreach (var layer in LayerFilters)
            {
                if (layer.IsVisible && (cameraMask & (1u << layer.Layer)) != 0) visibleLayers.Add(layer.Layer);
            }
        }
        else if (cameraMask != uint.MaxValue)
        {
            visibleLayers = Enumerable.Range(0, 32).Where(layer => (cameraMask & (1u << layer)) != 0).ToHashSet();
        }

        return new Scene3DFilterOptions(
            ShowRenderers: ShowRenderers,
            ShowColliders: ShowColliders,
            ShowTriggers: ShowTriggers,
            ShowInactiveObjects: ShowInactiveObjects,
            EnableFrustumCulling: EnableFrustumCulling,
            VisibleLayers: visibleLayers,
            EnableOcclusionCulling: EnableOcclusionCulling,
            EnableLodGroups: EnableLodGroups);
    }

    public Scene3DVisibilityResult EvaluateCurrentScene(ViewFrustum? frustum)
    {
        if (_currentSnapshot == null)
        {
            UpdateTelemetry(0, 0, 0, 0);
            return new Scene3DVisibilityResult(Array.Empty<Scene3DRenderItem>(), 0, 0, 0);
        }

        var result = Scene3DSceneBuilder.EvaluateVisibility(_currentSnapshot.Items, CreateFilterOptions(), frustum);
        UpdateTelemetry(result.VisibleItems.Count, result.CulledByFrustumCount, result.CulledByFilterCount, result.CulledByOcclusionCount);
        return result;
    }

    public void UpdateTelemetry(int visibleCount, int culledByFrustum, int culledByFilter)
        => UpdateTelemetry(visibleCount, culledByFrustum, culledByFilter, 0, 0, isGpuOcclusionActive: false);

    public void UpdateTelemetry(int visibleCount, int culledByFrustum, int culledByFilter, int culledByOcclusion)
        => UpdateTelemetry(visibleCount, culledByFrustum, culledByFilter, culledByOcclusion, 0, isGpuOcclusionActive: false);

    public void UpdateTelemetry(int visibleCount, int culledByFrustum, int culledByFilter, int culledByOcclusion, int culledByLod)
        => UpdateTelemetry(visibleCount, culledByFrustum, culledByFilter, culledByOcclusion, culledByLod, isGpuOcclusionActive: false);

    public void UpdateTelemetry(int visibleCount, int culledByFrustum, int culledByFilter, int culledByOcclusion, int culledByLod, bool isGpuOcclusionActive)
    {
        VisibleItemCount = visibleCount;
        CulledByFrustumCount = culledByFrustum;
        CulledByFilterCount = culledByFilter;
        CulledByOcclusionCount = culledByOcclusion;
        CulledByLodCount = culledByLod;
        IsGpuOcclusionActive = isGpuOcclusionActive;
    }

    public void UpdateCameraReadout(System.Numerics.Vector3 position)
    {
        CameraPositionText = string.Create(
            CultureInfo.InvariantCulture,
            $"Pos: ({position.X:F1}, {position.Y:F1}, {position.Z:F1})");
    }

    public bool IsTransformGizmoActive => _isTransformGizmoActive;
    public bool IsGizmoLocalSpace => _gizmoSpace == Scene3DGizmoSpace.Local;
    public bool IsGizmoGlobalSpace => _gizmoSpace == Scene3DGizmoSpace.World;
    public RelayCommand SetGizmoLocalSpaceCommand { get; }
    public RelayCommand SetGizmoGlobalSpaceCommand { get; }
    public RelayCommand ToggleGizmoSpaceCommand { get; }

    public void UpdateGizmoSpaceState(bool isActive, Scene3DGizmoSpace space)
    {
        bool activeChanged = _isTransformGizmoActive != isActive;
        bool spaceChanged = _gizmoSpace != space;
        _isTransformGizmoActive = isActive;
        _gizmoSpace = space;

        if (activeChanged)
        {
            OnPropertyChanged(nameof(IsTransformGizmoActive));
            SetGizmoLocalSpaceCommand.NotifyCanExecuteChanged();
            SetGizmoGlobalSpaceCommand.NotifyCanExecuteChanged();
            ToggleGizmoSpaceCommand.NotifyCanExecuteChanged();
        }
        if (spaceChanged)
        {
            OnPropertyChanged(nameof(IsGizmoLocalSpace));
            OnPropertyChanged(nameof(IsGizmoGlobalSpace));
        }
    }

    private void SetAllLayersVisible(bool visible)
    {
        foreach (var layer in LayerFilters)
        {
            layer.IsVisible = visible;
        }
        RefreshVisibleLayerMask();
        FiltersChanged?.Invoke();
    }
}
