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
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AssetStudio.Avalonia;

public partial class ProjectManagerWindow : Window
{
    private readonly IDialogService _dialogService;
    private readonly ApplicationCompositionRoot? _compositionRoot;
    private readonly ProjectManagerStore? _ownedFallbackStore;
    private readonly Action? _onOpenedStartupUpdateCheck;
    private readonly Func<ProjectManagerWindow, ProjectLaunchContext?, bool>? _navigateToMainWindow;
    private readonly HashSet<Control> _realizedProjectContainers = new();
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
            CreateDefaultViewModel(out var resolvedRoot, out var ownedFallbackStore),
            initialSelectedProjectId,
            autoRefresh,
            dialogService: null,
            compositionRoot: resolvedRoot,
            onOpenedStartupUpdateCheck: null,
            navigateToMainWindow: null,
            ownedFallbackStore: ownedFallbackStore)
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
        Func<ProjectManagerWindow, ProjectLaunchContext?, bool>? navigateToMainWindow,
        ProjectManagerStore? ownedFallbackStore = null)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _compositionRoot = compositionRoot ?? App.TryGetCompositionRoot();
        _ownedFallbackStore = ownedFallbackStore;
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
        if (ProjectListBox != null)
        {
            ProjectListBox.ContainerPrepared += ProjectListBox_ContainerPrepared;
            ProjectListBox.ContainerClearing += ProjectListBox_ContainerClearing;
        }
        ProjectIconPathToBitmapConverter.RegisterWindow(this);
        ProjectIconPathToBitmapConverter.IconDecoded += OnProjectIconDecoded;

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
            ProjectIconPathToBitmapConverter.MarkNeedsRevalidation();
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

    private static ProjectManagerViewModel CreateDefaultViewModel(
        out ApplicationCompositionRoot? compositionRoot,
        out ProjectManagerStore? ownedFallbackStore)
    {
        compositionRoot = App.TryGetCompositionRoot();
        if (compositionRoot != null)
        {
            ownedFallbackStore = null;
            return compositionRoot.CreateProjectManagerViewModel();
        }

        ownedFallbackStore = new ProjectManagerStore();
        return new ProjectManagerViewModel(
            store: ownedFallbackStore,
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
        ProjectIconPathToBitmapConverter.IconDecoded -= OnProjectIconDecoded;
        ProjectIconPathToBitmapConverter.UnregisterWindow(this);
        if (ProjectListBox != null)
        {
            ProjectListBox.ContainerPrepared -= ProjectListBox_ContainerPrepared;
            ProjectListBox.ContainerClearing -= ProjectListBox_ContainerClearing;
        }
        _realizedProjectContainers.Clear();
        ViewModel.EditProjectAsync = null;
        ViewModel.ConfirmDeleteAsync = null;
        ViewModel.PickIl2CppDumperPathAsync = null;
        ViewModel.ShowError = null;
        ViewModel.LaunchProject = null;
        ViewModel.Dispose();
        _ownedFallbackStore?.Dispose();
        DataContext = null;
        Icon = null;
        _windowIconBitmap?.Dispose();
        _windowIconBitmap = null;
        ProjectIconPathToBitmapConverter.ClearCacheIfNoActiveWindows();
        base.OnClosed(e);
    }

    private void OnRequestClose(bool launched)
    {
        if (!launched)
        {
            Close();
        }
    }

    private void OnProjectIconDecoded(string iconPath)
    {
        if (_isClosed)
        {
            return;
        }

        ViewModel.NotifyIconDecoded(iconPath);
    }

    private void ProjectListBox_ContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        _realizedProjectContainers.Add(e.Container);
    }

    private void ProjectListBox_ContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        _realizedProjectContainers.Remove(e.Container);
    }

    internal void CollectLiveIconBitmaps(HashSet<Bitmap> liveBitmaps)
    {
        if (DetailIcon?.Source is Bitmap detailBitmap)
        {
            liveBitmaps.Add(detailBitmap);
        }

        foreach (var container in _realizedProjectContainers)
        {
            if (container.FindDescendantOfType<Image>()?.Source is Bitmap rowBitmap)
            {
                liveBitmaps.Add(rowBitmap);
            }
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
    private const long RevalidateIntervalMs = 2000;
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed class IconCacheEntry : IDisposable
    {
        public IconCacheEntry(string path, long? fileTicks, Bitmap? bitmap, long lastCheckedTickMs)
        {
            Path = path;
            FileTicks = fileTicks;
            Bitmap = bitmap;
            LastCheckedTickMs = lastCheckedTickMs;
        }

        public string Path { get; }
        public long? FileTicks { get; set; }
        public Bitmap? Bitmap { get; set; }
        public long LastCheckedTickMs { get; set; }

        public void Dispose()
        {
            var bitmap = Bitmap;
            Bitmap = null;
            bitmap?.Dispose();
        }
    }

    private static readonly Lazy<Bitmap?> DefaultIcon = new(LoadDefaultIcon);
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<IconCacheEntry>> CacheMap = new(PathComparer);
    private static readonly LinkedList<IconCacheEntry> CacheOrder = new();
    private static readonly HashSet<string> InFlightPaths = new(PathComparer);
    private static readonly List<Bitmap> RetiredBitmaps = new();
    private static readonly List<ProjectManagerWindow> ActiveWindows = new();
    private static int _cacheGeneration;
    private static int _sweepScheduled;

    internal static event Action<string>? IconDecoded;

    internal static void RegisterWindow(ProjectManagerWindow window)
    {
        lock (CacheLock)
        {
            if (!ActiveWindows.Contains(window))
            {
                ActiveWindows.Add(window);
            }
        }
    }

    internal static void UnregisterWindow(ProjectManagerWindow window)
    {
        lock (CacheLock)
        {
            ActiveWindows.Remove(window);
        }
    }

    internal static void MarkNeedsRevalidation()
    {
        long staleTick = Environment.TickCount64 - RevalidateIntervalMs;
        lock (CacheLock)
        {
            foreach (var entry in CacheOrder)
            {
                entry.LastCheckedTickMs = staleTick;
            }
        }
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var path = value as string;
        if (string.IsNullOrWhiteSpace(path))
        {
            return DefaultIcon.Value;
        }

        int generation;
        bool shouldQueueLoad = false;
        bool hasCachedEntry = false;
        long? knownTicks = null;
        Bitmap? resultBitmap = null;
        long nowTickMs = Environment.TickCount64;

        lock (CacheLock)
        {
            generation = _cacheGeneration;
            if (CacheMap.TryGetValue(path, out var existingNode))
            {
                CacheOrder.Remove(existingNode);
                CacheOrder.AddFirst(existingNode);
                resultBitmap = existingNode.Value.Bitmap;
                hasCachedEntry = true;
                knownTicks = existingNode.Value.FileTicks;
                if (unchecked(nowTickMs - existingNode.Value.LastCheckedTickMs) >= RevalidateIntervalMs
                    && InFlightPaths.Add(path))
                {
                    shouldQueueLoad = true;
                }
            }
            else if (InFlightPaths.Add(path))
            {
                shouldQueueLoad = true;
            }
        }

        if (shouldQueueLoad)
        {
            AsyncTaskObserver.Observe(
                LoadOrValidateIconAsync(path, generation, knownTicks, hasCachedEntry),
                "ProjectIconPathToBitmapConverter.LoadIcon");
        }

        return resultBitmap ?? DefaultIcon.Value;
    }

    private static async Task LoadOrValidateIconAsync(
        string path,
        int generation,
        long? knownTicks,
        bool hasCachedEntry)
    {
        Bitmap? loaded = null;
        long? fileTicks = null;
        bool unchanged = false;
        bool insertedIntoCache = false;
        bool shouldNotify = false;
        bool shouldSweep = false;

        try
        {
            var probeResult = await Task.Run(() =>
            {
                if (!File.Exists(path))
                {
                    return (Exists: false, Ticks: (long?)null, Bitmap: (Bitmap?)null, Unchanged: hasCachedEntry && !knownTicks.HasValue);
                }

                long ticks = File.GetLastWriteTimeUtc(path).Ticks;
                if (hasCachedEntry && knownTicks.HasValue && knownTicks.Value == ticks)
                {
                    return (Exists: true, Ticks: (long?)ticks, Bitmap: (Bitmap?)null, Unchanged: true);
                }

                return (Exists: true, Ticks: (long?)ticks, Bitmap: LoadBitmap(path), Unchanged: false);
            }).ConfigureAwait(false);

            fileTicks = probeResult.Ticks;
            loaded = probeResult.Bitmap;
            unchanged = probeResult.Unchanged;
            long nowTickMs = Environment.TickCount64;

            lock (CacheLock)
            {
                if (generation != _cacheGeneration)
                {
                    loaded?.Dispose();
                    return;
                }

                InFlightPaths.Remove(path);

                if (CacheMap.TryGetValue(path, out var existingNode))
                {
                    if (unchanged || existingNode.Value.FileTicks == fileTicks)
                    {
                        existingNode.Value.LastCheckedTickMs = nowTickMs;
                        loaded?.Dispose();
                        return;
                    }

                    if (existingNode.Value.Bitmap != null)
                    {
                        RetiredBitmaps.Add(existingNode.Value.Bitmap);
                    }

                    existingNode.Value.FileTicks = fileTicks;
                    existingNode.Value.Bitmap = loaded;
                    existingNode.Value.LastCheckedTickMs = nowTickMs;
                    insertedIntoCache = true;
                    CacheOrder.Remove(existingNode);
                    CacheOrder.AddFirst(existingNode);
                    shouldNotify = true;
                    shouldSweep = RetiredBitmaps.Count > 0;
                }
                else
                {
                    while (CacheMap.Count >= MaxCachedIcons && CacheOrder.Last != null)
                    {
                        var victim = CacheOrder.Last;
                        CacheOrder.RemoveLast();
                        CacheMap.Remove(victim.Value.Path);
                        var evictedBitmap = victim.Value.Bitmap;
                        victim.Value.Bitmap = null;
                        if (evictedBitmap != null)
                        {
                            RetiredBitmaps.Add(evictedBitmap);
                        }
                    }

                    var newNode = new LinkedListNode<IconCacheEntry>(new IconCacheEntry(path, fileTicks, loaded, nowTickMs));
                    CacheOrder.AddFirst(newNode);
                    CacheMap[path] = newNode;
                    insertedIntoCache = true;
                    shouldNotify = loaded != null;
                    shouldSweep = RetiredBitmaps.Count > 0;
                }
            }
        }
        catch
        {
            if (!insertedIntoCache)
            {
                loaded?.Dispose();
            }

            lock (CacheLock)
            {
                if (generation == _cacheGeneration)
                {
                    InFlightPaths.Remove(path);
                }
            }

            return;
        }

        if (shouldNotify)
        {
            TryPostToUi(() =>
            {
                IconDecoded?.Invoke(path);
                if (shouldSweep)
                {
                    ScheduleRetiredSweep();
                }
            });
        }
        else if (shouldSweep)
        {
            ScheduleRetiredSweep();
        }
    }

    private static void ScheduleRetiredSweep()
    {
        if (Interlocked.Exchange(ref _sweepScheduled, 1) != 0)
        {
            return;
        }

        if (!TryPostToUi(SweepRetiredBitmaps))
        {
            Interlocked.Exchange(ref _sweepScheduled, 0);
        }
    }

    private static void SweepRetiredBitmaps()
    {
        Interlocked.Exchange(ref _sweepScheduled, 0);
        ProjectManagerWindow[] windows;
        lock (CacheLock)
        {
            if (RetiredBitmaps.Count == 0)
            {
                return;
            }

            windows = ActiveWindows.ToArray();
        }

        var liveBitmaps = new HashSet<Bitmap>();
        for (int i = 0; i < windows.Length; i++)
        {
            windows[i].CollectLiveIconBitmaps(liveBitmaps);
        }

        List<Bitmap>? toDispose = null;
        lock (CacheLock)
        {
            for (int i = RetiredBitmaps.Count - 1; i >= 0; i--)
            {
                var candidate = RetiredBitmaps[i];
                if (!liveBitmaps.Contains(candidate))
                {
                    RetiredBitmaps.RemoveAt(i);
                    toDispose ??= new List<Bitmap>();
                    toDispose.Add(candidate);
                }
            }
        }

        if (toDispose != null)
        {
            for (int i = 0; i < toDispose.Count; i++)
            {
                toDispose[i].Dispose();
            }
        }
    }

    private static bool TryPostToUi(Action action)
    {
        try
        {
            Dispatcher.UIThread.Post(action, DispatcherPriority.Background);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void ClearCacheIfNoActiveWindows()
    {
        bool hasActiveWindows;
        lock (CacheLock)
        {
            hasActiveWindows = ActiveWindows.Count > 0;
        }

        if (hasActiveWindows)
        {
            ScheduleRetiredSweep();
            return;
        }

        ClearCache();
    }

    internal static void ClearCache()
    {
        List<IconCacheEntry>? entriesToDispose = null;
        List<Bitmap>? retiredToDispose = null;
        lock (CacheLock)
        {
            _cacheGeneration++;
            InFlightPaths.Clear();
            if (CacheOrder.Count > 0)
            {
                entriesToDispose = new List<IconCacheEntry>(CacheOrder);
            }

            if (RetiredBitmaps.Count > 0)
            {
                retiredToDispose = new List<Bitmap>(RetiredBitmaps);
                RetiredBitmaps.Clear();
            }

            CacheMap.Clear();
            CacheOrder.Clear();
        }

        if (entriesToDispose != null)
        {
            for (int i = 0; i < entriesToDispose.Count; i++)
            {
                entriesToDispose[i].Dispose();
            }
        }

        if (retiredToDispose != null)
        {
            for (int i = 0; i < retiredToDispose.Count; i++)
            {
                retiredToDispose[i].Dispose();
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
