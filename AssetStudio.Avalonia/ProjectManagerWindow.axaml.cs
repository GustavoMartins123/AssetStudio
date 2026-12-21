using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AssetStudio.Avalonia;

public partial class ProjectManagerWindow : Window
{
    private readonly IDialogService _dialogService;
    private readonly ApplicationCompositionRoot? _compositionRoot;
    private readonly Action? _onOpenedStartupUpdateCheck;
    private readonly Func<ProjectManagerWindow, ProjectLaunchContext?, bool>? _navigateToMainWindow;
    private bool _isLaunchingMainWindow;

    public ProjectManagerWindow()
        : this(initialSelectedProjectId: null, autoRefresh: true)
    {
    }

    public ProjectManagerWindow(string? initialSelectedProjectId, bool autoRefresh = true)
        : this(
            CreateDefaultViewModel(out var resolvedRoot),
            initialSelectedProjectId,
            autoRefresh,
            dialogService: null,
            compositionRoot: resolvedRoot,
            onOpenedStartupUpdateCheck: null,
            navigateToMainWindow: null)
    {
    }

    public ProjectManagerWindow(ProjectManagerViewModel viewModel)
        : this(viewModel, initialSelectedProjectId: null, autoRefresh: true)
    {
    }

    public ProjectManagerWindow(
        ProjectManagerViewModel viewModel,
        string? initialSelectedProjectId,
        bool autoRefresh = true)
        : this(
            viewModel,
            initialSelectedProjectId,
            autoRefresh,
            dialogService: null,
            compositionRoot: null,
            onOpenedStartupUpdateCheck: null,
            navigateToMainWindow: null)
    {
    }

