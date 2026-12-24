#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.ExternalMiddleware;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.ProjectStorage;
using AssetStudio.Updates;
using Avalonia.Controls;

namespace AssetStudio.Avalonia.Composition;

public sealed class SettingsService
{
    private readonly ProjectManagerStore _store;

    public SettingsService(ProjectManagerStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public event Action<AppSettings>? GlobalSettingsSaved;

    public AppSettings LoadGlobalSettings() => _store.LoadGlobalSettings();

    public void SaveGlobalSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _store.SaveGlobalSettings(settings);
        GlobalSettingsSaved?.Invoke(settings);
    }

    public AppSettings LoadProjectSettings(ManagedProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return _store.LoadProjectSettings(project);
    }

    public void SaveProjectSettings(string projectId, AppSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentNullException.ThrowIfNull(settings);
        _store.SaveProjectSettings(projectId, settings);
    }

    public void PrepareForApplicationShutdown() => _store.PrepareForApplicationShutdown();
}

public sealed class ProjectSessionScopeOptions
{
    public string? ProjectKey { get; init; }
    public string? ProjectRootPath { get; init; }
    public ProjectLaunchContext? ProjectContext { get; init; }
    public AppSettings? Settings { get; init; }
    public bool IsLazyMode { get; init; } = true;
    public string? IndexCacheDirectory { get; init; }
    public AssetsManager? AssetsManager { get; init; }
    public SQLiteProjectIndexCache? SqliteIndexCache { get; init; }
    public AssemblyLoader? AssemblyLoader { get; init; }
    public AssetLoadingService? AssetLoadingService { get; init; }
    public ModBatchQueueService? ModBatchQueue { get; init; }
    public Action<string>? OnTeardownStage { get; init; }
    public Action? OnAfterTeardown { get; init; }
    public TimeSpan? TeardownAwaitTimeout { get; init; }
}

public sealed class ProjectSessionScopeFactory
{
    private static long s_globalSessionGenerationCounter;
    private readonly ApplicationScope _applicationScope;

    public ProjectSessionScopeFactory(ApplicationScope applicationScope)
    {
        _applicationScope = applicationScope ?? throw new ArgumentNullException(nameof(applicationScope));
    }

    public ProjectSessionScope Create(ProjectSessionScopeOptions? options = null)
    {
        var opt = options ?? new ProjectSessionScopeOptions();
        var generation = Interlocked.Increment(ref s_globalSessionGenerationCounter);
        var projectRoot = opt.ProjectRootPath ?? opt.ProjectContext?.Project.ProjectRoot ?? string.Empty;
        var projectKey = !string.IsNullOrWhiteSpace(opt.ProjectKey)
            ? opt.ProjectKey!
            : (!string.IsNullOrWhiteSpace(projectRoot)
                ? WorkspaceProductivityStore.NormalizeProjectKey(projectRoot)
                : $"session-{generation}");

        var settings = opt.Settings
            ?? opt.ProjectContext?.Settings
            ?? _applicationScope.Settings.LoadGlobalSettings();

        var sqliteCache = opt.SqliteIndexCache
            ?? (!string.IsNullOrWhiteSpace(opt.IndexCacheDirectory)
                ? new SQLiteProjectIndexCache(opt.IndexCacheDirectory!)
                : new SQLiteProjectIndexCache());

        var assetsManager = opt.AssetsManager ?? new AssetsManager
        {
            LazyLoading = opt.IsLazyMode,
            ProjectRoot = string.IsNullOrWhiteSpace(projectRoot) ? null : projectRoot
        };

        return new ProjectSessionScope(
            applicationScope: _applicationScope,
            sessionGenerationId: generation,
            projectKey: projectKey,
            projectRootPath: projectRoot,
            projectContext: opt.ProjectContext,
            settings: settings,
            isLazyMode: opt.IsLazyMode,
            assetsManager: assetsManager,
            sqliteIndexCache: sqliteCache,
            assemblyLoader: opt.AssemblyLoader ?? new AssemblyLoader(),
            assetLoadingService: opt.AssetLoadingService ?? new AssetLoadingService(),
            sessionCoordinator: new ProjectSessionCoordinatorService(),
            previewCoordinator: new PreviewResolutionCoordinatorService(),
            navigationHistory: new AssetNavigationHistory(),
            modBatchQueue: opt.ModBatchQueue ?? new ModBatchQueueService(),
            onTeardownStage: opt.OnTeardownStage,
            onAfterTeardown: opt.OnAfterTeardown,
            teardownAwaitTimeout: opt.TeardownAwaitTimeout);
    }
}

