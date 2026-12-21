using System;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;

namespace AssetStudio.Avalonia;

public sealed partial class BuildDiffDialog : Window
{
    private readonly IDialogService _dialogService;

    public BuildDiffDialog()
        : this(new BuildDiffDialogViewModel(), dialogService: null, compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal BuildDiffDialog(ApplicationCompositionRoot compositionRoot, BuildDiffDialogViewModel? viewModel)
        : this(
            viewModel ?? new BuildDiffDialogViewModel(),
            dialogService: null,
            compositionRoot: compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot)))
    {
    }

    public BuildDiffDialog(BuildDiffDialogViewModel viewModel)
        : this(viewModel, dialogService: null, compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal BuildDiffDialog(BuildDiffDialogViewModel viewModel, IDialogService? dialogService)
        : this(viewModel, dialogService, compositionRoot: null)
    {
    }

    private BuildDiffDialog(
        BuildDiffDialogViewModel viewModel,
        IDialogService? dialogService,
        ApplicationCompositionRoot? compositionRoot)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _dialogService = dialogService ?? compositionRoot?.CreateDialogService(this) ?? new AvaloniaDialogService(this);
        InitializeComponent();
        DataContext = ViewModel;

        ViewModel.PickFolderAsync = PickFolderAsync;
        ViewModel.PickInputFileAsync = PickSnapshotAsync;
        ViewModel.PickExportFileAsync = PickExportFileAsync;
        ViewModel.RequestClose += OnRequestClose;
    }

    public BuildDiffDialogViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.PickFolderAsync = null;
        ViewModel.PickInputFileAsync = null;
        ViewModel.PickExportFileAsync = null;
        ViewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnRequestClose()
    {
        Close();
    }

    private Task<string?> PickFolderAsync(string side, string suggestedPath)
    {
        return _dialogService.PickOpenFolderAsync(new FolderPickerRequest(
            title: $"Select {side} Build Folder",
            allowMultiple: false,
            suggestedStartDirectory: ResolveStartDirectory(suggestedPath)));
    }

    private async Task<string?> PickSnapshotAsync(string side, string suggestedPath)
    {
        var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select {side} Build Snapshot",
            allowMultiple: false,
            suggestedStartDirectory: ResolveStartDirectory(suggestedPath),
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Build Snapshot (JSON)", "*.json")
            }));

        return files.Count > 0 ? files[0] : null;
    }

    private Task<string?> PickExportFileAsync(string suggestedFileName, string extension)
    {
        var cleanExt = (extension ?? string.Empty).Trim().TrimStart('.');
        var fileType = string.Equals(cleanExt, "json", StringComparison.OrdinalIgnoreCase)
            ? new FileTypeFilterSpec("JSON Report", "*.json")
            : new FileTypeFilterSpec("CSV Report", "*.csv");

        return _dialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: $"Export Build Diff ({cleanExt.ToUpperInvariant()})",
            suggestedFileName: suggestedFileName,
            defaultExtension: cleanExt,
            showOverwritePrompt: true,
            fileTypeFilters: new[] { fileType }));
    }

    private static string? ResolveStartDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var absolute = Path.GetFullPath(path);
            var directory = File.Exists(absolute) ? Path.GetDirectoryName(absolute) : absolute;
            return directory != null && Directory.Exists(directory) ? directory : null;
        }
        catch
        {
            return null;
        }
    }
}
