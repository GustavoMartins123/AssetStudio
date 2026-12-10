using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Input.Platform;

namespace AssetStudio.Avalonia;

public partial class UnreadableFilesWindow : Window
{
    private readonly Func<string, Task> _copyToClipboard;

    public UnreadableFilesWindow()
        : this(new UnreadableFilesViewModel())
    {
    }

    public UnreadableFilesWindow(UnreadableFilesViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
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
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
        {
            await clipboard.SetTextAsync(text);
        }
    }
}
