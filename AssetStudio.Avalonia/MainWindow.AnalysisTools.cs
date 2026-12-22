#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private GlobalSearchDialog? _activeGlobalSearchDialog;

    private void CloseActiveGlobalSearchDialog()
    {
        var dialog = _activeGlobalSearchDialog;
        _activeGlobalSearchDialog = null;
        if (dialog == null)
        {
            return;
        }

        try
        {
            dialog.Close();
        }
        catch
        {
        }
    }

    internal async Task OpenBuildDiffDialogCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        BuildDiffDialogViewModel vm = OperationCoordinator.CreateBuildDiffViewModel(GetCurrentCacheFolderPath());
        var dialog = new BuildDiffDialog(vm);

        if (IsVisible)
        {
            await dialog.ShowDialog(this);
        }
        else
        {
            dialog.Show();
        }
    }

    internal Task OpenGlobalSearchDialogCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return Task.CompletedTask;
        }

        GlobalSearchDialog dialog = EnsureGlobalSearchDialog();
        dialog.ViewModel.SelectedMode = GlobalSearchDialogMode.GlobalAssetSearch;
        ShowOrActivateGlobalSearchDialog(dialog);
        return Task.CompletedTask;
    }

    internal async Task QuerySelectedAssetGraphUsageCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        AssetItem? selectedItem = AssetListDataGrid.SelectedItem as AssetItem ?? assetContextItem;
        AssetGraphUsageQueryTarget? target = OperationCoordinator.ResolveAssetGraphUsageTarget(selectedItem);
        if (target is null)
        {
            await ViewModel.DialogService.ShowMessageAsync(
                "Semantic Usage Graph",
                "Select an asset in the Asset List first to query its semantic usage graph.");
            return;
        }

        GlobalSearchDialog dialog = EnsureGlobalSearchDialog();
        dialog.ViewModel.ConfigureGraphUsageForAsset(target.UniqueId, target.AssetType, target.Name);
        ShowOrActivateGlobalSearchDialog(dialog);
        await dialog.ViewModel.ExecuteQueryCommand.ExecuteAsync();
    }

    private GlobalSearchDialog EnsureGlobalSearchDialog()
    {
        GlobalSearchSessionPlan plan = OperationCoordinator.PrepareGlobalSearchSession(
            hasActiveDialog: _activeGlobalSearchDialog is not null,
            assetsManager: assetsManager,
            sqliteCache: _sqliteCache,
            folderPath: GetCurrentCacheFolderPath(),
            currentScanResult: currentScanResult);

        if (plan.ReuseExisting && _activeGlobalSearchDialog is not null)
        {
            return _activeGlobalSearchDialog;
        }

        if (_activeGlobalSearchDialog is not null)
        {
            try
            {
                _activeGlobalSearchDialog.Close();
            }
            catch
            {
            }

            _activeGlobalSearchDialog = null;
        }

        GlobalSearchDialogViewModel vm = plan.ViewModel!;
        var dialog = new GlobalSearchDialog(vm);

        void OnNavigateResult(GlobalSearchResultItem item)
        {
            OperationCoordinator.UiDispatcher.Post(() =>
            {
                AsyncTaskObserver.Observe(NavigateFromAnalysisResultAsync(item), "navigate-from-analysis-result");
            });
        }

        void OnDialogClosed(object? sender, EventArgs args)
        {
            vm.NavigateToResultRequested -= OnNavigateResult;
            dialog.Closed -= OnDialogClosed;
            if (ReferenceEquals(_activeGlobalSearchDialog, dialog))
            {
                _activeGlobalSearchDialog = null;
                OperationCoordinator.ClearGlobalSearchContext();
            }
        }

        vm.NavigateToResultRequested += OnNavigateResult;
        dialog.Closed += OnDialogClosed;

        _activeGlobalSearchDialog = dialog;
        return dialog;
    }

    private void ShowOrActivateGlobalSearchDialog(GlobalSearchDialog dialog)
    {
        if (!dialog.IsVisible)
        {
            if (IsVisible)
            {
                dialog.Show(this);
            }
            else
            {
                dialog.Show();
            }
        }
        else
        {
            dialog.Activate();
        }
    }

    private async Task NavigateFromAnalysisResultAsync(GlobalSearchResultItem item)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        AssetReferenceItem? referenceItem = OperationCoordinator.BuildNavigationReferenceItem(item);
        if (referenceItem is null)
        {
            return;
        }

        await NavigateToReferencedAssetCoreAsync(referenceItem, recordHistory: true);
    }
}