public sealed class RenderDeviceScopeFactory
{
    private readonly ApplicationScope _applicationScope;
    private readonly IShaderPreviewRendererFactory _shaderFactory;
    private long _renderScopeGenerationCounter;

    public RenderDeviceScopeFactory(ApplicationScope applicationScope)
        : this(applicationScope, ShaderPreviewRendererFactory.Default)
    {
    }

    internal RenderDeviceScopeFactory(
        ApplicationScope applicationScope,
        IShaderPreviewRendererFactory? shaderFactory)
    {
        _applicationScope = applicationScope ?? throw new ArgumentNullException(nameof(applicationScope));
        _shaderFactory = shaderFactory ?? ShaderPreviewRendererFactory.Default;
    }

    public RenderDeviceScope Create(string? label = null)
    {
        var generation = Interlocked.Increment(ref _renderScopeGenerationCounter);
        return new RenderDeviceScope(_applicationScope, generation, label);
    }

    internal bool TryCreateAndAttachShaderPreviewDevice(
        RenderDeviceScope scope,
        out string? failureReason,
        long? preferredAdapterLuid = null,
        bool singleThreaded = false)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (_shaderFactory is ShaderPreviewRendererFactory concrete
            && concrete.TryCreateDevice(out var device, out failureReason, preferredAdapterLuid, singleThreaded)
            && device != null)
        {
            scope.AttachDevice(device, device.BackendKind, device.BackendName);
            return true;
        }

        failureReason = "No supported native shader preview backend is available on this host.";
        return false;
    }
}

public sealed class ApplicationCompositionOptions
{
    public IClock? Clock { get; init; }
    public IFileSystemService? FileSystem { get; init; }
    public IProcessLauncher? ProcessLauncher { get; init; }
    public IUiDispatcher? UiDispatcher { get; init; }
    public IPlatformCapabilitiesService? PlatformCapabilities { get; init; }
    public TaskCenterService? TaskCenterService { get; init; }
    public LocalizationService? Localization { get; init; }
    public KeyboardShortcutRegistry? KeyboardShortcuts { get; init; }
    public ProjectManagerStore? ProjectManagerStore { get; init; }
    public WorkspaceProductivityStore? ProductivityStore { get; init; }
    public SessionRecoveryService? SessionRecovery { get; init; }
    public ExternalMiddlewareRegistry? ExternalMiddleware { get; init; }
    public IPreviewProviderRegistry? PreviewProviderRegistry { get; init; }
    public SharedPreviewDevicePool? SharedPreviewDevicePool { get; init; }
    public ProjectAnalysisService? ProjectAnalysis { get; init; }
    public ModHistoryStore? ModHistory { get; init; }
    public IUnexpectedErrorPresenter? UnexpectedErrors { get; init; }
    public INotificationService? Notifications { get; init; }
    public IWindowInteractionHost? WindowHost { get; init; }
    public Func<Window?, IDialogService>? DialogServiceFactory { get; init; }
    public Func<Window?, IClipboardService>? ClipboardServiceFactory { get; init; }
    public MemoryBudgetTracker? MemoryBudget { get; init; }
    public ResourceAccessCoordinator? ResourceAccess { get; init; }
    public Action<Exception>? OnDisposalError { get; init; }
}

public sealed class ApplicationCompositionRoot : IDisposable, IAsyncDisposable
{
    private readonly object _updateLock = new();
    private readonly Func<Window?, IDialogService> _dialogServiceFactory;
    private readonly Func<Window?, IClipboardService> _clipboardServiceFactory;
    private readonly Lazy<IPreviewProviderRegistry> _previewProviderRegistryLazy;
    private readonly Lazy<PerformanceDiagnosticsSampler> _performanceDiagnosticsSamplerLazy;
    private readonly bool _ownsSharedPreviewDevicePool;
    private long _workspaceGenerationCounter;
    private long _appOperationGenerationCounter;
    private GitHubReleaseClient? _releaseClient;
    private AppUpdateCoordinator? _updateCoordinator;
    private AppUpdateViewModel? _updateViewModel;
    private int _disposed;

