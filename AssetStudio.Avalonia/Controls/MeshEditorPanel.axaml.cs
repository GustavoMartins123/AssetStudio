#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;

namespace AssetStudio.Avalonia.Controls;

public sealed partial class MeshEditorPanel : UserControl
{
    private MeshEditorViewModel? _boundViewModel;

    public IDialogService? DialogService { get; set; }

    public MeshEditorPanel()
    {
        InitializeComponent();
    }

    private IDialogService ResolveDialogService()
        => DialogService ?? new AvaloniaDialogService(() => TopLevel.GetTopLevel(this) as Window);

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
        var files = await ResolveDialogService().PickOpenFilesAsync(new FilePickerRequest(
            title: title,
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("glTF 2.0 Meshes", "*.glb", "*.gltf"),
                new FileTypeFilterSpec("All Files", "*")
            }));

        return files.Count > 0 ? files[0] : null;
    }
}
