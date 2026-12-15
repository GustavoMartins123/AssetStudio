#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace AssetStudio.Avalonia.Controls;

public sealed partial class MonoBehaviourEditorPanel : UserControl
{
    private MonoBehaviourEditorViewModel? _boundViewModel;

    public MonoBehaviourEditorPanel()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        RebindViewModel(DataContext as MonoBehaviourEditorViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RebindViewModel(DataContext as MonoBehaviourEditorViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        RebindViewModel(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void RebindViewModel(MonoBehaviourEditorViewModel? next)
    {
        if (ReferenceEquals(_boundViewModel, next))
        {
            return;
        }

        if (_boundViewModel != null)
        {
            if (_boundViewModel.PickImportPatchFileAsync == PickImportPatchFileAsync)
                _boundViewModel.PickImportPatchFileAsync = null;
            if (_boundViewModel.PickExportJsonFileAsync == PickExportJsonFileAsync)
                _boundViewModel.PickExportJsonFileAsync = null;
            if (_boundViewModel.ShowMessageAsync == ShowPanelMessageAsync)
                _boundViewModel.ShowMessageAsync = null;
        }

        _boundViewModel = next;

        if (_boundViewModel != null)
        {
            _boundViewModel.PickImportPatchFileAsync ??= PickImportPatchFileAsync;
            _boundViewModel.PickExportJsonFileAsync ??= PickExportJsonFileAsync;
            _boundViewModel.ShowMessageAsync ??= ShowPanelMessageAsync;
        }
    }

    private async Task<string?> PickImportPatchFileAsync(string title)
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
                new FilePickerFileType("Patch Files (JSON / key=value)") { Patterns = new[] { "*.json", "*.txt", "*.cfg", "*.ini" } },
                FilePickerFileTypes.All
            }
        });

        return files != null && files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    private async Task<string?> PickExportJsonFileAsync(string title, string suggestedFileName)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = "json",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("MonoBehaviour Patch JSON") { Patterns = new[] { "*.json" } },
                FilePickerFileTypes.All
            }
        });

        return file?.Path.LocalPath;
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
