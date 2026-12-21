#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;

namespace AssetStudio.Avalonia;

public sealed partial class StructuredEditWorkbenchWindow : Window
{
    private readonly IDialogService _dialogService;
    private readonly IProcessLauncher _processLauncher;

    public StructuredEditWorkbenchWindow()
        : this(
            new StructuredEditWorkbenchViewModel(),
            dialogService: null,
            processLauncher: App.TryGetCompositionRoot()?.ProcessLauncher,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal StructuredEditWorkbenchWindow(
        ApplicationCompositionRoot compositionRoot,
        StructuredEditWorkbenchViewModel? viewModel)
        : this(
            viewModel ?? new StructuredEditWorkbenchViewModel(),
            dialogService: null,
            processLauncher: (compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot))).ProcessLauncher,
            compositionRoot: compositionRoot)
    {
    }

    public StructuredEditWorkbenchWindow(StructuredEditWorkbenchViewModel viewModel)
        : this(
            viewModel,
            dialogService: null,
            processLauncher: App.TryGetCompositionRoot()?.ProcessLauncher,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal StructuredEditWorkbenchWindow(
        StructuredEditWorkbenchViewModel viewModel,
        IDialogService? dialogService,
        IProcessLauncher? processLauncher = null)
        : this(viewModel, dialogService, processLauncher, compositionRoot: null)
    {
    }

    private StructuredEditWorkbenchWindow(
        StructuredEditWorkbenchViewModel viewModel,
        IDialogService? dialogService,
        IProcessLauncher? processLauncher,
        ApplicationCompositionRoot? compositionRoot)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _dialogService = dialogService ?? compositionRoot?.CreateDialogService(this) ?? new AvaloniaDialogService(this);
        _processLauncher = processLauncher ?? SystemProcessLauncher.Instance;
        InitializeComponent();
        DataContext = ViewModel;

        ViewModel.PickContainerFileAsync = PickContainerFileAsync;
        ViewModel.PickOutputCopyFileAsync = PickOutputCopyFileAsync;
        ViewModel.PickJournalDirectoryAsync = PickJournalDirectoryAsync;
        ViewModel.OpenFolderInShell = OpenFolderInShell;
        ViewModel.RequestClose += OnRequestClose;
    }

    public StructuredEditWorkbenchViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.PickContainerFileAsync = null;
        ViewModel.PickOutputCopyFileAsync = null;
        ViewModel.PickJournalDirectoryAsync = null;
        ViewModel.OpenFolderInShell = null;
        ViewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnRequestClose()
    {
        Close();
    }

    private async Task<string?> PickContainerFileAsync()
    {
        var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: "Select Unity SerializedFile or UnityFS Bundle",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Unity Assets & Bundles", "*.assets", "*.bundle", "*.unity3d", "*.ab", "*.asset", "*"),
                new FileTypeFilterSpec("All Files", "*")
            }));

        return files.Count > 0 ? files[0] : null;
    }

    private Task<string?> PickOutputCopyFileAsync(string? currentOutputPath)
    {
        string? suggestedDir = !string.IsNullOrWhiteSpace(currentOutputPath)
            ? Path.GetDirectoryName(currentOutputPath)
            : (!string.IsNullOrWhiteSpace(ViewModel.ContainerFilePath)
                ? Path.GetDirectoryName(ViewModel.ContainerFilePath)
                : null);

        string suggestedName = !string.IsNullOrWhiteSpace(currentOutputPath)
            ? Path.GetFileName(currentOutputPath)
            : "edited_container";

        return _dialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: "Choose Destination for Verified Edited Copy",
            suggestedFileName: suggestedName,
            suggestedStartDirectory: suggestedDir,
            showOverwritePrompt: true));
    }

    private Task<string?> PickJournalDirectoryAsync(string? currentDirectory)
    {
        return _dialogService.PickOpenFolderAsync(new FolderPickerRequest(
            title: "Select Transaction Journal Directory",
            allowMultiple: false,
            suggestedStartDirectory: currentDirectory));
    }

    private void OpenFolderInShell(string path)
    {
        _processLauncher.OpenPathInExplorer(path);
    }
}