    internal ProjectManagerWindow(
        ProjectManagerViewModel viewModel,
        string? initialSelectedProjectId,
        bool autoRefresh,
        IDialogService? dialogService,
        ApplicationCompositionRoot? compositionRoot,
        Action? onOpenedStartupUpdateCheck,
        Func<ProjectManagerWindow, ProjectLaunchContext?, bool>? navigateToMainWindow)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _compositionRoot = compositionRoot ?? App.TryGetCompositionRoot();
        _dialogService = dialogService ?? _compositionRoot?.CreateDialogService(this) ?? new AvaloniaDialogService(this);
        _onOpenedStartupUpdateCheck = onOpenedStartupUpdateCheck;
        _navigateToMainWindow = navigateToMainWindow;
        InitializeComponent();

        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://AssetStudio.Avalonia/Assets/as.png"));
            Icon = new WindowIcon(new Bitmap(iconStream));
        }
        catch
        {
        }

        ViewModel.EditProjectAsync ??= ShowProjectEditorAsync;
        ViewModel.ConfirmDeleteAsync ??= ConfirmProjectDeleteAsync;
        ViewModel.PickIl2CppDumperPathAsync ??= PickIl2CppDumperPathAsync;
        ViewModel.ShowError ??= (message, title) => MessageBox.Show(this, message, title);
        ViewModel.LaunchProject ??= LaunchMainWindow;
        ViewModel.RequestClose += OnRequestClose;

        DataContext = ViewModel;
        if (autoRefresh)
        {
            BeginRefreshProjects(initialSelectedProjectId);
        }
    }

    public ProjectManagerViewModel ViewModel { get; }

    public void BeginRefreshProjects(string? selectProjectId = null)
    {
        _ = ViewModel.RefreshProjectsAsync(selectProjectId);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_onOpenedStartupUpdateCheck != null)
        {
            _onOpenedStartupUpdateCheck();
        }
        else
        {
            App.TryEnsureStartupUpdateCheckStarted();
        }
    }

    private static ProjectManagerViewModel CreateDefaultViewModel(out ApplicationCompositionRoot? compositionRoot)
    {
        compositionRoot = App.TryGetCompositionRoot();
        if (compositionRoot != null)
        {
            return compositionRoot.CreateProjectManagerViewModel();
        }

        return new ProjectManagerViewModel(
            store: new ProjectManagerStore(),
            dispatchToUi: action => AvaloniaUiDispatcher.Instance.Post(action, UiDispatchPriority.Background),
            updateState: null,
            unexpectedErrors: UnexpectedErrorDialog.Errors);
    }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.EditProjectAsync = null;
        ViewModel.ConfirmDeleteAsync = null;
        ViewModel.PickIl2CppDumperPathAsync = null;
        ViewModel.ShowError = null;
        ViewModel.LaunchProject = null;
        ViewModel.Dispose();
        DataContext = null;
        base.OnClosed(e);
    }

    private void OnRequestClose(bool launched)
    {
        if (!launched)
        {
            Close();
        }
    }

    private void ProjectListBox_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel.OpenCommand.CanExecute(null))
        {
            ViewModel.OpenCommand.Execute(null);
        }
    }

    private void Il2CppDumperPathTextBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SaveAnalysisPreferencesCommand.CanExecute(null))
        {
            ViewModel.SaveAnalysisPreferencesCommand.Execute(null);
        }
    }

    private async Task<ManagedProject?> ShowProjectEditorAsync(ManagedProject? project)
    {
        var editor = _compositionRoot != null && ReferenceEquals(ViewModel.Store, _compositionRoot.ProjectManagerStore)
            ? _compositionRoot.CreateProjectEditorWindow(project)
            : new ProjectEditorWindow(ViewModel.Store, project);
        return await editor.ShowDialog<ManagedProject?>(this);
    }

    private async Task<bool> ConfirmProjectDeleteAsync(ProjectEntryViewModel selected)
    {
        var message = ProjectManagerViewModel.BuildDeleteConfirmationMessage(selected);
        return await MessageBox.ShowConfirmationAsync(
            owner: this,
            text: message,
            title: "Delete project",
            confirmLabel: "Delete",
            cancelLabel: "Cancel",
            isDestructive: true);
    }

    private async Task<string?> PickIl2CppDumperPathAsync()
    {
        var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: "Select Il2CppDumper executable",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Executables", "*.exe", "*")
            }));

        return files.Count == 0 ? null : files[0];
    }

    private void LaunchMainWindow(ProjectLaunchContext? context)
    {
        if (_isLaunchingMainWindow)
        {
            return;
        }

        _isLaunchingMainWindow = true;
        try
        {
            if (_navigateToMainWindow != null)
            {
                if (!_navigateToMainWindow(this, context))
                {
                    _isLaunchingMainWindow = false;
                    ViewModel.CancelLaunch();
                }
                return;
            }

            if (App.TryNavigateFromProjectManagerToMainWindow(this, context))
            {
                return;
            }

            var mainWindow = _compositionRoot != null
                ? new MainWindow(_compositionRoot, context)
                : (context == null ? new MainWindow() : new MainWindow(context));

            var desktop = App.TryGetDesktopLifetime();
            if (desktop != null)
            {
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                desktop.MainWindow = mainWindow;
            }

            mainWindow.Show();
            mainWindow.Activate();
            mainWindow.StartProjectIndexingOnOpen();
            Close();
        }
        catch
        {
            _isLaunchingMainWindow = false;
            ViewModel.CancelLaunch();
            throw;
        }
    }
}

public sealed class ProjectIconPathToBitmapConverter : IValueConverter
{
    private static readonly Lazy<Bitmap?> DefaultIcon = new(LoadDefaultIcon);
    private static readonly ConcurrentDictionary<(string Path, long Ticks), Bitmap?> Cache = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var path = value as string;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return DefaultIcon.Value;
        }

        try
        {
            var ticks = File.GetLastWriteTimeUtc(path).Ticks;
            var bitmap = Cache.GetOrAdd((path, ticks), static key => LoadBitmap(key.Path));
            return bitmap ?? DefaultIcon.Value;
        }
        catch
        {
            return DefaultIcon.Value;
        }
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }

    private static Bitmap? LoadDefaultIcon()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://AssetStudio.Avalonia/Assets/as.png"));
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap? LoadBitmap(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }
}
