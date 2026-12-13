#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Input;
using AssetStudio.Avalonia.Services;
using SkiaSharp;

namespace AssetStudio.Avalonia.ViewModels;

public sealed record UiResolutionPreset(string Label, int Width, int Height, bool IsAuto);

public sealed record UiBackdropOption(string Label, UiBackdropMode Mode);

public sealed record UiPreviewTargetOption(string Label, long PathId, string SourceFileKey);

public sealed class UiHierarchyTreeRow
{
    public UiHierarchyTreeRow(UiPreviewNode node)
    {
        Node = node ?? throw new ArgumentNullException(nameof(node));
        IndentPrefix = node.Depth > 0 ? new string(' ', node.Depth * 2) : string.Empty;
        ComponentBadge = node.ComponentSummary;
    }

    public UiPreviewNode Node { get; }
    public long PathId => Node.GameObjectPathId;
    public string Name => Node.Name;
    public string HierarchyPath => Node.HierarchyPath;
    public int Depth => Node.Depth;
    public bool IsActiveSelf => Node.IsActiveSelf;
    public bool IsActiveInHierarchy => Node.IsActiveInHierarchy;
    public string IndentPrefix { get; }
    public double IndentPixels => Depth * 14.0;
    public string VisibilityIcon => IsActiveInHierarchy ? "●" : "○";
    public string ComponentBadge { get; }
    public bool HasComponentBadge => !string.IsNullOrEmpty(ComponentBadge);

    public string DisplayText => HasComponentBadge
        ? $"{IndentPrefix}{VisibilityIcon} {Name}  [{ComponentBadge}]"
        : $"{IndentPrefix}{VisibilityIcon} {Name}";
}

/// <summary>
/// Pure MVVM ViewModel governing Interactive Unity UI Preview: resolution presets,
/// searchable Canvas hierarchy tree, bidirectional viewport hit-test selection, inspector details,
/// wireframe/anchor/inactive toggles, backdrop switching, zoom/pan, and PNG export (zero Avalonia imports).
/// </summary>
public sealed class UiCanvasPreviewViewModel : ViewModelBase, IDisposable
{
    private readonly List<UiHierarchyTreeRow> _allRows = new();
    private UiPreviewDocument? _document;
    private UiRenderLayoutCache? _lastLayoutCache;
    private bool _isActive;
    private UiResolutionPreset? _selectedResolutionPreset;
    private UiBackdropOption? _selectedBackdropOption;
    private string _searchText = string.Empty;
    private UiHierarchyTreeRow? _selectedNodeRow;
    private long _selectedPathId;
    private string _selectedNodeInspectorText = string.Empty;
    private bool _showBounds;
    private bool _showAnchors = true;
    private bool _showInactive;
    private double _zoom = 1.0;
    private float _panX;
    private float _panY;
    private string _title = string.Empty;
    private string _statusSummary = string.Empty;
    private string _diagnosticNotice = string.Empty;
    private bool _suppressSelectionNotification;
    private bool _suppressTargetNotification;
    private UiPreviewTargetOption? _selectedTargetOption;

