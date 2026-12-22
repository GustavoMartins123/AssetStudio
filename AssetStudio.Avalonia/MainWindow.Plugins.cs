#nullable enable
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private OperationCoordinator? _operationCoordinator;

    internal OperationCoordinator OperationCoordinator => _operationCoordinator ??= new OperationCoordinator(
        uiDispatcher: CompositionRoot?.UiDispatcher ?? AvaloniaUiDispatcher.Instance,
        clock: CompositionRoot?.Clock ?? SystemClock.Instance,
        fileSystem: CompositionRoot?.FileSystem ?? SystemFileSystemService.Instance,
        operationScopeFactory: (category, title, detail, canCancel, cancellationToken) =>
            BeginScopedOperation(category, title, detail, canCancel, cancellationToken),
        projectAnalysisService: CompositionRoot?.ProjectAnalysis,
        externalMiddlewareRegistry: CompositionRoot?.ExternalMiddleware)
    {
        ProjectSessionScope = _projectSessionScope,
        DescriptorOperationScopeFactory = (descriptor, cancellationToken) =>
            BeginScopedOperation(descriptor, cancellationToken)
    };

    internal ExternalMiddlewareRegistry PluginMiddlewareRegistry
        => EnsurePluginRuntimeInitialized().MiddlewareRegistry;

    internal PluginRuntimeManager EnsurePluginRuntimeInitialized(ExternalMiddlewareRegistry? sharedMiddlewareRegistry = null)
        => OperationCoordinator.EnsurePluginRuntimeInitialized(sharedMiddlewareRegistry);

    internal void DisposePluginRuntime()
    {
        if (_operationCoordinator is null)
        {
            if (IsWindowClosingOrClosed)
            {
                OperationCoordinator.DrainDeferredPluginManagersIfNoActiveSessions();
            }
            return;
        }

        if (IsWindowClosingOrClosed)
        {
            var coordinator = System.Threading.Interlocked.Exchange(ref _operationCoordinator, null);
            coordinator?.Dispose();
            OperationCoordinator.DrainDeferredPluginManagersIfNoActiveSessions();
            return;
        }

        _operationCoordinator.DisposePluginRuntime();
    }

    internal async Task OpenPluginManagerCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        PluginManagerSession session = OperationCoordinator.PreparePluginManagerSession();
        var window = new PluginManagerWindow(session.ViewModel);

        if (IsVisible)
        {
            await window.ShowDialog(this);
        }
        else
        {
            window.Show();
        }

        if (IsWindowClosingOrClosed)
        {
            return;
        }

        OperationCoordinator.FinalizePluginManagerSession(
            session,
            ResolveCurrentDecryptionTargetRoot(),
            StatusStripUpdate);
    }

    internal async Task RunPluginAnalyzerOnSelectedAssetCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        AssetItem? selectedItem = AssetListDataGrid.SelectedItem as AssetItem ?? assetContextItem;
        PluginAnalyzerWorkflowResult result = await OperationCoordinator.RunPluginAnalyzersOnAssetAsync(
            selectedItem,
            resolveAssetForPreview: ResolveAssetForPreview,
            reportStatus: StatusStripUpdate,
            isCancelledOrClosing: () => IsWindowClosingOrClosed);

        if (!result.HasDialog || IsWindowClosingOrClosed)
        {
            return;
        }

        if (result.UseMonospaceCopyDialog && IsVisible)
        {
            var msgVm = MessageBoxViewModel.CreateOk(
                message: result.DialogMessage,
                title: result.DialogTitle,
                showCopyButton: true,
                useMonospaceLines: true);
            await MessageBox.ShowDialogAsync(this, msgVm);
        }
        else
        {
            await ViewModel.DialogService.ShowMessageAsync(result.DialogTitle, result.DialogMessage);
        }
    }
}
