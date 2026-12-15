#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace AssetStudio.Avalonia.Controls;

public sealed partial class MeshEditorPanel : UserControl
{
    private MeshEditorViewModel? _boundViewModel;

    public MeshEditorPanel()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        RebindViewModel(DataContext as MeshEditorViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RebindViewModel(DataContext as MeshEditorViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        RebindViewModel(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void RebindViewModel(MeshEditorViewModel? next)
    {
        if (ReferenceEquals(_boundViewModel, next))
        {
            return;
        }

        if (_boundViewModel != null && _boundViewModel.PickReplacementMeshFileAsync == PickReplacementMeshFileAsync)
        {
            _boundViewModel.PickReplacementMeshFileAsync = null;
        }

        _boundViewModel = next;

        if (_boundViewModel != null)
        {
            _boundViewModel.PickReplacementMeshFileAsync ??= PickReplacementMeshFileAsync;
        }
    }

    private async Task<string?> PickReplacementMeshFileAsync(string title)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("glTF 2.0 Meshes") { Patterns = new[] { "*.glb", "*.gltf" } },
                FilePickerFileTypes.All
            }
        });

        return files != null && files.Count > 0 ? files[0].Path.LocalPath : null;
    }
}