    public ApplicationCompositionRoot(ApplicationCompositionOptions? options = null)
    {
        var opt = options ?? new ApplicationCompositionOptions();

        var clock = opt.Clock ?? SystemClock.Instance;
        var fileSystem = opt.FileSystem ?? SystemFileSystemService.Instance;
        var processLauncher = opt.ProcessLauncher ?? SystemProcessLauncher.Instance;
        var uiDispatcher = opt.UiDispatcher ?? AvaloniaUiDispatcher.Instance;
        var platformCapabilities = opt.PlatformCapabilities
            ?? new DefaultPlatformCapabilitiesService(ShaderPreviewRendererFactory.Default, PlatformAudioBackendFactory.Default);

        var ownsTaskCenter = opt.TaskCenterService == null;
        var concreteTaskCenter = opt.TaskCenterService ?? new TaskCenterService();
        ITaskCenterService taskCenter = new TaskCenterServiceAdapter(concreteTaskCenter, ownsInner: ownsTaskCenter);

        var projectManagerStoreLazy = new Lazy<ProjectManagerStore>(() => opt.ProjectManagerStore ?? ProjectManagerStore.Shared);
        var settingsLazy = new Lazy<SettingsService>(() => new SettingsService(projectManagerStoreLazy.Value));
        var localization = opt.Localization ?? LocalizationService.Default;
        var keyboardShortcuts = opt.KeyboardShortcuts ?? new KeyboardShortcutRegistry();
        var productivityStoreLazy = new Lazy<WorkspaceProductivityStore>(() => opt.ProductivityStore ?? WorkspaceProductivityStore.Shared);
        var sessionRecoveryLazy = new Lazy<SessionRecoveryService>(() => opt.SessionRecovery ?? SessionRecoveryService.Shared);
        var externalMiddlewareLazy = new Lazy<ExternalMiddlewareRegistry>(() => opt.ExternalMiddleware ?? ExternalMiddlewareRegistry.CreateDefault());
        var projectAnalysisLazy = new Lazy<ProjectAnalysisService>(() => opt.ProjectAnalysis ?? ProjectAnalysisService.Shared);
        var modHistoryLazy = new Lazy<ModHistoryStore>(() => opt.ModHistory ?? ModHistoryStore.Default);

        WindowHost = opt.WindowHost;
        _dialogServiceFactory = opt.DialogServiceFactory
            ?? (owner => owner != null
                ? new AvaloniaDialogService(owner, this)
                : (WindowHost?.CreateDialogService() ?? new AvaloniaDialogService((Window?)null, this)));
        _clipboardServiceFactory = opt.ClipboardServiceFactory
            ?? (owner => owner != null
                ? new AvaloniaClipboardService(() => owner, uiDispatcher)
                : (WindowHost?.CreateClipboardService() ?? new AvaloniaClipboardService(static () => null, uiDispatcher)));

        var notifications = opt.Notifications ?? new AvaloniaNotificationService(static () => null, uiDispatcher);
        var unexpectedErrors = opt.UnexpectedErrors ?? new UnexpectedErrorPresenter(
            uiDispatcher: uiDispatcher,
            clock: clock,
            compositionRootProvider: () => this);

        Scope = new ApplicationScope(
            clock: clock,
            fileSystem: fileSystem,
            processLauncher: processLauncher,
            uiDispatcher: uiDispatcher,
            platformCapabilities: platformCapabilities,
            taskCenter: taskCenter,
            taskCenterService: concreteTaskCenter,
            localization: localization,
            keyboardShortcuts: keyboardShortcuts,
            projectManagerStoreLazy: projectManagerStoreLazy,
            productivityStoreLazy: productivityStoreLazy,
            sessionRecoveryLazy: sessionRecoveryLazy,
            externalMiddlewareLazy: externalMiddlewareLazy,
            projectAnalysisLazy: projectAnalysisLazy,
            modHistoryLazy: modHistoryLazy,
            settingsLazy: settingsLazy,
            unexpectedErrors: unexpectedErrors,
            notifications: notifications,
            onDisposalError: opt.OnDisposalError,
            memoryBudget: opt.MemoryBudget,
            resourceAccess: opt.ResourceAccess);

        ProjectSessionFactory = new ProjectSessionScopeFactory(Scope);
        RenderDeviceScopeFactory = new RenderDeviceScopeFactory(Scope, ShaderPreviewRendererFactory.Default);
        _previewProviderRegistryLazy = new Lazy<IPreviewProviderRegistry>(
            () => opt.PreviewProviderRegistry ?? BuiltInPreviewProviderRegistration.CreateDefaultRegistry(externalMiddlewareLazy.Value));
        _ownsSharedPreviewDevicePool = opt.SharedPreviewDevicePool == null;
        SharedPreviewDevicePool = opt.SharedPreviewDevicePool ?? new SharedPreviewDevicePool();
        SharedPreviewDevicePool.AttachMemoryLedger(Scope.AdaptiveMemory.Ledger);
        Scope.AttachSharedPreviewDevicePool(SharedPreviewDevicePool);
        ProjectSessionRegistry = new ProjectSessionRegistry(
            applicationScope: Scope,
            projectSessionFactory: CreateProjectSessionScope,
            workspaceFactory: session => CreateWorkspaceScope(projectSession: session),
            renderDeviceLeaseFactory: ownerTag => Scope.AcquireRenderDeviceLease(ownerTag));
        _performanceDiagnosticsSamplerLazy = new Lazy<PerformanceDiagnosticsSampler>(
            () => new PerformanceDiagnosticsSampler(
                sessionsProvider: CapturePerformanceSessionSources,
                adaptiveMemoryProvider: () => Scope.AdaptiveMemory,
                memoryBudgetProvider: () => Scope.MemoryBudget,
                gpuTelemetryHubProvider: () => Scope.GpuMemoryTelemetryHub,
                sharedDevicePoolProvider: () => SharedPreviewDevicePool,
                pendingThumbnailWritesProvider: () => Scope.AdaptiveMemoryBridge.GetPendingThumbnailWriteCount(),
                taskCenter: Scope.TaskCenterService));
    }

