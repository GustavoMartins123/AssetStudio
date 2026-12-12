using System;
using System.Diagnostics;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace AssetStudio.Avalonia;

public partial class UnexpectedErrorWindow : Window
{
    private readonly Func<string, Task> _copyToClipboard;
    private readonly Func<string, Task<string?>> _pickSaveReportPath;

    public UnexpectedErrorWindow()
        : this(new UnexpectedErrorViewModel(UnexpectedErrorEnvironment.Current(), Array.Empty<string>()))
    {
    }

    public UnexpectedErrorWindow(UnexpectedErrorViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();

        _copyToClipboard = CopyTextToClipboardAsync;
        _pickSaveReportPath = PickSaveReportFilePathAsync;
        ViewModel.CopyToClipboardAsync ??= _copyToClipboard;
        ViewModel.PickSaveReportPathAsync ??= _pickSaveReportPath;
        ViewModel.OpenFile ??= OpenFileWithShell;
        ViewModel.RequestClose += OnRequestClose;

        DataContext = ViewModel;
    }

    public UnexpectedErrorViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        if (ReferenceEquals(ViewModel.CopyToClipboardAsync, _copyToClipboard))
        {
            ViewModel.CopyToClipboardAsync = null;
        }

        if (ReferenceEquals(ViewModel.PickSaveReportPathAsync, _pickSaveReportPath))
        {
            ViewModel.PickSaveReportPathAsync = null;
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

    private async Task<string?> PickSaveReportFilePathAsync(string suggestedFileName)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Sanitized Diagnostic Report",
            SuggestedFileName = suggestedFileName,
            DefaultExtension = "json",
            ShowOverwritePrompt = true,
            FileTypeChoices = new[]
            {
                new FilePickerFileType("JSON diagnostic report (.json)") { Patterns = new[] { "*.json" } },
                new FilePickerFileType("Plain text report (.txt)") { Patterns = new[] { "*.txt" } }
            }
        });

        return file?.Path.LocalPath;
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
