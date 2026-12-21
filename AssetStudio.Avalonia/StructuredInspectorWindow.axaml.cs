#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace AssetStudio.Avalonia;

public sealed partial class StructuredInspectorWindow : Window
{
    private readonly IDialogService _dialogService;
    private readonly IClipboardService _clipboardService;

    public StructuredInspectorWindow()
        : this(
            new StructuredInspectorViewModel(),
            dialogService: null,
            clipboardService: null,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal StructuredInspectorWindow(ApplicationCompositionRoot compositionRoot, StructuredInspectorViewModel? viewModel)
        : this(
            viewModel ?? new StructuredInspectorViewModel(),
            dialogService: null,
            clipboardService: null,
            compositionRoot: compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot)))
    {
    }

    public StructuredInspectorWindow(StructuredInspectorViewModel viewModel)
        : this(
            viewModel,
            dialogService: null,
            clipboardService: null,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal StructuredInspectorWindow(
        StructuredInspectorViewModel viewModel,
        IDialogService? dialogService,
        IClipboardService? clipboardService = null)
        : this(viewModel, dialogService, clipboardService, compositionRoot: null)
    {
    }

    private StructuredInspectorWindow(
        StructuredInspectorViewModel viewModel,
        IDialogService? dialogService,
        IClipboardService? clipboardService,
        ApplicationCompositionRoot? compositionRoot)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _dialogService = dialogService ?? compositionRoot?.CreateDialogService(this) ?? new AvaloniaDialogService(this);
        _clipboardService = clipboardService ?? compositionRoot?.CreateClipboardService(this) ?? new AvaloniaClipboardService(() => this);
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

    private Task<bool> CopyTextToClipboardAsync(string text)
        => _clipboardService.SetTextAsync(text ?? string.Empty);

    private Task<string?> PickSaveFileAsync(
        string title,
        string suggestedFileName,
        string filterLabel,
        string filterPattern)
    {
        return _dialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: title,
            suggestedFileName: suggestedFileName,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec(filterLabel, filterPattern),
                new FileTypeFilterSpec("All Files", "*")
            }));
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        var vm = MessageBoxViewModel.CreateOk(message, title);
        await MessageBox.ShowDialogAsync(this, vm);
    }
}