    public ApplicationScope Scope { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public IClock Clock => Scope.Clock;
    public IFileSystemService FileSystem => Scope.FileSystem;
    public IProcessLauncher ProcessLauncher => Scope.ProcessLauncher;
    public IUiDispatcher UiDispatcher => Scope.UiDispatcher;
    public IPlatformCapabilitiesService PlatformCapabilities => Scope.PlatformCapabilities;
    public ITaskCenterService TaskCenter => Scope.TaskCenter;
    public TaskCenterService TaskCenterService => Scope.TaskCenterService;
    public SettingsService Settings => Scope.Settings;
    public LocalizationService Localization => Scope.Localization;
    public KeyboardShortcutRegistry KeyboardShortcuts => Scope.KeyboardShortcuts;
    public ProjectManagerStore ProjectManagerStore => Scope.ProjectManagerStore;
    public WorkspaceProductivityStore ProductivityStore => Scope.ProductivityStore;
    public SessionRecoveryService SessionRecovery => Scope.SessionRecovery;
    public ExternalMiddlewareRegistry ExternalMiddleware => Scope.ExternalMiddleware;
    public ProjectAnalysisService ProjectAnalysis => Scope.ProjectAnalysis;
    public ModHistoryStore ModHistory => Scope.ModHistory;
    public IUnexpectedErrorPresenter UnexpectedErrors => Scope.UnexpectedErrors;
    public INotificationService Notifications => Scope.Notifications;
    public IWindowInteractionHost? WindowHost { get; }

    public ProjectSessionScopeFactory ProjectSessionFactory { get; }
    public RenderDeviceScopeFactory RenderDeviceScopeFactory { get; }
    public IPreviewProviderRegistry PreviewProviderRegistry => _previewProviderRegistryLazy.Value;
    public SharedPreviewDevicePool SharedPreviewDevicePool { get; }
    public ActiveSessionRegistry ActiveSessionRegistry => Scope.ActiveSessionRegistry;
    public MemoryBudgetTracker MemoryBudget => Scope.MemoryBudget;
    public AdaptiveMemoryCoordinator AdaptiveMemory => Scope.AdaptiveMemory;
    public ResourceAccessCoordinator ResourceAccess => Scope.ResourceAccess;
    public ProjectSessionRegistry ProjectSessionRegistry { get; }
    internal PerformanceDiagnosticsSampler PerformanceDiagnosticsSampler => _performanceDiagnosticsSamplerLazy.Value;

    private System.Collections.Generic.IReadOnlyList<PerformanceSessionMetricsSource> CapturePerformanceSessionSources()
    {
        var activeSessions = Scope.ActiveSessionRegistry.GetSnapshot();
        if (activeSessions.Count == 0)
        {
            return Array.Empty<PerformanceSessionMetricsSource>();
        }

        var result = new System.Collections.Generic.List<PerformanceSessionMetricsSource>(activeSessions.Count);
        for (int i = 0; i < activeSessions.Count; i++)
        {
            var session = activeSessions[i];
            if (session.IsTearingDownOrDisposed)
            {
                continue;
            }

            result.Add(new PerformanceSessionMetricsSource(
                AssetsManager: session.AssetsManager,
                IndexArena: session.ProjectIndex?.Arena,
                SqliteIndexCache: session.SqliteIndexCache,
                ThumbnailCache: null));
        }

        return result;
    }

    public AppUpdateCoordinator? UpdateCoordinator
    {
        get
        {
            lock (_updateLock)
            {
                return _updateCoordinator;
            }
        }
    }

    public AppUpdateViewModel EnsureUpdateViewModel(
        Func<Task>? showUpdateDialogAsync = null,
        Func<Task>? prepareForShutdownAsync = null,
        Action? shutdownApplication = null,
        Action<AppUpdateSnapshot>? onStartupUpdatePromptRequested = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        lock (_updateLock)
        {
            if (_updateViewModel != null)
            {
                return _updateViewModel;
            }

            var environment = AppUpdateEnvironmentDetector.DetectCurrent(AppVersionInfo.Version);
            _releaseClient = new GitHubReleaseClient(userAgentVersion: AppVersionInfo.Version);
            _updateCoordinator = new AppUpdateCoordinator(
                releaseClient: _releaseClient,
                environment: environment,
                loadSettings: Settings.LoadGlobalSettings,
                saveSettings: Settings.SaveGlobalSettings);

            if (onStartupUpdatePromptRequested != null)
            {
                _updateCoordinator.StartupUpdatePromptRequested += onStartupUpdatePromptRequested;
            }

            _updateViewModel = new AppUpdateViewModel(
                coordinator: _updateCoordinator,
                loadSettings: Settings.LoadGlobalSettings,
                dispatchToUi: action =>
                {
                    if (UiDispatcher.CheckAccess())
                    {
                        action();
                    }
                    else
                    {
                        UiDispatcher.Post(action, UiDispatchPriority.Background);
                    }
                })
            {
                ShowUpdateDialogAsync = showUpdateDialogAsync,
                OpenUrlAsync = url =>
                {
                    ProcessLauncher.OpenUrl(url);
                    return Task.CompletedTask;
                },
                PrepareForShutdownAsync = prepareForShutdownAsync,
                ShutdownApplication = shutdownApplication ?? (() => WindowHost?.RequestApplicationShutdown(0))
            };

            return _updateViewModel;
        }
    }

    public IDialogService CreateDialogService(Window? owner = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return _dialogServiceFactory(owner);
    }

    public IClipboardService CreateClipboardService(Window? owner = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return _clipboardServiceFactory(owner);
    }

    public ProjectSessionScope CreateProjectSessionScope(ProjectSessionScopeOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return ProjectSessionFactory.Create(options);
    }

    public WorkspaceScope CreateWorkspaceScope(
        ProjectSessionScope? projectSession = null,
        IDialogService? dialogService = null,
        IClipboardService? clipboard = null,
        IWindowInteractionHost? windowHost = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var generation = Interlocked.Increment(ref _workspaceGenerationCounter);
        var resolvedWindowHost = windowHost ?? WindowHost;
        var resolvedDialogs = dialogService ?? resolvedWindowHost?.CreateDialogService() ?? HeadlessDialogService.Instance;
        var resolvedClipboard = clipboard ?? resolvedWindowHost?.CreateClipboardService();

        var optionsVm = new WindowOptionsViewModel();
        if (projectSession != null)
        {
            optionsVm.LoadFromSettings(projectSession.Settings);
        }

        return new WorkspaceScope(
            applicationScope: Scope,
            generationId: generation,
            projectSession: projectSession,
            dialogService: resolvedDialogs,
            clipboard: resolvedClipboard,
            windowHost: resolvedWindowHost,
            layout: new WorkspaceLayoutViewModel(ProductivityStore, Localization),
            tabs: new WorkspaceTabsViewModel(ProductivityStore, Localization),
            sessionRecovery: new SessionRecoveryViewModel(SessionRecovery, Localization),
            options: optionsVm,
            editHistory: new EditHistoryViewModel());
    }

    public RenderDeviceScope CreateRenderDeviceScope(string? label = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return RenderDeviceScopeFactory.Create(label);
    }

    public SharedResourceLease<RenderDeviceScope> AcquireRenderDeviceLease(string ownerTag)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return Scope.AcquireRenderDeviceLease(ownerTag);
    }

