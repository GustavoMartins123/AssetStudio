using System;
using System.Diagnostics;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Input.Platform;

namespace AssetStudio.Avalonia;

public partial class UnexpectedErrorWindow : Window
{
    public UnexpectedErrorWindow()
        : this(new UnexpectedErrorViewModel(UnexpectedErrorEnvironment.Current(), Array.Empty<string>()))
    {
    }

    public UnexpectedErrorWindow(UnexpectedErrorViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();

        ViewModel.CopyToClipboardAsync ??= CopyTextToClipboardAsync;
        ViewModel.OpenFile ??= OpenFileWithShell;
        ViewModel.RequestClose += OnRequestClose;

        DataContext = ViewModel;
    }

    public UnexpectedErrorViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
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

    private static void OpenFileWithShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
        }
    }
}
