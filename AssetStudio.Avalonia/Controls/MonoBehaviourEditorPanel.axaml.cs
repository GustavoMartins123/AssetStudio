#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace AssetStudio.Avalonia.Controls;

public sealed partial class MonoBehaviourEditorPanel : UserControl
{
    public MonoBehaviourEditorPanel()
    {
        InitializeComponent();
    }

    private MonoBehaviourEditorViewModel? ViewModel => DataContext as MonoBehaviourEditorViewModel;

    private async void OnImportJsonClicked(object? sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        var topLevel = TopLevel.GetTopLevel(this);
        if (vm == null || topLevel == null)
        {
            return;
        }

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Import Field Patch (.json / .txt) for '{vm.AssetName}'",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Patch Files (JSON / key=value)") { Patterns = new[] { "*.json", "*.txt", "*.cfg", "*.ini" } },
                    FilePickerFileTypes.All
                }
            });

            if (files == null || files.Count == 0)
            {
                return;
            }

            string path = files[0].Path.LocalPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                var (applied, unmatched) = vm.ApplyPatchesFromFile(path);
                if (unmatched.Count > 0)
                {
                    string preview = string.Join(", ", unmatched.Count <= 8 ? unmatched : unmatched.Take(8));
                    if (unmatched.Count > 8)
                    {
                        preview += $" (+{unmatched.Count - 8} more)";
                    }

                    await ShowPanelMessageAsync(
                        "Import MonoBehaviour Patch",
                        $"Applied {applied} field patch(es).\n\n" +
                        $"{unmatched.Count} field path(s) in the patch file were not found in this MonoBehaviour:\n{preview}");
                }
            }
        }
        catch (Exception ex)
        {
            await ShowPanelMessageAsync(
                "Import MonoBehaviour Patch",
                $"Failed to import MonoBehaviour patch:\n\n{ex.Message}");
        }
    }

    private async void OnExportJsonClicked(object? sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        var topLevel = TopLevel.GetTopLevel(this);
        if (vm == null || topLevel == null)
        {
            return;
        }

        try
        {
            string safeName = AssetExportHelper.FixFileName(vm.AssetName);
            if (string.IsNullOrWhiteSpace(safeName))
            {
                safeName = "monobehaviour";
            }

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export MonoBehaviour Patch JSON",
                SuggestedFileName = $"{safeName}_patch.json",
                DefaultExtension = "json",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("MonoBehaviour Patch JSON") { Patterns = new[] { "*.json" } },
                    FilePickerFileTypes.All
                }
            });

            if (file == null)
            {
                return;
            }

            string path = file.Path.LocalPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                vm.ExportPatchesToJsonFile(path);
            }
        }
        catch (Exception ex)
        {
            await ShowPanelMessageAsync(
                "Export MonoBehaviour Patch JSON",
                $"Failed to export MonoBehaviour patch JSON:\n\n{ex.Message}");
        }
    }

    private async Task ShowPanelMessageAsync(string title, string message)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            var boxVm = MessageBoxViewModel.CreateOk(message, title);
            await MessageBox.ShowDialogAsync(owner, boxVm);
        }
    }
}