    public OperationScope CreateOperationScope(
        TaskCenterCategory category,
        string title,
        ProjectSessionScope? projectSession = null,
        string? detail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
    {
        return CreateOperationScope(
            new OperationDescriptor
            {
                Category = category,
                Title = title,
                Detail = detail,
                CanCancel = canCancel,
                ExternalCancellationToken = externalCancellationToken
            },
            projectSession,
            externalCancellationToken);
    }

    public OperationScope CreateOperationScope(
        OperationDescriptor descriptor,
        ProjectSessionScope? projectSession = null,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (projectSession != null)
        {
            return projectSession.CreateOperationScope(descriptor, externalCancellationToken);
        }

        var generation = Interlocked.Increment(ref _appOperationGenerationCounter);
        var scope = new OperationScope(
            taskCenter: TaskCenter,
            fileSystem: FileSystem,
            category: descriptor.Category,
            title: descriptor.Title,
            generationId: generation,
            projectSessionId: descriptor.SessionId,
            detail: descriptor.Detail,
            canCancel: descriptor.CanCancel,
            parentCancellationToken: Scope.CancellationToken,
            externalCancellationToken: externalCancellationToken,
            onDisposed: Scope.UnregisterChildScope,
            onDisposalError: null,
            descriptor: descriptor,
            executionContext: null,
            projectKey: descriptor.ProjectKey,
            resourceAccess: ResourceAccess);
        Scope.RegisterChildScope(scope);
        return scope;
    }

    public ProjectManagerViewModel CreateProjectManagerViewModel()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new ProjectManagerViewModel(
            store: ProjectManagerStore,
            dispatchToUi: action => UiDispatcher.Post(action, UiDispatchPriority.Background),
            updateState: EnsureUpdateViewModel(),
            unexpectedErrors: UnexpectedErrors.Errors);
    }

