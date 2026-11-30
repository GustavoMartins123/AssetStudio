#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace AssetStudio.Avalonia.Controls;

public sealed partial class MeshEditorPanel : UserControl
{
    public MeshEditorPanel()
    {
        InitializeComponent();
    }

    private MeshEditorViewModel? ViewModel => DataContext as MeshEditorViewModel;

    private async void OnChooseReplacementMeshClicked(object? sender, RoutedEventArgs e)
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
                Title = $"Choose Replacement Mesh (.glb / .gltf) for '{vm.AssetName}'",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("glTF 2.0 Meshes") { Patterns = new[] { "*.glb", "*.gltf" } },
                    FilePickerFileTypes.All
                }
            });

            if (files == null || files.Count == 0)
            {
                return;
            }

            string filePath = files[0].Path.LocalPath;
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return;
            }

            vm.StatusText = $"Importing '{Path.GetFileName(filePath)}'...";
            var spec = await Task.Run(() => GltfMeshImporter.LoadFromFile(filePath));
            vm.SetReplacementMesh(filePath, spec);
        }
        catch (Exception ex)
        {
            vm.SetValidationError(ex.Message);
        }
    }
}
