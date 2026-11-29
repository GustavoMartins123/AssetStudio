#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public sealed partial class ModdingHubWindow : Window
{
    public ModdingHubWindow()
        : this(new ModdingHubViewModel())
    {
    }

    public ModdingHubWindow(ModdingHubViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = ViewModel;

        ViewModel.PickModPackageAsync = PickModPackageAsync;
        ViewModel.PickMultipleModPackagesAsync = PickMultipleModPackagesAsync;
        ViewModel.PickFolderAsync = PickFolderAsync;
        ViewModel.ConfirmActionAsync = ConfirmActionAsync;
        ViewModel.ShowMessageAsync = ShowMessageAsync;
        ViewModel.ShowErrorAsync = ShowErrorAsync;
        ViewModel.OpenFolderInShell = OpenFolderInShell;
        ViewModel.DispatchToUi = action => Dispatcher.UIThread.Post(action);
        ViewModel.RequestClose += OnRequestClose;
    }

    public ModdingHubViewModel ViewModel { get; }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        try
        {
            if (ViewModel.VerifyAllInstallsCommand.CanExecute(null))
            {
                await ViewModel.VerifyAllInstallsCommand.ExecuteAsync();
            }
        }
        catch
        {
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.PickModPackageAsync = null;
        ViewModel.PickMultipleModPackagesAsync = null;
        ViewModel.PickFolderAsync = null;
        ViewModel.ConfirmActionAsync = null;
        ViewModel.ShowMessageAsync = null;
        ViewModel.ShowErrorAsync = null;
        ViewModel.OpenFolderInShell = null;
        ViewModel.DispatchToUi = null;
        ViewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnRequestClose()
    {
        Close();
    }

    private async Task<string?> PickModPackageAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select Mod Patch Package (.asmod / .zip)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("AssetStudio Mod Package") { Patterns = new[] { "*.asmod", "*.zip" } },
                FilePickerFileTypes.All
            }
        });

        return files != null && files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    private async Task<IReadOnlyList<string>> PickMultipleModPackagesAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return Array.Empty<string>();
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select Two or More Mod Patch Packages (.asmod / .zip) to Check Conflicts",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("AssetStudio Mod Package") { Patterns = new[] { "*.asmod", "*.zip" } },
                FilePickerFileTypes.All
            }
        });

        if (files == null || files.Count == 0)
        {
            return Array.Empty<string>();
        }

        return files
            .Select(static f => f.Path.LocalPath)
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .ToArray();
    }

    private async Task<string?> PickFolderAsync(string title, string? suggestedDirectory)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetStartFolderAsync(topLevel, suggestedDirectory)
        });

        return folders != null && folders.Count > 0 ? folders[0].Path.LocalPath : null;
    }

    private Task<bool> ConfirmActionAsync(string title, string message)
        => MessageBox.ShowConfirmationAsync(this, message, title, confirmLabel: "Confirm", cancelLabel: "Cancel");

    private async Task ShowMessageAsync(string title, string message)
    {
        var vm = MessageBoxViewModel.CreateOk(message, title);
        await MessageBox.ShowDialogAsync(this, vm);
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        var vm = MessageBoxViewModel.CreateOk(message, title);
        await MessageBox.ShowDialogAsync(this, vm);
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
            var absolute = Path.GetFullPath(path).Replace('\\', '/');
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
