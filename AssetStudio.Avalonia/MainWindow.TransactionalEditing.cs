#nullable enable
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal async Task OpenStructuredEditWorkbenchCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed) return;

        var target = _editingCoordinator.ResolveStructuredEditWorkbenchTarget(
            GetSelectedAssets(),
            AssetListDataGrid?.SelectedItem as AssetItem,
            ResolveEditableSourceFilePath,
            ResolveSceneDependencyDiskPath);

        var window = new StructuredEditWorkbenchWindow(_editingCoordinator.CreateStructuredEditWorkbenchViewModel(target));
        if (IsVisible) await window.ShowDialog(this);
        else window.Show();
    }
}