    public UiCanvasPreviewViewModel()
    {
        ResolutionPresets = new BulkObservableCollection<UiResolutionPreset>(new[]
        {
            new UiResolutionPreset("Auto (Reference)", 1920, 1080, IsAuto: true),
            new UiResolutionPreset("1920×1080 (16:9)", 1920, 1080, IsAuto: false),
            new UiResolutionPreset("1280×720 (HD)", 1280, 720, IsAuto: false),
            new UiResolutionPreset("2560×1440 (QHD)", 2560, 1440, IsAuto: false),
            new UiResolutionPreset("1080×1920 (Mobile Portrait)", 1080, 1920, IsAuto: false),
            new UiResolutionPreset("1024×1024 (Square)", 1024, 1024, IsAuto: false)
        });
        _selectedResolutionPreset = ResolutionPresets[0];

        BackdropOptions = new BulkObservableCollection<UiBackdropOption>(new[]
        {
            new UiBackdropOption("Dark", UiBackdropMode.Dark),
            new UiBackdropOption("Checker", UiBackdropMode.Checker),
            new UiBackdropOption("Light", UiBackdropMode.Light),
            new UiBackdropOption("Slate", UiBackdropMode.Slate)
        });
        _selectedBackdropOption = BackdropOptions[0];

        HierarchyRows = new BulkObservableCollection<UiHierarchyTreeRow>();
        TargetOptions = new BulkObservableCollection<UiPreviewTargetOption>();

        ResetViewCommand = new RelayCommand(ResetView);
        ToggleBoundsCommand = new RelayCommand(() => ShowBounds = !ShowBounds);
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
    public event Action<UiPreviewTargetOption>? TargetOptionSelected;

    public BulkObservableCollection<UiResolutionPreset> ResolutionPresets { get; }
    public BulkObservableCollection<UiBackdropOption> BackdropOptions { get; }
    public BulkObservableCollection<UiHierarchyTreeRow> HierarchyRows { get; }
    public BulkObservableCollection<UiPreviewTargetOption> TargetOptions { get; }

    public ICommand ResetViewCommand { get; }
    public ICommand ToggleBoundsCommand { get; }
    public ICommand ExportPngCommand { get; }
    public ICommand ExportUnityCommand { get; }
    public ICommand CloseCommand { get; }

    public bool HasMultipleTargets => TargetOptions.Count > 1;

    public UiPreviewTargetOption? SelectedTargetOption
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

    public void SetTargetOptions(IReadOnlyList<UiPreviewTargetOption> options, int selectedIndex = 0)
    {
        _suppressTargetNotification = true;
        try
        {
            TargetOptions.ReplaceAll(options ?? Array.Empty<UiPreviewTargetOption>());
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

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    public UiPreviewDocument? Document
    {
        get => _document;
        private set => SetProperty(ref _document, value);
    }

    public UiResolutionPreset? SelectedResolutionPreset
    {
        get => _selectedResolutionPreset;
        set
        {
            if (SetProperty(ref _selectedResolutionPreset, value))
            {
                OnPropertyChanged(nameof(EffectiveCanvasScreenWidth));
                OnPropertyChanged(nameof(EffectiveCanvasScreenHeight));
                UpdateStatusSummary();
                FrameInvalidated?.Invoke();
            }
        }
    }

    public UiBackdropOption? SelectedBackdropOption
    {
        get => _selectedBackdropOption;
        set
        {
            if (SetProperty(ref _selectedBackdropOption, value))
            {
                OnPropertyChanged(nameof(BackdropMode));
                FrameInvalidated?.Invoke();
            }
        }
    }

    public UiBackdropMode BackdropMode
    {
        get => _selectedBackdropOption?.Mode ?? UiBackdropMode.Dark;
        set
        {
            var match = BackdropOptions.FirstOrDefault(o => o.Mode == value);
            if (match != null)
            {
                SelectedBackdropOption = match;
            }
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            string normalized = value ?? string.Empty;
            if (SetProperty(ref _searchText, normalized))
            {
                ApplyHierarchyFilter();
            }
        }
    }

    public UiHierarchyTreeRow? SelectedNodeRow
    {
        get => _selectedNodeRow;
        set
        {
            if (SetProperty(ref _selectedNodeRow, value))
            {
                if (!_suppressSelectionNotification)
                {
                    _selectedPathId = value?.PathId ?? 0;
                    OnPropertyChanged(nameof(SelectedPathId));
                    UpdateInspectorText(value?.Node);
                    FrameInvalidated?.Invoke();
                }
            }
        }
    }

    public long SelectedPathId => _selectedPathId;

    public string SelectedNodeInspectorText
    {
        get => _selectedNodeInspectorText;
        private set => SetProperty(ref _selectedNodeInspectorText, value);
    }

    public bool ShowBounds
    {
        get => _showBounds;
        set
        {
            if (SetProperty(ref _showBounds, value))
            {
                FrameInvalidated?.Invoke();
            }
        }
    }

    public bool ShowAnchors
    {
        get => _showAnchors;
        set
        {
            if (SetProperty(ref _showAnchors, value))
            {
                FrameInvalidated?.Invoke();
            }
        }
    }

    public bool ShowInactive
    {
        get => _showInactive;
        set
        {
            if (SetProperty(ref _showInactive, value))
            {
                ApplyHierarchyFilter();
                FrameInvalidated?.Invoke();
            }
        }
    }

    public double Zoom
    {
        get => _zoom;
        set
        {
            double clamped = Math.Clamp(value, 0.1, 8.0);
            if (SetProperty(ref _zoom, clamped))
            {
                OnPropertyChanged(nameof(ZoomText));
                FrameInvalidated?.Invoke();
            }
        }
    }

    public string ZoomText => string.Create(CultureInfo.InvariantCulture, $"{_zoom * 100.0:F0}%");

    public float PanX
    {
        get => _panX;
        set
        {
            if (SetProperty(ref _panX, float.IsFinite(value) ? value : 0f))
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
            if (SetProperty(ref _panY, float.IsFinite(value) ? value : 0f))
            {
                FrameInvalidated?.Invoke();
            }
        }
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

    public int EffectiveCanvasScreenWidth
    {
        get
        {
            var preset = _selectedResolutionPreset;
            if (preset != null && !preset.IsAuto)
            {
                return Math.Clamp(preset.Width, 64, 8192);
            }

            if (_document?.Scaler != null &&
                _document.Scaler.HasCanvasScalerComponent &&
                _document.Scaler.ScaleMode == 1 &&
                float.IsFinite(_document.Scaler.ReferenceResolution.X) &&
                _document.Scaler.ReferenceResolution.X >= 64f)
            {
                return Math.Clamp((int)MathF.Round(_document.Scaler.ReferenceResolution.X), 64, 8192);
            }

            if (_document?.Roots is { Count: > 0 } &&
                float.IsFinite(_document.Roots[0].Rect.SizeDelta.X) &&
                _document.Roots[0].Rect.SizeDelta.X >= 64f &&
                float.IsFinite(_document.Roots[0].Rect.SizeDelta.Y) &&
                _document.Roots[0].Rect.SizeDelta.Y >= 64f)
            {
                return Math.Clamp((int)MathF.Round(_document.Roots[0].Rect.SizeDelta.X), 64, 8192);
            }

            return 1920;
        }
    }

    public int EffectiveCanvasScreenHeight
    {
        get
        {
            var preset = _selectedResolutionPreset;
            if (preset != null && !preset.IsAuto)
            {
                return Math.Clamp(preset.Height, 64, 8192);
            }

            if (_document?.Scaler != null &&
                _document.Scaler.HasCanvasScalerComponent &&
                _document.Scaler.ScaleMode == 1 &&
                float.IsFinite(_document.Scaler.ReferenceResolution.Y) &&
                _document.Scaler.ReferenceResolution.Y >= 64f)
            {
                return Math.Clamp((int)MathF.Round(_document.Scaler.ReferenceResolution.Y), 64, 8192);
            }

            if (_document?.Roots is { Count: > 0 } &&
                float.IsFinite(_document.Roots[0].Rect.SizeDelta.X) &&
                _document.Roots[0].Rect.SizeDelta.X >= 64f &&
                float.IsFinite(_document.Roots[0].Rect.SizeDelta.Y) &&
                _document.Roots[0].Rect.SizeDelta.Y >= 64f)
            {
                return Math.Clamp((int)MathF.Round(_document.Roots[0].Rect.SizeDelta.Y), 64, 8192);
            }

            return 1080;
        }
    }

    public void LoadDocument(UiPreviewDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);

        var previous = _document;
        _document = doc;
        _lastLayoutCache = null;

        if (previous != null && !ReferenceEquals(previous, doc))
        {
            previous.Dispose();
        }

        OnPropertyChanged(nameof(Document));
        OnPropertyChanged(nameof(EffectiveCanvasScreenWidth));
        OnPropertyChanged(nameof(EffectiveCanvasScreenHeight));

        _panX = 0f;
        _panY = 0f;
        _zoom = 1.0;
        _searchText = string.Empty;
        OnPropertyChanged(nameof(PanX));
        OnPropertyChanged(nameof(PanY));
        OnPropertyChanged(nameof(Zoom));
        OnPropertyChanged(nameof(ZoomText));
        OnPropertyChanged(nameof(SearchText));

        Title = string.IsNullOrWhiteSpace(doc.Title) ? "UI Canvas Preview" : doc.Title;
        DiagnosticNotice = doc.DiagnosticNotice ?? string.Empty;

        RebuildAllRows(doc);
        ApplyHierarchyFilter();

        // Select InitialSelectedPathId (e.g., child UI button clicked in AssetList / SceneHierarchy)
        UiPreviewNode? initialNode = null;
        if (doc.InitialSelectedPathId != 0 && doc.NodesByPathId.TryGetValue(doc.InitialSelectedPathId, out var matched))
        {
            initialNode = matched;
        }
        else if (doc.Roots.Count > 0)
        {
            initialNode = doc.Roots[0];
        }

        SelectNodeInternal(initialNode, invalidateFrame: false);
        UpdateStatusSummary();
        IsActive = true;
        FrameInvalidated?.Invoke();
    }

    public SKBitmap? RenderCurrentFrame(int width, int height)
    {
        var doc = _document;
        if (doc == null || width <= 0 || height <= 0)
        {
            return null;
        }

        var options = new UiRenderOptions
        {
            ScreenWidth = EffectiveCanvasScreenWidth,
            ScreenHeight = EffectiveCanvasScreenHeight,
            Zoom = (float)_zoom,
            PanX = _panX,
            PanY = _panY,
            ShowBounds = _showBounds,
            ShowAnchors = _showAnchors,
            ShowInactive = _showInactive,
            Backdrop = BackdropMode,
            SelectedPathId = _selectedPathId,
            DrawCanvasFrame = true,
            DrawResolutionBadge = true
        };

        var bmp = UiCanvasPreviewRenderer.RenderFrame(doc, options, width, height, out var cache);
        _lastLayoutCache = cache;
        return bmp;
    }

    public UiPreviewNode? HitTestAtViewportPoint(float x, float y)
    {
        return UiCanvasPreviewRenderer.HitTest(_lastLayoutCache, x, y);
    }

    public UiPreviewNode? SelectAtViewportPoint(float x, float y)
    {
        var hit = UiCanvasPreviewRenderer.HitTest(_lastLayoutCache, x, y);
        SelectNodeInternal(hit, invalidateFrame: true);
        return hit;
    }

    public byte[]? RenderCurrentCanvasToPngBytes()
    {
        var doc = _document;
        if (doc == null)
        {
            return null;
        }

        int exportW = EffectiveCanvasScreenWidth;
        int exportH = EffectiveCanvasScreenHeight;

        var options = new UiRenderOptions
        {
            ScreenWidth = exportW,
            ScreenHeight = exportH,
            Zoom = 1f,
            PanX = 0f,
            PanY = 0f,
            ShowBounds = false,
            ShowAnchors = false,
            ShowInactive = _showInactive,
            Backdrop = BackdropMode,
            SelectedPathId = 0,
            DrawCanvasFrame = false,
            DrawResolutionBadge = false
        };

        using var bmp = UiCanvasPreviewRenderer.RenderFrame(doc, options, exportW, exportH, out _);
        using var pixmap = bmp.PeekPixels();
        if (pixmap == null)
        {
            return null;
        }

        using var encoded = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, zLibLevel: 1));
        return encoded?.ToArray();
    }

    public void ApplyPanDelta(float dx, float dy)
    {
        if (!float.IsFinite(dx) || !float.IsFinite(dy))
        {
            return;
        }

        _panX += dx;
        _panY += dy;
        OnPropertyChanged(nameof(PanX));
        OnPropertyChanged(nameof(PanY));
        FrameInvalidated?.Invoke();
    }

    public void ZoomAround(double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0.0)
        {
            return;
        }

        Zoom = _zoom * factor;
    }

