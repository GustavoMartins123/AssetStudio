using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private async Task ExportObjectAsync()
    {
        var selected = await ResolveSelectedAssetsForBulkExportAsync();
        if (selected.Count == 0)
        {
            await ViewModel.DialogService.ShowMessageAsync("Export selected object", "Select one or more objects in Scene Hierarchy or Asset List.");
            return;
        }

        var items = selected.Select(item => new ObjectExportItem(item.Name, item.Type,
            new ExportObjectReference(item.SourceFile
                ?? item.Asset?.assetsFile
                ?? throw new InvalidDataException($"Missing serialized file for {item.Name}."), item.PathID))).ToArray();
        var manager = assetsManager;
        var dialog = new ObjectExportDialog(items, manager.assetsFileList);
        var selection = await dialog.ShowDialog<ObjectExportDialogResult?>(this);
        if (selection == null) return;
        string? assemblies = null;
        if (selection.ChooseAssemblies)
        {
            assemblies = await PickLoadFolderDialogAsync("Choose Managed assemblies folder");
            if (assemblies == null) return;
        }

        ExportObjectReference[] Selected(ClassIDType type) =>
            selection.Extras.Where(i => i.Type == type).Select(i => i.Reference).ToArray();
        var options = new ObjectExportOptions
        {
            Assemblies = assemblies,
            Roots = Selected(ClassIDType.GameObject),
            Clips = Selected(ClassIDType.AnimationClip),
            Materials = Selected(ClassIDType.Material),
            Textures = Selected(ClassIDType.Texture2D),
            Dependencies = selection.Dependencies
        };
        await RunObjectExportAsync($"Export {selection.Primary.Name} ({selection.Mode})", ExportOperationMode.Convert,
            (folder, token) => ObjectExportService.Export(manager, selection.Primary.Reference, selection.Mode, folder, options, token));
    }

    private async Task ExtractBundleAsync()
    {
        var files = await PickOpenFilesDialogAsync("Choose bundle to extract", false);
        if (files.Count == 0) return;
        await RunObjectExportAsync("Extract bundle", ExportOperationMode.ExtractBundle,
            (folder, token) => ObjectExportService.ExtractBundle(files.Single(), folder, token));
    }

    private async Task RunObjectExportAsync(string title, ExportOperationMode mode, Action<string, CancellationToken> write)
    {
        var folder = await PickExportFolderDialogAsync(title);
        if (string.IsNullOrWhiteSpace(folder)) return;
        SaveExportFolder(folder);
        var token = ExportState.BeginExport(mode, 1, folder, title);
        StatusStripUpdate(title);
        try
        {
            await Task.Run(() => write(folder, token), token);
            var status = $"Exported to {folder}";
            ExportState.Complete(1, statusText: status);
            StatusStripUpdate(status);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ExportState.Complete(0, statusText: "Export cancelled.", wasCancelled: true);
            StatusStripUpdate("Export cancelled.");
        }
        catch (Exception ex)
        {
            ExportState.Fail(ex.Message);
            StatusStripUpdate(ex.Message);
            await ViewModel.DialogService.ShowErrorAsync(title, ex.Message);
        }
    }
}
