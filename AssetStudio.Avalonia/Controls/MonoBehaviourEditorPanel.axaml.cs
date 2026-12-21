#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;

namespace AssetStudio.Avalonia.Controls;

public sealed partial class MonoBehaviourEditorPanel : UserControl
{
    private MonoBehaviourEditorViewModel? _boundViewModel;

    public IDialogService? DialogService { get; set; }

    public MonoBehaviourEditorPanel()
    {
        InitializeComponent();
    }

    private IDialogService ResolveDialogService()
        => DialogService ?? new AvaloniaDialogService(() => TopLevel.GetTopLevel(this) as Window);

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
        var files = await ResolveDialogService().PickOpenFilesAsync(new FilePickerRequest(
            title: title,
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Patch Files (JSON / key=value)", "*.json", "*.txt", "*.cfg", "*.ini"),
                new FileTypeFilterSpec("All Files", "*")
            }));

        return files.Count > 0 ? files[0] : null;
    }

    private Task<string?> PickExportJsonFileAsync(string title, string suggestedFileName)
    {
        return ResolveDialogService().PickSaveFileAsync(new SaveFilePickerRequest(
            title: title,
            suggestedFileName: suggestedFileName,
            defaultExtension: "json",
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("MonoBehaviour Patch JSON", "*.json"),
                new FileTypeFilterSpec("All Files", "*")
            }));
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