    public void ZoomAround(double factor, float viewportX, float viewportY, float viewportWidth, float viewportHeight)
    {
        if (!double.IsFinite(factor) || factor <= 0.0)
        {
            return;
        }

        double oldZoom = _zoom;
        double newZoom = Math.Clamp(oldZoom * factor, 0.1, 8.0);
        if (Math.Abs(newZoom - oldZoom) < 1e-6)
        {
            return;
        }

        double ratio = newZoom / oldZoom;
        float relX = viewportX - (viewportWidth * 0.5f + _panX);
        float relY = viewportY - (viewportHeight * 0.5f + _panY);

        _panX = (float)(viewportX - viewportWidth * 0.5f - relX * ratio);
        _panY = (float)(viewportY - viewportHeight * 0.5f - relY * ratio);
        _zoom = newZoom;

        OnPropertyChanged(nameof(PanX));
        OnPropertyChanged(nameof(PanY));
        OnPropertyChanged(nameof(Zoom));
        OnPropertyChanged(nameof(ZoomText));
        FrameInvalidated?.Invoke();
    }

    public void ResetView()
    {
        _panX = 0f;
        _panY = 0f;
        _zoom = 1.0;
        OnPropertyChanged(nameof(PanX));
        OnPropertyChanged(nameof(PanY));
        OnPropertyChanged(nameof(Zoom));
        OnPropertyChanged(nameof(ZoomText));
        FrameInvalidated?.Invoke();
    }

