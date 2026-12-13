#nullable enable
using System;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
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

    public ParticlePreviewCanvasControl()
    {
        ClipToBounds = true;
    }

    public ParticleSystemPreviewViewModel? ViewModel
    {
        get => GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var vm = ViewModel;
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (vm == null || !vm.IsActive || w < 2.0 || h < 2.0)
        {
            return;
        }

        context.Custom(new ParticlePreviewDrawOperation(new Rect(0, 0, w, h), vm));
    }

    private sealed class ParticlePreviewDrawOperation : ICustomDrawOperation
    {
        private readonly ParticleSystemPreviewViewModel _viewModel;

        public ParticlePreviewDrawOperation(Rect bounds, ParticleSystemPreviewViewModel viewModel)
        {
            Bounds = bounds;
            _viewModel = viewModel;
        }

        public Rect Bounds { get; }

        public void Dispose()
        {
        }

        public bool Equals(ICustomDrawOperation? other) => false;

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

            int width = Math.Clamp((int)Math.Ceiling(Bounds.Width), 64, 4096);
            int height = Math.Clamp((int)Math.Ceiling(Bounds.Height), 64, 4096);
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
