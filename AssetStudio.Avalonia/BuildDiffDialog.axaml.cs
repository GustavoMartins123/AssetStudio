using System;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace AssetStudio.Avalonia;

public sealed partial class BuildDiffDialog : Window
{
    public BuildDiffDialog()
        : this(new BuildDiffDialogViewModel())
    {
    }

    public BuildDiffDialog(BuildDiffDialogViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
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

    private async Task<string?> PickFolderAsync(string side, string suggestedPath)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var options = new FolderPickerOpenOptions
        {
            Title = $"Select {side} Build Folder",
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetStartFolderAsync(topLevel, suggestedPath)
        };

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(options);
        if (folders == null || folders.Count == 0)
        {
            return null;
        }

        return folders[0].Path.LocalPath;
    }

    private async Task<string?> PickSnapshotAsync(string side, string suggestedPath)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Select {side} Build Snapshot",
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("Build Snapshot (JSON)") { Patterns = new[] { "*.json" } } },
            SuggestedStartLocation = await TryGetStartFolderAsync(topLevel, suggestedPath)
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickExportFileAsync(string suggestedFileName, string extension)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var cleanExt = (extension ?? string.Empty).Trim().TrimStart('.');
        var fileType = string.Equals(cleanExt, "json", StringComparison.OrdinalIgnoreCase)
            ? new FilePickerFileType("JSON Report") { Patterns = new[] { "*.json" } }
            : new FilePickerFileType("CSV Report") { Patterns = new[] { "*.csv" } };

        var options = new FilePickerSaveOptions
        {
            Title = $"Export Build Diff ({cleanExt.ToUpperInvariant()})",
            SuggestedFileName = suggestedFileName,
            DefaultExtension = cleanExt,
            ShowOverwritePrompt = true,
            FileTypeChoices = new[] { fileType }
        };

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(options);
        return file?.Path.LocalPath;
    }

    private static async Task<IStorageFolder?> TryGetStartFolderAsync(TopLevel topLevel, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var absolute = Path.GetFullPath(path);
            var directory = File.Exists(absolute) ? Path.GetDirectoryName(absolute) : absolute;
            return directory != null && Directory.Exists(directory)
                ? await topLevel.StorageProvider.TryGetFolderFromPathAsync(new Uri(directory))
                : null;
        }
        catch
        {
            return null;
        }
    }
}