    public void Clear()
    {
        var prev = _document;
        _document = null;
        _lastLayoutCache = null;
        prev?.Dispose();

        _allRows.Clear();
        HierarchyRows.Clear();

        _suppressSelectionNotification = true;
        try
        {
            _selectedNodeRow = null;
            _selectedPathId = 0;
        }
        finally
        {
            _suppressSelectionNotification = false;
        }

        OnPropertyChanged(nameof(Document));
        OnPropertyChanged(nameof(SelectedNodeRow));
        OnPropertyChanged(nameof(SelectedPathId));

        Title = string.Empty;
        StatusSummary = string.Empty;
        DiagnosticNotice = string.Empty;
        SelectedNodeInspectorText = string.Empty;
        IsActive = false;
    }

    public void Dispose()
    {
        Clear();
    }

    private void RebuildAllRows(UiPreviewDocument doc)
    {
        _allRows.Clear();

        void Walk(UiPreviewNode node)
        {
            _allRows.Add(new UiHierarchyTreeRow(node));
            for (int i = 0; i < node.Children.Count; i++)
            {
                Walk(node.Children[i]);
            }
        }

        for (int i = 0; i < doc.Roots.Count; i++)
        {
            Walk(doc.Roots[i]);
        }
    }

    private void ApplyHierarchyFilter()
    {
        string query = _searchText.Trim();
        bool hasQuery = query.Length > 0;

        var filtered = new List<UiHierarchyTreeRow>(_allRows.Count);
        for (int i = 0; i < _allRows.Count; i++)
        {
            var row = _allRows[i];
            if (!_showInactive && !row.IsActiveInHierarchy)
            {
                continue;
            }

            if (hasQuery && !MatchesSearch(row, query))
            {
                continue;
            }

            filtered.Add(row);
        }

        HierarchyRows.ReplaceAll(filtered);

        // Keep SelectedNodeRow synchronized with _selectedPathId
        var matchRow = _selectedPathId != 0
            ? filtered.FirstOrDefault(r => r.PathId == _selectedPathId)
            : null;

        _suppressSelectionNotification = true;
        try
        {
            SetProperty(ref _selectedNodeRow, matchRow, nameof(SelectedNodeRow));
        }
        finally
        {
            _suppressSelectionNotification = false;
        }
    }

