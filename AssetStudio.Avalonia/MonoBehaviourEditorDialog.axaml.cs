#nullable enable
using System;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace AssetStudio.Avalonia;

public sealed partial class MonoBehaviourEditorDialog : Window
{
    public MonoBehaviourEditorDialog()
        : this(new MonoBehaviourEditorViewModel(
            assetName: "MonoBehaviour",
            scriptOrClassName: "MonoBehaviour",
            pathId: 0,
            extraction: new MonoBehaviourFieldExtractionResult(Array.Empty<MonoBehaviourExtractedField>(), 0, false)))
    {
    }

    public MonoBehaviourEditorDialog(MonoBehaviourEditorViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = ViewModel;
        ViewModel.RequestClose += OnRequestClose;
    }

    public MonoBehaviourEditorViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        base.OnClosed(e);
    }

    private void OnRequestClose(bool confirmed)
    {
        Close(confirmed);
    }

    private async void OnImportPatchClicked(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return;
        }

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Import Field Patch (.json / .txt) for '{ViewModel.AssetName}'",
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
                var (applied, unmatched) = ViewModel.ApplyPatchesFromFile(path);
                if (unmatched.Count > 0)
                {
                    string preview = string.Join(", ", unmatched.Count <= 8 ? unmatched : System.Linq.Enumerable.Take(unmatched, 8));
                    if (unmatched.Count > 8)
                    {
                        preview += $" (+{unmatched.Count - 8} more)";
                    }
                    var vm = MessageBoxViewModel.CreateOk(
                        $"Applied {applied} field patch(es).\n\n" +
                        $"{unmatched.Count} field path(s) in the patch file were not found in this MonoBehaviour:\n{preview}",
                        "Import MonoBehaviour Patch");
                    await MessageBox.ShowDialogAsync(this, vm);
                }
            }
        }
        catch (Exception ex)
        {
            var vm = MessageBoxViewModel.CreateOk($"Failed to import MonoBehaviour patch:\n\n{ex.Message}", "Import MonoBehaviour Patch");
            await MessageBox.ShowDialogAsync(this, vm);
        }
    }

    private async void OnExportJsonClicked(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return;
        }

        try
        {
            string safeName = AssetExportHelper.FixFileName(ViewModel.AssetName);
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
                ViewModel.ExportPatchesToJsonFile(path);
            }
        }
        catch (Exception ex)
        {
            var vm = MessageBoxViewModel.CreateOk($"Failed to export MonoBehaviour patch JSON:\n\n{ex.Message}", "Export MonoBehaviour Patch JSON");
            await MessageBox.ShowDialogAsync(this, vm);
        }
    }
}
