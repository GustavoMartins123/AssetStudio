#nullable enable
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal async Task OpenStructuredEditWorkbenchCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        string? containerPath = null;
        long? targetPathId = null;
        string? serializedFileName = null;

        var selectedAssets = GetSelectedAssets();
        AssetItem? selected = selectedAssets.Count > 0
            ? selectedAssets[0]
            : AssetListDataGrid?.SelectedItem as AssetItem;

        if (selected != null)
        {
            targetPathId = selected.PathID;
            serializedFileName = selected.SourceFile?.fileName ?? selected.Handle?.SerializedFileName;

            string? candidate = ResolveEditableSourceFilePath(selected);
            if ((string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
                && !string.IsNullOrWhiteSpace(serializedFileName))
            {
                string? diskPath = ResolveSceneDependencyDiskPath(serializedFileName);
                if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                {
                    candidate = diskPath;
                }
            }

            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                containerPath = candidate;
            }
        }

        var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: containerPath,
            initialTargetPathId: targetPathId,
            initialSerializedFileName: serializedFileName);

        if (!string.IsNullOrWhiteSpace(containerPath))
        {
            vm.ProbeContainer();
        }
        else
        {
            vm.RefreshJournals();
        }

        var window = new StructuredEditWorkbenchWindow(vm);

        if (IsVisible)
        {
            await window.ShowDialog(this);
        }
        else
        {
            window.Show();
        }
    }
}