    private static bool MatchesSearch(UiHierarchyTreeRow row, string query)
    {
        if (row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (row.ComponentBadge.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (row.HierarchyPath.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (row.Node.TmpText != null && row.Node.TmpText.Text.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (row.Node.LegacyText != null && row.Node.LegacyText.Text.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (row.Node.Image != null && row.Node.Image.SpriteName.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void SelectNodeInternal(UiPreviewNode? node, bool invalidateFrame)
    {
        long targetPathId = node?.GameObjectPathId ?? 0;
        _selectedPathId = targetPathId;
        OnPropertyChanged(nameof(SelectedPathId));

        var matchingRow = targetPathId != 0
            ? HierarchyRows.FirstOrDefault(r => r.PathId == targetPathId)
            : null;

        _suppressSelectionNotification = true;
        try
        {
            SetProperty(ref _selectedNodeRow, matchingRow, nameof(SelectedNodeRow));
        }
        finally
        {
            _suppressSelectionNotification = false;
        }

        UpdateInspectorText(node);
        if (invalidateFrame)
        {
            FrameInvalidated?.Invoke();
        }
    }

    private void UpdateStatusSummary()
    {
        var doc = _document;
        if (doc == null)
        {
            StatusSummary = string.Empty;
            return;
        }

        int textTotal = doc.TextCount + doc.TmpTextCount;
        StatusSummary = string.Create(
            CultureInfo.InvariantCulture,
            $"{EffectiveCanvasScreenWidth}×{EffectiveCanvasScreenHeight} • {doc.TotalNodeCount} nodes • {doc.ImageCount} img • {textTotal} text • {doc.ResolvedSpriteCount} sprite(s) • {doc.ResolvedFontCount} font(s)");
    }

    private void UpdateInspectorText(UiPreviewNode? node)
    {
        if (node == null)
        {
            SelectedNodeInspectorText = "Click any element in the canvas or hierarchy to inspect.";
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Name: {node.Name}  (PathID: {node.GameObjectPathId})");
        sb.AppendLine($"Path: {node.HierarchyPath}");
        sb.AppendLine($"Active: {(node.IsActiveSelf ? "Self ON" : "Self OFF")} / {(node.IsActiveInHierarchy ? "Visible" : "Hidden")}");

        var r = node.Rect;
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"Anchors: ({r.AnchorMin.X:0.##}, {r.AnchorMin.Y:0.##}) → ({r.AnchorMax.X:0.##}, {r.AnchorMax.Y:0.##})  Pivot: ({r.Pivot.X:0.##}, {r.Pivot.Y:0.##})"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"Pos: ({r.AnchoredPosition.X:0.#}, {r.AnchoredPosition.Y:0.#})  SizeDelta: ({r.SizeDelta.X:0.#}, {r.SizeDelta.Y:0.#})"));

        if (MathF.Abs(r.LocalRotationZDegrees) > 0.01f ||
            MathF.Abs(r.LocalScale.X - 1f) > 0.001f ||
            MathF.Abs(r.LocalScale.Y - 1f) > 0.001f)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"RotationZ: {r.LocalRotationZDegrees:0.#}°  Scale: ({r.LocalScale.X:0.##}, {r.LocalScale.Y:0.##})"));
        }

        if (node.CanvasGroup != null)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"CanvasGroup: Alpha {node.CanvasGroup.Alpha:0.##}, Raycasts={node.CanvasGroup.BlocksRaycasts}, IgnoreParent={node.CanvasGroup.IgnoreParentGroups}"));
        }

        if (node.Mask != null)
        {
            sb.AppendLine(node.Mask.IsRectMask2D
                ? string.Create(CultureInfo.InvariantCulture, $"RectMask2D: Pad=({node.Mask.Padding.X:0.#},{node.Mask.Padding.Y:0.#},{node.Mask.Padding.Z:0.#},{node.Mask.Padding.W:0.#})")
                : $"Mask: ShowGraphic={node.Mask.ShowMaskGraphic}");
        }

        if (node.LayoutGroup != null && node.LayoutGroup.Kind != UiPreviewLayoutGroupKind.None)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"LayoutGroup: {node.LayoutGroup.Kind}, Spacing=({node.LayoutGroup.SpacingX:0.#},{node.LayoutGroup.SpacingY:0.#})"));
        }

        if (node.Image != null)
        {
            string spriteLabel = string.IsNullOrEmpty(node.Image.SpriteName) ? "(Solid Color)" : node.Image.SpriteName;
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"Image [{node.Image.ImageTypeLabel}]: {spriteLabel}  RGBA({node.Image.Color.R:0.##},{node.Image.Color.G:0.##},{node.Image.Color.B:0.##},{node.Image.Color.A:0.##})"));
        }

        if (node.RawImage != null)
        {
            string texLabel = string.IsNullOrEmpty(node.RawImage.TextureName) ? "(Solid Color)" : node.RawImage.TextureName;
            sb.AppendLine($"RawImage: {texLabel}");
        }

        if (node.TmpText != null)
        {
            string previewText = TruncateOneLine(node.TmpText.Text, 80);
            string fontLabel = string.IsNullOrEmpty(node.TmpText.FontName) ? "Fallback" : node.TmpText.FontName;
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"TMP_Text ({fontLabel}, {node.TmpText.FontSize:0.#}pt): \"{previewText}\""));
        }

        if (node.LegacyText != null)
        {
            string previewText = TruncateOneLine(node.LegacyText.Text, 80);
            string fontLabel = string.IsNullOrEmpty(node.LegacyText.FontName) ? "Fallback" : node.LegacyText.FontName;
            sb.AppendLine($"Text ({fontLabel}, {node.LegacyText.FontSize}pt): \"{previewText}\"");
        }

        SelectedNodeInspectorText = sb.ToString().TrimEnd();
    }

    private static string TruncateOneLine(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string oneLine = text.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        return oneLine.Length <= maxLen ? oneLine : oneLine.Substring(0, maxLen) + "…";
    }
}
