#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace AssetStudio.Avalonia;

public sealed partial class StructuredInspectorWindow : Window
{
    public StructuredInspectorWindow()
        : this(new StructuredInspectorViewModel())
    {
    }

    public StructuredInspectorWindow(StructuredInspectorViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = ViewModel;

        ViewModel.CopyTextAsync ??= CopyTextToClipboardAsync;
        ViewModel.PickSaveFileAsync ??= PickSaveFileAsync;
        ViewModel.ShowErrorAsync ??= ShowErrorAsync;
        ViewModel.RequestClose += OnRequestClose;

        InspectorTreeView.AddHandler(PointerPressedEvent, OnTreeViewPointerPressed, handledEventsToo: true);
    }

    public StructuredInspectorViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        InspectorTreeView.RemoveHandler(PointerPressedEvent, OnTreeViewPointerPressed);
        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.CopyTextAsync = null;
        ViewModel.PickSaveFileAsync = null;
        ViewModel.ShowErrorAsync = null;
        ViewModel.NavigateToPPtrAsync = null;
        ViewModel.OpenWorkbenchAsync = null;
        ViewModel.InspectReferenceAsync = null;
        ViewModel.RevealReferenceInMainWindowAsync = null;
        ViewModel.LivePreviewChangedAsync = null;
        ViewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnRequestClose()
    {
        Close();
    }

    private void OnTreeViewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            return;
        }

        if (e.Source is global::Avalonia.Visual visual)
        {
            var treeViewItem = visual.FindAncestorOfType<TreeViewItem>();
            if (treeViewItem?.DataContext is StructuredInspectorNodeViewModel nodeVm)
            {
                ViewModel.SelectedNode = nodeVm;
            }
        }
    }

    private async Task<bool> CopyTextToClipboardAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            return false;
        }

        await clipboard.SetTextAsync(text ?? string.Empty);
        return true;
    }

    private async Task<string?> PickSaveFileAsync(
        string title,
        string suggestedFileName,
        string filterLabel,
        string filterPattern)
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
            FileTypeChoices = new[]
            {
                new FilePickerFileType(filterLabel) { Patterns = new[] { filterPattern } },
                FilePickerFileTypes.All
            }
        });

        return file?.Path.LocalPath;
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        var vm = MessageBoxViewModel.CreateOk(message, title);
        await MessageBox.ShowDialogAsync(this, vm);
    }
}
