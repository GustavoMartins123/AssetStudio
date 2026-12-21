using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;

namespace AssetStudio.Avalonia;

public partial class UnexpectedErrorWindow : Window
{
    private readonly IDialogService _dialogService;
    private readonly IClipboardService _clipboardService;
    private readonly IProcessLauncher _processLauncher;
    private readonly Func<string, Task> _copyToClipboard;
    private readonly Func<string, Task<string?>> _pickSaveReportPath;
    private readonly Action<string> _openFile;

    public UnexpectedErrorWindow()
        : this(
            App.TryGetCompositionRoot()?.UnexpectedErrors.Errors
                ?? new UnexpectedErrorViewModel(UnexpectedErrorEnvironment.Current(), Array.Empty<string>()),
            dialogService: null,
            clipboardService: null,
            processLauncher: App.TryGetCompositionRoot()?.ProcessLauncher,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal UnexpectedErrorWindow(ApplicationCompositionRoot compositionRoot, UnexpectedErrorViewModel? viewModel)
        : this(
            viewModel ?? (compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot))).UnexpectedErrors.Errors,
            dialogService: null,
            clipboardService: null,
            processLauncher: (compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot))).ProcessLauncher,
            compositionRoot: compositionRoot)
    {
    }

    public UnexpectedErrorWindow(UnexpectedErrorViewModel viewModel)
        : this(
            viewModel,
            dialogService: null,
            clipboardService: null,
            processLauncher: App.TryGetCompositionRoot()?.ProcessLauncher,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal UnexpectedErrorWindow(
        UnexpectedErrorViewModel viewModel,
        IDialogService? dialogService,
        IClipboardService? clipboardService = null,
        IProcessLauncher? processLauncher = null)
        : this(viewModel, dialogService, clipboardService, processLauncher, compositionRoot: null)
    {
    }

    private UnexpectedErrorWindow(
        UnexpectedErrorViewModel viewModel,
        IDialogService? dialogService,
        IClipboardService? clipboardService,
        IProcessLauncher? processLauncher,
        ApplicationCompositionRoot? compositionRoot)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _dialogService = dialogService ?? compositionRoot?.CreateDialogService(this) ?? new AvaloniaDialogService(this);
        _clipboardService = clipboardService ?? compositionRoot?.CreateClipboardService(this) ?? new AvaloniaClipboardService(() => this);
        _processLauncher = processLauncher ?? SystemProcessLauncher.Instance;
        InitializeComponent();

        _copyToClipboard = CopyTextToClipboardAsync;
        _pickSaveReportPath = PickSaveReportFilePathAsync;
        _openFile = OpenFileWithShell;
        AttachHandlers(ViewModel, _copyToClipboard, _pickSaveReportPath, _openFile, OnRequestClose);

        DataContext = ViewModel;
    }

    public UnexpectedErrorViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        DetachHandlers(ViewModel, _copyToClipboard, _pickSaveReportPath, _openFile, OnRequestClose);
        base.OnClosed(e);
    }

    internal static void AttachHandlers(
        UnexpectedErrorViewModel viewModel,
        Func<string, Task> copyToClipboard,
        Func<string, Task<string?>> pickSaveReportPath,
        Action<string> openFile,
        Action onRequestClose)
    {
        viewModel.CopyToClipboardAsync ??= copyToClipboard;
        viewModel.PickSaveReportPathAsync ??= pickSaveReportPath;
        viewModel.OpenFile ??= openFile;
        viewModel.RequestClose += onRequestClose;
    }

    internal static void DetachHandlers(
        UnexpectedErrorViewModel viewModel,
        Func<string, Task> copyToClipboard,
        Func<string, Task<string?>> pickSaveReportPath,
        Action<string> openFile,
        Action onRequestClose)
    {
        viewModel.RequestClose -= onRequestClose;
        if (ReferenceEquals(viewModel.CopyToClipboardAsync, copyToClipboard))
        {
            viewModel.CopyToClipboardAsync = null;
        }

        if (ReferenceEquals(viewModel.PickSaveReportPathAsync, pickSaveReportPath))
        {
            viewModel.PickSaveReportPathAsync = null;
        }

        if (ReferenceEquals(viewModel.OpenFile, openFile))
        {
            viewModel.OpenFile = null;
        }
    }

    internal static void OpenLogWithLauncher(IProcessLauncher processLauncher, string path)
    {
        processLauncher.OpenFileWithDefaultApp(path);
    }

    private void OnRequestClose()
    {
        Close();
    }

    private async Task CopyTextToClipboardAsync(string text)
    {
        await _clipboardService.SetTextAsync(text);
    }

    private Task<string?> PickSaveReportFilePathAsync(string suggestedFileName)
    {
        return _dialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: "Save Sanitized Diagnostic Report",
            suggestedFileName: suggestedFileName,
            defaultExtension: "json",
            showOverwritePrompt: true,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("JSON diagnostic report (.json)", "*.json"),
                new FileTypeFilterSpec("Plain text report (.txt)", "*.txt")
            }));
    }

    private void OpenFileWithShell(string path)
    {
        OpenLogWithLauncher(_processLauncher, path);
    }
}