    public ProjectEditorViewModel CreateProjectEditorViewModel(ManagedProject? project = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new ProjectEditorViewModel(ProjectManagerStore, project);
    }

    public ModdingHubViewModel CreateModdingHubViewModel(
        string? currentProjectRoot = null,
        string? defaultBackupDirectory = null,
        ModBatchQueueService? batchQueue = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var effectiveBatchQueue = batchQueue ?? ResolveActiveModBatchQueue();
        return new ModdingHubViewModel(
            historyStore: ModHistory,
            currentProjectRoot: currentProjectRoot,
            defaultBackupDirectory: defaultBackupDirectory,
            batchQueue: effectiveBatchQueue);
    }

    private ModBatchQueueService ResolveActiveModBatchQueue()
    {
        var activeManaged = ProjectSessionRegistry.ActiveSession?.ProjectSession;
        if (activeManaged != null && !activeManaged.IsTearingDownOrDisposed)
        {
            return activeManaged.ModBatchQueue;
        }

        var sessions = Scope.ActiveSessionRegistry.GetSnapshot();
        if (sessions.Count == 1)
        {
            return sessions[0].ModBatchQueue;
        }

        return ModBatchQueueService.Default;
    }

    public ProjectManagerWindow CreateProjectManagerWindow(
        string? initialSelectedProjectId = null,
        bool autoRefresh = true,
        Action? onOpenedStartupUpdateCheck = null,
        Func<ProjectManagerWindow, ProjectLaunchContext?, bool>? navigateToMainWindow = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var viewModel = CreateProjectManagerViewModel();
        return new ProjectManagerWindow(
            viewModel: viewModel,
            initialSelectedProjectId: initialSelectedProjectId,
            autoRefresh: autoRefresh,
            dialogService: null,
            compositionRoot: this,
            onOpenedStartupUpdateCheck: onOpenedStartupUpdateCheck,
            navigateToMainWindow: navigateToMainWindow);
    }

