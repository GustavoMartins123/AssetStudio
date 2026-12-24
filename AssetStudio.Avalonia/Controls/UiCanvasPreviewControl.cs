#nullable enable
using System;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.VisualTree;
using SkiaSharp;

namespace AssetStudio.Avalonia.Controls;

/// <summary>
/// Direct SkiaSharp viewport control for interactive Unity UI Canvas previews.
/// Leases Avalonia's active Skia canvas (GPU-accelerated via GrContext when available)
/// to avoid per-frame CPU SKBitmap allocations and WriteableBitmap memory copies.
/// </summary>
public sealed class UiCanvasPreviewControl : Control
{
    public static readonly StyledProperty<UiCanvasPreviewViewModel?> ViewModelProperty =
        AvaloniaProperty.Register<UiCanvasPreviewControl, UiCanvasPreviewViewModel?>(nameof(ViewModel));

    static UiCanvasPreviewControl()
    {
        AffectsRender<UiCanvasPreviewControl>(ViewModelProperty);
    }

    private UiCanvasPreviewViewModel? _subscribedViewModel;
    private long _contentVersion;

    public UiCanvasPreviewControl()
    {
        ClipToBounds = true;
    }

    public UiCanvasPreviewViewModel? ViewModel
    {
        get => GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ViewModelProperty)
        {
            Interlocked.Increment(ref _contentVersion);
            UpdateViewModelSubscription();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateViewModelSubscription();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachViewModelSubscription();
        base.OnDetachedFromVisualTree(e);
    }

    private void UpdateViewModelSubscription()
    {
        var next = this.IsAttachedToVisualTree() ? ViewModel : null;
        if (ReferenceEquals(_subscribedViewModel, next))
        {
            return;
        }

        DetachViewModelSubscription();
        if (next != null)
        {
            _subscribedViewModel = next;
            next.FrameInvalidated += OnViewModelFrameInvalidated;
            Interlocked.Increment(ref _contentVersion);
        }
    }

    private void DetachViewModelSubscription()
    {
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.FrameInvalidated -= OnViewModelFrameInvalidated;
            _subscribedViewModel = null;
        }
    }

    private void OnViewModelFrameInvalidated()
    {
        Interlocked.Increment(ref _contentVersion);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var vm = ViewModel;
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (!IsEffectivelyVisible || vm == null || !vm.IsActive || w < 2.0 || h < 2.0)
        {
            return;
        }

        context.Custom(new UiCanvasPreviewDrawOperation(
            new Rect(0, 0, w, h),
            vm,
            Volatile.Read(ref _contentVersion)));
    }

    private sealed class UiCanvasPreviewDrawOperation : ICustomDrawOperation
    {
        private readonly UiCanvasPreviewViewModel _viewModel;
        private readonly long _contentVersion;
        private readonly UiPreviewDocument? _document;
        private readonly int _canvasWidth;
        private readonly int _canvasHeight;
        private readonly UiBackdropOption? _backdrop;
        private readonly long _selectedPathId;
        private readonly bool _showBounds;
        private readonly bool _showAnchors;
        private readonly bool _showInactive;
        private readonly double _zoom;
        private readonly float _panX;
        private readonly float _panY;

        public UiCanvasPreviewDrawOperation(Rect bounds, UiCanvasPreviewViewModel viewModel, long contentVersion)
        {
            Bounds = bounds;
            _viewModel = viewModel;
            _contentVersion = contentVersion;
            _document = viewModel.Document;
            _canvasWidth = viewModel.EffectiveCanvasScreenWidth;
            _canvasHeight = viewModel.EffectiveCanvasScreenHeight;
            _backdrop = viewModel.SelectedBackdropOption;
            _selectedPathId = viewModel.SelectedPathId;
            _showBounds = viewModel.ShowBounds;
            _showAnchors = viewModel.ShowAnchors;
            _showInactive = viewModel.ShowInactive;
            _zoom = viewModel.Zoom;
            _panX = viewModel.PanX;
            _panY = viewModel.PanY;
        }

        public Rect Bounds { get; }

        public void Dispose()
        {
        }

        public bool Equals(ICustomDrawOperation? other) =>
            other is UiCanvasPreviewDrawOperation op
            && Bounds == op.Bounds
            && ReferenceEquals(_viewModel, op._viewModel)
            && _contentVersion == op._contentVersion
            && ReferenceEquals(_document, op._document)
            && _canvasWidth == op._canvasWidth
            && _canvasHeight == op._canvasHeight
            && ReferenceEquals(_backdrop, op._backdrop)
            && _selectedPathId == op._selectedPathId
            && _showBounds == op._showBounds
            && _showAnchors == op._showAnchors
            && _showInactive == op._showInactive
            && _zoom.Equals(op._zoom)
            && _panX.Equals(op._panX)
            && _panY.Equals(op._panY);

        public bool HitTest(Point p) => Bounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature leaseFeature)
            {
                return;
            }

            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            if (canvas == null)
            {
                return;
            }

            int width = Math.Max(1, (int)Math.Ceiling(Bounds.Width));
            int height = Math.Max(1, (int)Math.Ceiling(Bounds.Height));
            bool isGpu = lease.GrContext != null;

            canvas.Save();
            try
            {
                canvas.ClipRect(new SKRect(0f, 0f, (float)Bounds.Width, (float)Bounds.Height));
                _viewModel.RenderToSkCanvas(canvas, width, height, isGpu);
            }
            finally
            {
                canvas.Restore();
            }
        }
    }
}
