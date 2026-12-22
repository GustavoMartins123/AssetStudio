using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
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
    private Bitmap? _windowIconBitmap;
    private CancellationTokenSource? _refreshCts;
    private bool _isClosed;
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
            _windowIconBitmap = new Bitmap(iconStream);
            Icon = new WindowIcon(_windowIconBitmap);
        }
        catch
        {
            _windowIconBitmap?.Dispose();
            _windowIconBitmap = null;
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
        if (_isClosed)
        {
            return;
        }

        var nextCts = new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _refreshCts, nextCts);
        if (previousCts != null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        AsyncTaskObserver.Observe(RunRefreshProjectsAsync(selectProjectId, nextCts), "ProjectManagerWindow.RefreshProjects");
    }

    private async Task RunRefreshProjectsAsync(string? selectProjectId, CancellationTokenSource cts)
    {
        try
        {
            if (_isClosed || cts.IsCancellationRequested)
            {
                return;
            }

            await ViewModel.RefreshProjectsAsync(selectProjectId);
        }
        finally
        {
            Interlocked.CompareExchange(ref _refreshCts, null, cts);
            cts.Dispose();
        }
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
        _isClosed = true;
        var refreshCts = Interlocked.Exchange(ref _refreshCts, null);
        if (refreshCts != null)
        {
            try
            {
                refreshCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.EditProjectAsync = null;
        ViewModel.ConfirmDeleteAsync = null;
        ViewModel.PickIl2CppDumperPathAsync = null;
        ViewModel.ShowError = null;
        ViewModel.LaunchProject = null;
        ViewModel.Dispose();
        DataContext = null;
        Icon = null;
        _windowIconBitmap?.Dispose();
        _windowIconBitmap = null;
        ProjectIconPathToBitmapConverter.ClearCache();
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
    private const int MaxCachedIcons = 64;
    private readonly record struct IconCacheKey(string Path, long Ticks);
    private readonly record struct IconCacheEntry(IconCacheKey Key, Bitmap? Bitmap);

    private static readonly Lazy<Bitmap?> DefaultIcon = new(LoadDefaultIcon);
    private static readonly object CacheLock = new();
    private static readonly Dictionary<IconCacheKey, LinkedListNode<IconCacheEntry>> CacheMap = new();
    private static readonly LinkedList<IconCacheEntry> CacheOrder = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var path = value as string;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return DefaultIcon.Value;
        }

        try
        {
            var key = new IconCacheKey(path, File.GetLastWriteTimeUtc(path).Ticks);
            lock (CacheLock)
            {
                if (CacheMap.TryGetValue(key, out var existingNode))
                {
                    CacheOrder.Remove(existingNode);
                    CacheOrder.AddFirst(existingNode);
                    return existingNode.Value.Bitmap ?? DefaultIcon.Value;
                }
            }

            var loaded = LoadBitmap(path);
            lock (CacheLock)
            {
                if (CacheMap.TryGetValue(key, out var existingNode))
                {
                    loaded?.Dispose();
                    CacheOrder.Remove(existingNode);
                    CacheOrder.AddFirst(existingNode);
                    return existingNode.Value.Bitmap ?? DefaultIcon.Value;
                }

                while (CacheMap.Count >= MaxCachedIcons && CacheOrder.Last != null)
                {
                    var victim = CacheOrder.Last;
                    CacheOrder.RemoveLast();
                    CacheMap.Remove(victim.Value.Key);
                }

                var newNode = new LinkedListNode<IconCacheEntry>(new IconCacheEntry(key, loaded));
                CacheOrder.AddFirst(newNode);
                CacheMap[key] = newNode;
            }

            return loaded ?? DefaultIcon.Value;
        }
        catch
        {
            return DefaultIcon.Value;
        }
    }

    internal static void ClearCache()
    {
        List<Bitmap>? toDispose = null;
        lock (CacheLock)
        {
            if (CacheOrder.Count > 0)
            {
                toDispose = new List<Bitmap>(CacheOrder.Count);
                foreach (var entry in CacheOrder)
                {
                    if (entry.Bitmap != null)
                    {
                        toDispose.Add(entry.Bitmap);
                    }
                }
            }

            CacheMap.Clear();
            CacheOrder.Clear();
        }

        if (toDispose != null)
        {
            for (int i = 0; i < toDispose.Count; i++)
            {
                toDispose[i].Dispose();
            }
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
