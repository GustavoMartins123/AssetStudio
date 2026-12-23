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

        InspectorTreeListBox.AddHandler(PointerPressedEvent, OnTreeListPointerPressed, handledEventsToo: true);
        InspectorTreeListBox.AddHandler(KeyDownEvent, OnTreeListKeyDown, handledEventsToo: false);
    }

    public StructuredInspectorViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        InspectorTreeListBox.RemoveHandler(PointerPressedEvent, OnTreeListPointerPressed);
        InspectorTreeListBox.RemoveHandler(KeyDownEvent, OnTreeListKeyDown);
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

    private void OnTreeListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            return;
        }

        if (e.Source is global::Avalonia.Visual visual)
        {
            var listBoxItem = visual.FindAncestorOfType<ListBoxItem>();
            if (listBoxItem?.DataContext is StructuredInspectorNodeViewModel nodeVm)
            {
                ViewModel.SelectedNode = nodeVm;
            }
        }
    }

    private void OnTreeListKeyDown(object? sender, KeyEventArgs e)
    {
        var selected = ViewModel.SelectedNode;
        if (selected == null)
        {
            return;
        }

        var flat = ViewModel.VisibleFlatNodes;
        int index = flat.IndexOf(selected);
        if (index < 0)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Right:
                if (selected.IsLoadMoreRow)
                {
                    ViewModel.LoadMoreChildren(selected);
                    e.Handled = true;
                }
                else if (selected.HasChildren && !selected.IsExpanded)
                {
                    selected.IsExpanded = true;
                    e.Handled = true;
                }
                else if (selected.HasChildren && selected.IsExpanded && index + 1 < flat.Count && flat[index + 1].Depth > selected.Depth)
                {
                    var child = flat[index + 1];
                    ViewModel.SelectedNode = child;
                    InspectorTreeListBox.ScrollIntoView(child);
                    e.Handled = true;
                }
                break;

            case Key.Left:
                if (!selected.IsLoadMoreRow && selected.HasChildren && selected.IsExpanded)
                {
                    selected.IsExpanded = false;
                    e.Handled = true;
                }
                else if (selected.Depth > 0)
                {
                    int targetDepth = selected.Depth - 1;
                    for (int i = index - 1; i >= 0; i--)
                    {
                        if (flat[i].Depth == targetDepth)
                        {
                            var parent = flat[i];
                            ViewModel.SelectedNode = parent;
                            InspectorTreeListBox.ScrollIntoView(parent);
                            e.Handled = true;
                            break;
                        }
                    }
                }
                break;

            case Key.Enter:
                if (selected.IsLoadMoreRow)
                {
                    ViewModel.LoadMoreChildren(selected);
                    e.Handled = true;
                }
                break;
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
