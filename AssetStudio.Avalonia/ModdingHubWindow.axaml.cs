#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;

namespace AssetStudio.Avalonia;

public sealed partial class ModdingHubWindow : Window
{
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IProcessLauncher _processLauncher;

    public ModdingHubWindow()
        : this(
            App.TryGetCompositionRoot()?.CreateModdingHubViewModel() ?? new ModdingHubViewModel(),
            dialogService: null,
            uiDispatcher: App.TryGetCompositionRoot()?.UiDispatcher,
            processLauncher: App.TryGetCompositionRoot()?.ProcessLauncher,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal ModdingHubWindow(ApplicationCompositionRoot compositionRoot, ModdingHubViewModel? viewModel)
        : this(
            viewModel ?? (compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot))).CreateModdingHubViewModel(),
            dialogService: null,
            uiDispatcher: (compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot))).UiDispatcher,
            processLauncher: compositionRoot.ProcessLauncher,
            compositionRoot: compositionRoot)
    {
    }

    public ModdingHubWindow(ModdingHubViewModel viewModel)
        : this(
            viewModel,
            dialogService: null,
            uiDispatcher: App.TryGetCompositionRoot()?.UiDispatcher,
            processLauncher: App.TryGetCompositionRoot()?.ProcessLauncher,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal ModdingHubWindow(
        ModdingHubViewModel viewModel,
        IDialogService? dialogService,
        IUiDispatcher? uiDispatcher = null,
        IProcessLauncher? processLauncher = null)
        : this(viewModel, dialogService, uiDispatcher, processLauncher, compositionRoot: null)
    {
    }

    private ModdingHubWindow(
        ModdingHubViewModel viewModel,
        IDialogService? dialogService,
        IUiDispatcher? uiDispatcher,
        IProcessLauncher? processLauncher,
        ApplicationCompositionRoot? compositionRoot)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _dialogService = dialogService ?? compositionRoot?.CreateDialogService(this) ?? new AvaloniaDialogService(this);
        _uiDispatcher = uiDispatcher ?? AvaloniaUiDispatcher.Instance;
        _processLauncher = processLauncher ?? SystemProcessLauncher.Instance;
        InitializeComponent();
        DataContext = ViewModel;

        ViewModel.PickModPackageAsync = PickModPackageAsync;
        ViewModel.PickMultipleModPackagesAsync = PickMultipleModPackagesAsync;
        ViewModel.PickFolderAsync = PickFolderAsync;
        ViewModel.ConfirmActionAsync = ConfirmActionAsync;
        ViewModel.ShowMessageAsync = ShowMessageAsync;
        ViewModel.ShowErrorAsync = ShowErrorAsync;
        ViewModel.OpenFolderInShell = OpenFolderInShell;
        ViewModel.DispatchToUi = action => _uiDispatcher.Post(action);
        ViewModel.RequestClose += OnRequestClose;
    }

    public ModdingHubViewModel ViewModel { get; }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        await AsyncTaskObserver.RunGuardedUiEventAsync(async () =>
        {
            if (ViewModel.VerifyAllInstallsCommand.CanExecute(null))
            {
                await ViewModel.VerifyAllInstallsCommand.ExecuteAsync();
            }
        }, "ModdingHubWindow.OnOpened");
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
        var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: "Select Mod Patch Package (.asmod / .zip)",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("AssetStudio Mod Package", "*.asmod", "*.zip"),
                new FileTypeFilterSpec("All Files", "*")
            }));

        return files.Count > 0 ? files[0] : null;
    }

    private Task<IReadOnlyList<string>> PickMultipleModPackagesAsync()
    {
        return _dialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: "Select Two or More Mod Patch Packages (.asmod / .zip) to Check Conflicts",
            allowMultiple: true,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("AssetStudio Mod Package", "*.asmod", "*.zip"),
                new FileTypeFilterSpec("All Files", "*")
            }));
    }

    private Task<string?> PickFolderAsync(string title, string? suggestedDirectory)
    {
        return _dialogService.PickOpenFolderAsync(new FolderPickerRequest(
            title: title,
            allowMultiple: false,
            suggestedStartDirectory: suggestedDirectory));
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

    private void OpenFolderInShell(string path)
    {
        _processLauncher.OpenPathInExplorer(path);
    }
}