    public ProjectEditorWindow CreateProjectEditorWindow(ManagedProject? project = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new ProjectEditorWindow(this, project);
    }

    public AppUpdateDialog CreateAppUpdateDialog()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new AppUpdateDialog(EnsureUpdateViewModel());
    }

    public ModdingHubWindow CreateModdingHubWindow(ModdingHubViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new ModdingHubWindow(this, viewModel);
    }

    public StructuredEditWorkbenchWindow CreateStructuredEditWorkbenchWindow(StructuredEditWorkbenchViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new StructuredEditWorkbenchWindow(this, viewModel);
    }

    public PluginManagerWindow CreatePluginManagerWindow(PluginManagerViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new PluginManagerWindow(this, viewModel);
    }

    public BuildDiffDialog CreateBuildDiffDialog(BuildDiffDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new BuildDiffDialog(this, viewModel);
    }

    public StructuredInspectorWindow CreateStructuredInspectorWindow(StructuredInspectorViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new StructuredInspectorWindow(this, viewModel);
    }

    public AnimatorGraphDialog CreateAnimatorGraphDialog(AnimatorGraphViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new AnimatorGraphDialog(this, viewModel);
    }

    public UnexpectedErrorWindow CreateUnexpectedErrorWindow(UnexpectedErrorViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new UnexpectedErrorWindow(this, viewModel);
    }

    public UnreadableFilesWindow CreateUnreadableFilesWindow(UnreadableFilesViewModel viewModel)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentNullException.ThrowIfNull(viewModel);
        return new UnreadableFilesWindow(this, viewModel);
    }

    public PerformanceDiagnosticsWindow CreatePerformanceDiagnosticsWindow(PerformanceDiagnosticsViewModel viewModel)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentNullException.ThrowIfNull(viewModel);
        return new PerformanceDiagnosticsWindow(viewModel);
    }

    public MainWindowViewModel CreateMainWindowViewModel(
        WorkspaceScope workspaceScope,
        ProjectSessionScope? projectSession = null)
    {
        ArgumentNullException.ThrowIfNull(workspaceScope);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var session = projectSession ?? workspaceScope.ProjectSession;
        Action<Action> dispatchToUi = action =>
        {
            if (UiDispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                UiDispatcher.Post(action, UiDispatchPriority.Normal);
            }
        };

        var previewSession = new PreviewSessionViewModel(
            dispatchToUi: dispatchToUi,
            dialogueCardBuilder: null,
            textureMipmap: null,
            textureArraySlice: null,
            navigationHistory: session?.NavigationHistory);
        if (session != null)
        {
            previewSession.ShaderPreview.SetSceneCache(session.ShaderSceneCache);
        }

        previewSession.ShaderPreview.SetDevicePool(SharedPreviewDevicePool);

        return new MainWindowViewModel(
            loadingService: session?.AssetLoadingService,
            assetList: null,
            indexingProgress: null,
            previewSession: previewSession,
            meshPreview: null,
            export: null,
            sceneHierarchy: null,
            projectSession: null,
            mediaPlayback: null,
            options: workspaceScope.Options,
            dialogService: workspaceScope.DialogService,
            dispatchToUi: dispatchToUi,
            updateState: EnsureUpdateViewModel(),
            unexpectedErrors: UnexpectedErrors.Errors,
            localizationService: Localization,
            productivityStore: ProductivityStore,
            taskCenterService: TaskCenterService,
            sessionRecoveryService: SessionRecovery,
            keyboardShortcuts: KeyboardShortcuts,
            workspaceTabs: workspaceScope.Tabs,
            workspaceLayout: workspaceScope.Layout,
            sessionRecovery: workspaceScope.SessionRecovery,
            editHistory: workspaceScope.EditHistory,
            scene3DPreview: null,
            live2DPreview: null,
            uiCanvasPreview: null,
            particleSystemPreview: null,
            unreadableFiles: null);
    }

    internal void ShutdownForApplicationExit()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        DisposeCore(forApplicationExit: true);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        DisposeCore(forApplicationExit: false);
    }

    private void DisposeCore(bool forApplicationExit)
    {
        bool allTeardownSucceeded = true;
        try
        {
            DisposeUpdateServices();
            ProjectSessionRegistry.Dispose();
            Scope.Dispose();
        }
        catch (Exception ex)
        {
            allTeardownSucceeded = false;
            Logger.Warning($"Error during composition root teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
        finally
        {
            DisposePreviewServices();
        }

        try
        {
            VulkanPipelineCacheStorage.FlushPendingWrites();
        }
        catch (Exception ex)
        {
            allTeardownSucceeded = false;
            Logger.Warning($"Failed to flush Vulkan pipeline cache writes during shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }

        try
        {
            OperationCoordinator.DrainDeferredPluginManagersIfNoActiveSessions();
        }
        catch (Exception ex)
        {
            allTeardownSucceeded = false;
            Logger.Warning($"Failed to drain deferred plugin managers during shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }

        if (Scope.IsProductivityStoreCreated)
        {
            try
            {
                Scope.ProductivityStore.Flush();
            }
            catch (Exception ex)
            {
                allTeardownSucceeded = false;
                Logger.Warning($"Failed to flush workspace productivity store during shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        if (Scope.IsProjectManagerStoreCreated)
        {
            try
            {
                Scope.ProjectManagerStore.PrepareForApplicationShutdown();
                if (forApplicationExit)
                {
                    Scope.ProjectManagerStore.Dispose();
                }
            }
            catch (Exception ex)
            {
                allTeardownSucceeded = false;
                Logger.Warning($"Failed to finalize project manager store during shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        if (forApplicationExit && !ActiveSessionRegistry.HasActiveSessions)
        {
            try
            {
                OpenGlOffscreenContext.ShutdownHiddenWindowThread();
            }
            catch (Exception ex)
            {
                allTeardownSucceeded = false;
                Logger.Warning($"Failed to shut down hidden OpenGL window thread: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        if (Scope.IsSessionRecoveryCreated)
        {
            try
            {
                Scope.SessionRecovery.FlushPendingCheckpoint();
                if (forApplicationExit && allTeardownSucceeded)
                {
                    Scope.SessionRecovery.MarkCleanShutdown();
                }

                if (forApplicationExit)
                {
                    Scope.SessionRecovery.Dispose();
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to finalize session recovery during shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            DisposeUpdateServices();
            await ProjectSessionRegistry.DisposeAsync().ConfigureAwait(false);
            await Scope.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Error during async composition root teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
        finally
        {
            DisposePreviewServices();
        }

        try
        {
            await VulkanPipelineCacheStorage.FlushPendingWritesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to flush Vulkan pipeline cache writes during async shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }

        try
        {
            OperationCoordinator.DrainDeferredPluginManagersIfNoActiveSessions();
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to drain deferred plugin managers during async shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }

        if (Scope.IsProductivityStoreCreated)
        {
            try
            {
                Scope.ProductivityStore.Flush();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to flush workspace productivity store during async shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        if (Scope.IsProjectManagerStoreCreated)
        {
            try
            {
                Scope.ProjectManagerStore.PrepareForApplicationShutdown();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to finalize project manager store during async shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        if (Scope.IsSessionRecoveryCreated)
        {
            try
            {
                await Scope.SessionRecovery.FlushPendingCheckpointAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to finalize session recovery during async shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
    }

    private void DisposePreviewServices()
    {
        if (_performanceDiagnosticsSamplerLazy.IsValueCreated)
        {
            try { _performanceDiagnosticsSamplerLazy.Value.Dispose(); } catch { }
        }

        if (!_ownsSharedPreviewDevicePool)
        {
            try { SharedPreviewDevicePool.AttachMemoryLedger(null); } catch { }
            return;
        }

        try { SharedPreviewDevicePool.Dispose(); } catch { }
    }

    private void DisposeUpdateServices()
    {
        AppUpdateViewModel? updateVm;
        AppUpdateCoordinator? updateCoord;
        GitHubReleaseClient? releaseClient;

        lock (_updateLock)
        {
            updateVm = _updateViewModel;
            updateCoord = _updateCoordinator;
            releaseClient = _releaseClient;
            _updateViewModel = null;
            _updateCoordinator = null;
            _releaseClient = null;
        }

        try { updateVm?.Dispose(); } catch { }
        try { updateCoord?.Dispose(); } catch { }
        try { releaseClient?.Dispose(); } catch { }
    }
}
