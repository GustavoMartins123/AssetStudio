#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace AssetStudio.Avalonia;

public sealed partial class StructuredEditWorkbenchWindow : Window
{
    public StructuredEditWorkbenchWindow()
        : this(new StructuredEditWorkbenchViewModel())
    {
    }

    public StructuredEditWorkbenchWindow(StructuredEditWorkbenchViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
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
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select Unity SerializedFile or UnityFS Bundle",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Unity Assets & Bundles")
                {
                    Patterns = new[] { "*.assets", "*.bundle", "*.unity3d", "*.ab", "*.asset", "*" }
                },
                FilePickerFileTypes.All
            }
        });

        return files != null && files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    private async Task<string?> PickOutputCopyFileAsync(string? currentOutputPath)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        string? suggestedDir = !string.IsNullOrWhiteSpace(currentOutputPath)
            ? Path.GetDirectoryName(currentOutputPath)
            : (!string.IsNullOrWhiteSpace(ViewModel.ContainerFilePath)
                ? Path.GetDirectoryName(ViewModel.ContainerFilePath)
                : null);

        string suggestedName = !string.IsNullOrWhiteSpace(currentOutputPath)
            ? Path.GetFileName(currentOutputPath)
            : "edited_container";

        var saved = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Choose Destination for Verified Edited Copy",
            SuggestedFileName = suggestedName,
            SuggestedStartLocation = await TryGetStartFolderAsync(topLevel, suggestedDir),
            ShowOverwritePrompt = true
        });

        return saved?.Path.LocalPath;
    }

    private async Task<string?> PickJournalDirectoryAsync(string? currentDirectory)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Transaction Journal Directory",
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetStartFolderAsync(topLevel, currentDirectory)
        });

        return folders != null && folders.Count > 0 ? folders[0].Path.LocalPath : null;
    }

    private static void OpenFolderInShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private static async Task<IStorageFolder?> TryGetStartFolderAsync(TopLevel topLevel, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return null;
        }

        try
        {
            string absolute = Path.GetFullPath(path).Replace('\\', '/');
            if (!absolute.StartsWith("/", StringComparison.Ordinal))
            {
                absolute = "/" + absolute;
            }

            return await topLevel.StorageProvider.TryGetFolderFromPathAsync(new Uri("file://" + absolute));
        }
        catch
        {
            return null;
        }
    }
}
