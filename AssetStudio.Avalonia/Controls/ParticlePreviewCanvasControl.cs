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
/// Direct SkiaSharp viewport control for interactive Unity ParticleSystem previews.
/// Leases Avalonia's active Skia canvas (GPU-accelerated via GrContext when available)
/// to avoid per-frame CPU SKBitmap allocations and WriteableBitmap memory copies.
/// </summary>
public sealed class ParticlePreviewCanvasControl : Control
{
    public static readonly StyledProperty<ParticleSystemPreviewViewModel?> ViewModelProperty =
        AvaloniaProperty.Register<ParticlePreviewCanvasControl, ParticleSystemPreviewViewModel?>(nameof(ViewModel));

    static ParticlePreviewCanvasControl()
    {
        AffectsRender<ParticlePreviewCanvasControl>(ViewModelProperty);
    }

    private ParticleSystemPreviewViewModel? _subscribedViewModel;
    private long _contentVersion;

    public ParticlePreviewCanvasControl()
    {
        ClipToBounds = true;
    }

    public ParticleSystemPreviewViewModel? ViewModel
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

        context.Custom(new ParticlePreviewDrawOperation(
            new Rect(0, 0, w, h),
            vm,
            Volatile.Read(ref _contentVersion)));
    }

    private sealed class ParticlePreviewDrawOperation : ICustomDrawOperation
    {
        private readonly ParticleSystemPreviewViewModel _viewModel;
        private readonly long _contentVersion;
        private readonly ParticleEffectDocument? _document;
        private readonly double _currentTimeSeconds;
        private readonly bool _isPlaying;
        private readonly bool _showGrid;
        private readonly bool _showEmitterShapes;
        private readonly ParticleBlendOverrideOption? _blendOverride;
        private readonly ParticleBackdropOption? _backdrop;
        private readonly float _cameraYawDeg;
        private readonly float _cameraPitchDeg;
        private readonly float _cameraDistance;
        private readonly System.Numerics.Vector3 _cameraTarget;
        private readonly float _cameraFovDeg;

        public ParticlePreviewDrawOperation(Rect bounds, ParticleSystemPreviewViewModel viewModel, long contentVersion)
        {
            Bounds = bounds;
            _viewModel = viewModel;
            _contentVersion = contentVersion;
            _document = viewModel.Document;
            _currentTimeSeconds = viewModel.CurrentTimeSeconds;
            _isPlaying = viewModel.IsPlaying;
            _showGrid = viewModel.ShowGrid;
            _showEmitterShapes = viewModel.ShowEmitterShapes;
            _blendOverride = viewModel.SelectedBlendOverrideOption;
            _backdrop = viewModel.SelectedBackdropOption;
            var camera = viewModel.Camera;
            _cameraYawDeg = camera.YawDeg;
            _cameraPitchDeg = camera.PitchDeg;
            _cameraDistance = camera.Distance;
            _cameraTarget = camera.Target;
            _cameraFovDeg = camera.FovDeg;
        }

        public Rect Bounds { get; }

        public void Dispose()
        {
        }

        public bool Equals(ICustomDrawOperation? other) =>
            other is ParticlePreviewDrawOperation op
            && Bounds == op.Bounds
            && ReferenceEquals(_viewModel, op._viewModel)
            && _contentVersion == op._contentVersion
            && ReferenceEquals(_document, op._document)
            && _currentTimeSeconds.Equals(op._currentTimeSeconds)
            && _isPlaying == op._isPlaying
            && _showGrid == op._showGrid
            && _showEmitterShapes == op._showEmitterShapes
            && ReferenceEquals(_blendOverride, op._blendOverride)
            && ReferenceEquals(_backdrop, op._backdrop)
            && _cameraYawDeg.Equals(op._cameraYawDeg)
            && _cameraPitchDeg.Equals(op._cameraPitchDeg)
            && _cameraDistance.Equals(op._cameraDistance)
            && _cameraTarget == op._cameraTarget
            && _cameraFovDeg.Equals(op._cameraFovDeg);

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
