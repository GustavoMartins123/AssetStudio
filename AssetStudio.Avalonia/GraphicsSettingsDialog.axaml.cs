using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public sealed partial class GraphicsSettingsDialog : Window
{
    public GraphicsSettingsDialog() => InitializeComponent();

    internal static void Connect(Window owner, MainWindowViewModel host, AppSettings settings,
        ProjectManagerStore store, ProjectLaunchContext? project, Func<SceneRenderingCoordinator?> scene)
    {
        var model = host.Graphics;
        var preview = host.PreviewSession.ShaderPreview;
        model.Configure(settings, Persist, Refresh);
        host.Scene3DPreview.RefreshShaderAvailability();
        model.ValidatePreviewAsync = preview.ValidateConfigurationAsync;
        model.PrepareSceneChangeAsync = token => scene()?.PrepareGraphicsChangeAsync(token) ?? Task.CompletedTask;
        model.ApplySceneAsync = async (backend, token) =>
        {
            if (scene() is { } coordinator) await coordinator.ApplyGraphicsConfigurationAsync(backend, token);
            if (ActiveMesh() is { } mesh && (backend == ShaderPreviewBackendKind.Direct3D12 || mesh.HasDirect3D12MeshImage))
            {
                await mesh.ApplyMeshRendererAsync(backend, token);
                if (owner.FindControl<Control>("SceneGpuPreviewHost") is { } gpuHost)
                    gpuHost.IsVisible = mesh.NativeMeshPresentationActive;
            }
        };
        model.RestoreScene = () =>
        {
            scene()?.ChangeGraphicsConfiguration();
            if (ActiveMesh() is { } mesh && ShaderPreviewRendererFactory.Default.PreferredBackend is { } backend &&
                (backend == ShaderPreviewBackendKind.Direct3D12 || mesh.HasDirect3D12MeshImage))
                AsyncTaskObserver.Observe(mesh.ApplyMeshRendererAsync(backend, CancellationToken.None), "RestoreMeshRenderer");
        };
        model.GetSceneRoutes = () => scene()?.State.Snapshot != null ? scene()?.State.Routes : null;
        model.GetSceneOpenGl = () =>
        {
            if (scene()?.State.Worker is not { } worker || worker.OpenGlCapabilities?.Profile is not { } profile)
                return null;
            var stats = worker.CapturePresentationStats();
            return (profile, stats.Path, stats.ZeroCopyFrames + stats.ReadbackFramesPresented);
        };
        model.GetSceneDirect3D12 = () =>
        {
            if (scene()?.State.Worker is not { Direct3D12Diagnostics: { } device } worker)
                return null;
            var stats = worker.CapturePresentationStats();
            return (device, stats.Path, stats.ReadbackFramesPresented + stats.CompositionCopyFrames);
        };
        model.ShowDialogAsync = () =>
        {
            var dialog = new GraphicsSettingsDialog { DataContext = model };
            model.PresentAsync = dialog.PresentAsync;
            model.CloseRequested += dialog.Close;
            return dialog.ShowDialog(owner);
        };

        MeshPreviewControl? ActiveMesh() => host.PreviewSession.ActiveKind is PreviewSurfaceKind.Mesh3D or PreviewSurfaceKind.Prefab
            ? owner.FindControl<MeshPreviewControl>("GLPreviewControl") : null;

        void Persist(GraphicsPreferences preferences)
        {
            var next = project == null ? store.LoadGlobalSettings() : project.Store.LoadProjectSettings(project.Project);
            preferences.Write(next);
            if (project == null) store.SaveGlobalSettings(next);
            else project.Store.SaveProjectSettings(project.Project.Id, next);
            preferences.Write(settings);
        }

        void Refresh()
        {
            host.Scene3DPreview.RefreshShaderAvailability();
            preview.DevicePool?.InvalidateAll();
            preview.ChangeConfiguration();
        }
    }

    private async Task PresentAsync(GraphicsProbeResult result, CancellationToken token)
    {
        var bitmap = new WriteableBitmap(new PixelSize(result.Size, result.Size), new Vector(96, 96),
            PixelFormat.Rgba8888, AlphaFormat.Opaque);
        using (var frame = bitmap.Lock())
            for (int y = 0; y < result.Size; y++)
                Marshal.Copy(result.Pixels, y * result.Size * 4, frame.Address + y * frame.RowBytes, result.Size * 4);
        var previous = TestImage.Source;
        TestImage.Source = bitmap;
        TestImage.IsVisible = true;
        (previous as IDisposable)?.Dispose();
        await Dispatcher.UIThread.InvokeAsync(() => TestImage.InvalidateVisual(), DispatcherPriority.Render);
        token.ThrowIfCancellationRequested();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (!IsVisible || !TestImage.IsEffectivelyVisible) throw new OperationCanceledException(token);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is GraphicsSettingsViewModel model)
        {
            model.CloseRequested -= Close;
            model.PresentAsync = null;
            model.Abandon();
        }
        (TestImage.Source as IDisposable)?.Dispose();
        TestImage.Source = null;
        base.OnClosed(e);
    }
}
