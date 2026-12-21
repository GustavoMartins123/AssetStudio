using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;

namespace AssetStudio.Avalonia;

public partial class UnreadableFilesWindow : Window
{
    private readonly IClipboardService _clipboardService;
    private readonly Func<string, Task> _copyToClipboard;

    public UnreadableFilesWindow()
        : this(new UnreadableFilesViewModel(), clipboardService: null, compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal UnreadableFilesWindow(ApplicationCompositionRoot compositionRoot, UnreadableFilesViewModel? viewModel)
        : this(
            viewModel ?? new UnreadableFilesViewModel(),
            clipboardService: null,
            compositionRoot: compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot)))
    {
    }

    public UnreadableFilesWindow(UnreadableFilesViewModel viewModel)
        : this(viewModel, clipboardService: null, compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal UnreadableFilesWindow(UnreadableFilesViewModel viewModel, IClipboardService? clipboardService)
        : this(viewModel, clipboardService, compositionRoot: null)
    {
    }

    private UnreadableFilesWindow(
        UnreadableFilesViewModel viewModel,
        IClipboardService? clipboardService,
        ApplicationCompositionRoot? compositionRoot)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _clipboardService = clipboardService ?? compositionRoot?.CreateClipboardService(this) ?? new AvaloniaClipboardService(() => this);
        InitializeComponent();

        _copyToClipboard = CopyTextToClipboardAsync;
        ViewModel.CopyToClipboardAsync ??= _copyToClipboard;
        ViewModel.RequestClose += OnRequestClose;

        DataContext = ViewModel;
    }

    public UnreadableFilesViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        if (ReferenceEquals(ViewModel.CopyToClipboardAsync, _copyToClipboard))
        {
            ViewModel.CopyToClipboardAsync = null;
        }

        base.OnClosed(e);
    }

    private void OnRequestClose()
    {
        Close();
    }

    private async Task CopyTextToClipboardAsync(string text)
    {
        await _clipboardService.SetTextAsync(text);
    }
}
