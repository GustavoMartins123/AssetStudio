using System;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace AssetStudio.Avalonia;

public sealed partial class ProjectEditorWindow : Window
{
    private readonly IDialogService _dialogService;
    private Bitmap? _previewBitmap;

    public ProjectEditorWindow()
        : this(App.TryGetCompositionRoot()?.ProjectManagerStore ?? new ProjectManagerStore(), null)
    {
    }

    internal ProjectEditorWindow(ApplicationCompositionRoot compositionRoot, ManagedProject? project)
        : this(
            (compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot))).CreateProjectEditorViewModel(project),
            dialogService: null,
            compositionRoot: compositionRoot)
    {
    }

    public ProjectEditorWindow(ProjectManagerStore store, ManagedProject? project = null)
        : this(new ProjectEditorViewModel(store, project), dialogService: null, compositionRoot: App.TryGetCompositionRoot())
    {
    }

    public ProjectEditorWindow(ProjectEditorViewModel viewModel)
        : this(viewModel, dialogService: null, compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal ProjectEditorWindow(ProjectEditorViewModel viewModel, IDialogService? dialogService)
        : this(viewModel, dialogService, compositionRoot: null)
    {
    }

    private ProjectEditorWindow(
        ProjectEditorViewModel viewModel,
        IDialogService? dialogService,
        ApplicationCompositionRoot? compositionRoot)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _dialogService = dialogService ?? compositionRoot?.CreateDialogService(this) ?? new AvaloniaDialogService(this);
        InitializeComponent();

        ViewModel.PickRootFolderAsync ??= PickRootFolderAsync;
        ViewModel.PickIconFileAsync ??= PickIconFileAsync;

        DataContext = ViewModel;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.RequestClose += OnRequestClose;

        UpdateIconPreview(ViewModel.IconPreviewPath);
    }

    public ProjectEditorViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.RequestClose -= OnRequestClose;
        DisposePreviewBitmap();
        base.OnClosed(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectEditorViewModel.IconPreviewPath))
        {
            UpdateIconPreview(ViewModel.IconPreviewPath);
        }
    }

    private void OnRequestClose(bool saved)
    {
        Close(saved ? ViewModel.Result : null);
    }

    private Task<string?> PickRootFolderAsync()
    {
        return _dialogService.PickOpenFolderAsync(new FolderPickerRequest(
            title: "Select project root",
            allowMultiple: false));
    }

    private async Task<string?> PickIconFileAsync()
    {
        var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: "Select project icon",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Images", "*.png", "*.jpg", "*.jpeg", "*.ico", "*.bmp", "*.webp", "*.exe")
            }));

        return files.Count == 0 ? null : files[0];
    }

    private void UpdateIconPreview(string? path)
    {
        DisposePreviewBitmap();

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            using var stream = File.OpenRead(path);
            _previewBitmap = new Bitmap(stream);
            IconPreviewImage.Source = _previewBitmap;
        }
        catch
        {
            DisposePreviewBitmap();
        }
    }

    private void DisposePreviewBitmap()
    {
        IconPreviewImage.Source = null;
        _previewBitmap?.Dispose();
        _previewBitmap = null;
    }
}
