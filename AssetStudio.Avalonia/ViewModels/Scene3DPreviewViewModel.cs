#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
public sealed class Scene3DPreviewViewModel : ViewModelBase
{
    private bool _isSceneModeActive;
    private bool _isLoading;
    private string _loadingTitle = string.Empty;
    private string _loadingStatusText = string.Empty;
    private double _loadingProgressPercent;
    private bool _isLoadingIndeterminate = true;
    private string _sceneTitle = string.Empty;
    private bool _isFreeCameraEnabled = true;
    private bool _enableFrustumCulling = true;
    private bool _enableOcclusionCulling = true;
    private bool _showRenderers = true;
    private bool _showColliders;
    private bool _showTriggers = true;
    private bool _showInactiveObjects;
    private double _cameraMoveSpeed = 8.0;
    private int _totalItemCount;
    private int _visibleItemCount;
    private int _culledByFrustumCount;
    private int _culledByOcclusionCount;
    private int _culledByFilterCount;
    private string _cameraPositionText = "Pos: (0.0, 0.0, 0.0)";
    private Scene3DPreviewSnapshot? _currentSnapshot;

    public Scene3DPreviewViewModel()
    {
        LayerFilters = new BulkObservableCollection<SceneLayerFilterItem>();
        ResetCameraCommand = new RelayCommand(() => ResetCameraRequested?.Invoke());
        SelectAllLayersCommand = new RelayCommand(() => SetAllLayersVisible(true));
        ClearLayersCommand = new RelayCommand(() => SetAllLayersVisible(false));
        ExitSceneModeCommand = new RelayCommand(() =>
        {
            IsLoading = false;
            IsSceneModeActive = false;
            ExitSceneModeRequested?.Invoke();
        });
        CancelLoadingCommand = new RelayCommand(() =>
        {
            IsLoading = false;
            LoadingStatusText = string.Empty;
            CancelLoadingRequested?.Invoke();
        });
    }

    public event Action? FiltersChanged;
    public event Action? ResetCameraRequested;
    public event Action? ExitSceneModeRequested;
    public event Action? CancelLoadingRequested;

    public BulkObservableCollection<SceneLayerFilterItem> LayerFilters { get; }

    public ICommand ResetCameraCommand { get; }
    public ICommand SelectAllLayersCommand { get; }
    public ICommand ClearLayersCommand { get; }
    public ICommand ExitSceneModeCommand { get; }
    public ICommand CancelLoadingCommand { get; }

    public Scene3DPreviewSnapshot? CurrentSnapshot => _currentSnapshot;

    public bool IsSceneModeActive
    {
        get => _isSceneModeActive;
        set => SetProperty(ref _isSceneModeActive, value);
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

    public string CameraModeBadgeText => _isFreeCameraEnabled ? "Free Cam (WASD+QE)" : "Orbit Cam";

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

    public string StatsSummaryText => string.Create(
        CultureInfo.InvariantCulture,
        $"Visible: {_visibleItemCount}/{_totalItemCount} | Frustum: {_culledByFrustumCount} | Occluded: {_culledByOcclusionCount} | Filtered: {_culledByFilterCount}");

    public string CameraPositionText
    {
        get => _cameraPositionText;
        private set => SetProperty(ref _cameraPositionText, value);
    }

    public void LoadSnapshot(Scene3DPreviewSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _currentSnapshot = snapshot;
        SceneTitle = snapshot.SceneTitle;
        TotalItemCount = snapshot.Items.Count;
        VisibleItemCount = snapshot.Items.Count;
        CulledByFrustumCount = 0;
        CulledByOcclusionCount = 0;
        CulledByFilterCount = 0;

        var layerItems = snapshot.Layers
            .Select(l => new SceneLayerFilterItem(l.Layer, l.Name, l.ItemCount, () => FiltersChanged?.Invoke()))
            .ToList();
        LayerFilters.ReplaceAll(layerItems);
        IsLoading = false;
        LoadingStatusText = string.Empty;
        IsSceneModeActive = true;
        FiltersChanged?.Invoke();
    }

    public void ClearScene()
    {
        _currentSnapshot = null;
        SceneTitle = string.Empty;
        TotalItemCount = 0;
        VisibleItemCount = 0;
        CulledByFrustumCount = 0;
        CulledByOcclusionCount = 0;
        CulledByFilterCount = 0;
        LayerFilters.Clear();
        IsLoading = false;
        LoadingTitle = string.Empty;
        LoadingStatusText = string.Empty;
        IsSceneModeActive = false;
    }

    public Scene3DFilterOptions CreateFilterOptions()
    {
        HashSet<int>? visibleLayers = null;
        if (LayerFilters.Count > 0)
        {
            visibleLayers = new HashSet<int>();
            foreach (var layer in LayerFilters)
            {
                if (layer.IsVisible) visibleLayers.Add(layer.Layer);
            }
        }

        return new Scene3DFilterOptions(
            ShowRenderers: ShowRenderers,
            ShowColliders: ShowColliders,
            ShowTriggers: ShowTriggers,
            ShowInactiveObjects: ShowInactiveObjects,
            EnableFrustumCulling: EnableFrustumCulling,
            VisibleLayers: visibleLayers,
            EnableOcclusionCulling: EnableOcclusionCulling);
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
        => UpdateTelemetry(visibleCount, culledByFrustum, culledByFilter, 0);

    public void UpdateTelemetry(int visibleCount, int culledByFrustum, int culledByFilter, int culledByOcclusion)
    {
        VisibleItemCount = visibleCount;
        CulledByFrustumCount = culledByFrustum;
        CulledByFilterCount = culledByFilter;
        CulledByOcclusionCount = culledByOcclusion;
    }

    public void UpdateCameraReadout(System.Numerics.Vector3 position)
    {
        CameraPositionText = string.Create(
            CultureInfo.InvariantCulture,
            $"Pos: ({position.X:F1}, {position.Y:F1}, {position.Z:F1})");
    }

    private void SetAllLayersVisible(bool visible)
    {
        foreach (var layer in LayerFilters)
        {
            layer.IsVisible = visible;
        }
        FiltersChanged?.Invoke();
    }
}
