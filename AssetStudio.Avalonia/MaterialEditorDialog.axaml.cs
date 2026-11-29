#nullable enable
using System;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform.Storage;

namespace AssetStudio.Avalonia;

public sealed partial class MaterialEditorDialog : Window
{
    public static readonly IValueConverter PreviewColorToBrushConverter =
        new FuncValueConverter<PreviewRgbaColor, IBrush>(static c =>
            new ImmutableSolidColorBrush(global::Avalonia.Media.Color.FromArgb(c.A, c.R, c.G, c.B)));
    public MaterialEditorDialog()
        : this(new MaterialEditorViewModel(new MaterialEditorSnapshot(
            MaterialName: "Material",
            PathId: 0,
            Colors: Array.Empty<System.Collections.Generic.KeyValuePair<string, Color>>(),
            Floats: Array.Empty<System.Collections.Generic.KeyValuePair<string, float>>(),
            Ints: Array.Empty<System.Collections.Generic.KeyValuePair<string, int>>(),
            Textures: Array.Empty<MaterialEditorTextureSnapshot>(),
            ValidKeywords: Array.Empty<string>(),
            ShaderFileId: 0,
            ShaderPathId: 0,
            CustomRenderQueue: -1,
            EnableInstancingVariants: false,
            DoubleSidedGI: false)))
    {
    }

    public MaterialEditorDialog(MaterialEditorViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = ViewModel;
        ViewModel.RequestClose += OnRequestClose;
    }

    public MaterialEditorViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        base.OnClosed(e);
    }

    private void OnRequestClose(bool confirmed)
    {
        Close(confirmed);
    }

    private async void OnImportJsonClicked(object? sender, RoutedEventArgs e)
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
                Title = $"Import Material Patch JSON for '{ViewModel.MaterialName}'",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Material Patch JSON") { Patterns = new[] { "*.json" } },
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
                ViewModel.ApplySpecFromJsonFile(path);
            }
        }
        catch (Exception ex)
        {
            var vm = MessageBoxViewModel.CreateOk($"Failed to import Material patch JSON:\n\n{ex.Message}", "Import Material Patch JSON");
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
            string safeName = AssetExportHelper.FixFileName(ViewModel.MaterialName);
            if (string.IsNullOrWhiteSpace(safeName))
            {
                safeName = "material";
            }

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export Material Patch JSON",
                SuggestedFileName = $"{safeName}_patch.json",
                DefaultExtension = "json",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("Material Patch JSON") { Patterns = new[] { "*.json" } },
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
                ViewModel.ExportSpecToJsonFile(path);
            }
        }
        catch (Exception ex)
        {
            var vm = MessageBoxViewModel.CreateOk($"Failed to export Material patch JSON:\n\n{ex.Message}", "Export Material Patch JSON");
            await MessageBox.ShowDialogAsync(this, vm);
        }
    }
}
