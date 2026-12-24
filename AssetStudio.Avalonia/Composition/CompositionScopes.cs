#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.ExternalMiddleware;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.ProjectStorage;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Avalonia.Composition;

public interface ICompositionScope : IDisposable, IAsyncDisposable
{
    string ScopeId { get; }

    long GenerationId { get; }

    bool IsDisposed { get; }

    OwnedResourceScope Resources { get; }

    CancellationToken CancellationToken { get; }

    void TrackResource(IDisposable resource);

    bool TryTrackResource(IDisposable? resource);

    void TrackAsyncResource(IAsyncDisposable resource);

    void TrackCleanup(Action cleanup);

    void TrackAsyncCleanup(Func<ValueTask> cleanup);
}

public abstract class CompositionScopeBase : ICompositionScope
{
    private readonly object _asyncCleanupLock = new();
    private readonly List<Func<ValueTask>> _asyncCleanups = new();
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken _cancellationToken;
    private readonly Action<Exception>? _onDisposalError;
    private int _disposed;

    protected CompositionScopeBase(
        string scopeId,
        long generationId,
        CancellationToken parentCancellationToken = default,
        Action<Exception>? onDisposalError = null)
    {
        ScopeId = string.IsNullOrWhiteSpace(scopeId) ? Guid.NewGuid().ToString("N") : scopeId;
        GenerationId = generationId;
        _onDisposalError = onDisposalError;
        Resources = new OwnedResourceScope(onDisposalError);
        _cts = parentCancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(parentCancellationToken)
            : new CancellationTokenSource();
        _cancellationToken = _cts.Token;
    }

    public string ScopeId { get; }

    public long GenerationId { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public OwnedResourceScope Resources { get; }

    public virtual CancellationToken CancellationToken =>
        IsDisposed ? new CancellationToken(canceled: true) : _cancellationToken;

    public void TrackResource(IDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (IsDisposed)
        {
            DisposeSafely(resource);
            throw new ObjectDisposedException(GetType().Name);
        }

        Resources.Track(resource);
    }

    public bool TryTrackResource(IDisposable? resource)
    {
        if (resource == null)
        {
            return false;
        }

        if (IsDisposed)
        {
            DisposeSafely(resource);
            return false;
        }

        return Resources.TryTrack(resource);
    }

    public void TrackAsyncResource(IAsyncDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        TrackAsyncCleanup(() => resource.DisposeAsync());
    }

    public void TrackCleanup(Action cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        if (IsDisposed)
        {
            throw new ObjectDisposedException(GetType().Name);
        }

        Resources.TrackCleanup(cleanup);
    }

    public void TrackAsyncCleanup(Func<ValueTask> cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        lock (_asyncCleanupLock)
        {
            if (IsDisposed)
            {
                throw new ObjectDisposedException(GetType().Name);
            }

            _asyncCleanups.Add(cleanup);
        }
    }

    protected void CancelScopeToken()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    protected void ThrowIfScopeDisposed()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
    }

    protected virtual void OnBeforeDispose()
    {
    }

    protected virtual ValueTask OnBeforeDisposeAsync()
    {
        OnBeforeDispose();
        return ValueTask.CompletedTask;
    }

    protected virtual void OnAfterDispose()
    {
    }

    protected virtual ValueTask OnAfterDisposeAsync()
    {
        OnAfterDispose();
        return ValueTask.CompletedTask;
    }

    public virtual void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelScopeToken();
        try
        {
            OnBeforeDispose();
        }
        catch (Exception ex)
        {
            ReportDisposalError(ex);
        }

        var asyncCleanups = DrainAsyncCleanups();
        for (var i = asyncCleanups.Count - 1; i >= 0; i--)
        {
            try
            {
                ExecuteValueTaskSynchronously(asyncCleanups[i]);
            }
            catch (Exception ex)
            {
                ReportDisposalError(ex);
            }
        }

        Resources.Dispose();
        DisposeSafely(_cts);

        try
        {
            OnAfterDispose();
        }
        catch (Exception ex)
        {
            ReportDisposalError(ex);
        }
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelScopeToken();
        try
        {
            await OnBeforeDisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReportDisposalError(ex);
        }

        var asyncCleanups = DrainAsyncCleanups();
        for (var i = asyncCleanups.Count - 1; i >= 0; i--)
        {
            try
            {
                await asyncCleanups[i]().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReportDisposalError(ex);
            }
        }

        Resources.Dispose();
        DisposeSafely(_cts);

        try
        {
            await OnAfterDisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReportDisposalError(ex);
        }
    }

    private static void ExecuteValueTaskSynchronously(Func<ValueTask> asyncAction)
    {
        if (SynchronizationContext.Current != null)
        {
            Task.Run(async () => await asyncAction().ConfigureAwait(false)).GetAwaiter().GetResult();
            return;
        }

        var valueTask = asyncAction();
        if (valueTask.IsCompletedSuccessfully)
        {
            valueTask.GetAwaiter().GetResult();
        }
        else
        {
            valueTask.AsTask().GetAwaiter().GetResult();
        }
    }

    private List<Func<ValueTask>> DrainAsyncCleanups()
    {
        lock (_asyncCleanupLock)
        {
            var copy = new List<Func<ValueTask>>(_asyncCleanups);
            _asyncCleanups.Clear();
            return copy;
        }
    }

    protected void DisposeSafely(IDisposable? disposable)
    {
        if (disposable == null)
        {
            return;
        }

        try
        {
            disposable.Dispose();
        }
        catch (Exception ex)
        {
            ReportDisposalError(ex);
        }
    }

    protected void ReportDisposalError(Exception ex)
    {
        if (_onDisposalError == null)
        {
            return;
        }

        try
        {
            _onDisposalError(ex);
        }
        catch
        {
        }
    }
}

public sealed class ApplicationScope : CompositionScopeBase
{
    private readonly Lazy<ProjectManagerStore> _projectManagerStoreLazy;
    private readonly Lazy<WorkspaceProductivityStore> _productivityStoreLazy;
    private readonly Lazy<SessionRecoveryService> _sessionRecoveryLazy;
    private readonly Lazy<ExternalMiddlewareRegistry> _externalMiddlewareLazy;
    private readonly Lazy<ProjectAnalysisService> _projectAnalysisLazy;
    private readonly Lazy<ModHistoryStore> _modHistoryLazy;
    private readonly Lazy<SettingsService> _settingsLazy;
    private readonly object _childScopesLock = new();
    private readonly object _sharedRenderDeviceLock = new();
    private readonly List<ICompositionScope> _childScopes = new();
    private RefCountedSharedResource<RenderDeviceScope>? _sharedRenderDevice;
    private WeakReference<SharedPreviewDevicePool>? _sharedPreviewDevicePoolRef;
    private long _sharedRenderDeviceGenerationCounter;

    public ApplicationScope(
        IClock clock,
        IFileSystemService fileSystem,
        IProcessLauncher processLauncher,
        IUiDispatcher uiDispatcher,
        IPlatformCapabilitiesService platformCapabilities,
        ITaskCenterService taskCenter,
        TaskCenterService taskCenterService,
        LocalizationService localization,
        KeyboardShortcutRegistry keyboardShortcuts,
        ProjectManagerStore projectManagerStore,
        WorkspaceProductivityStore productivityStore,
        SessionRecoveryService sessionRecovery,
        ExternalMiddlewareRegistry externalMiddleware,
        ProjectAnalysisService projectAnalysis,
        ModHistoryStore modHistory,
        SettingsService settings,
        IUnexpectedErrorPresenter unexpectedErrors,
        INotificationService notifications,
        Action<Exception>? onDisposalError = null)
        : this(
            clock,
            fileSystem,
            processLauncher,
            uiDispatcher,
            platformCapabilities,
            taskCenter,
            taskCenterService,
            localization,
            keyboardShortcuts,
            projectManagerStore,
            productivityStore,
            sessionRecovery,
            externalMiddleware,
            projectAnalysis,
            modHistory,
            settings,
            unexpectedErrors,
            notifications,
            onDisposalError,
            memoryBudget: null,
            resourceAccess: null)
    {
    }

    public ApplicationScope(
        IClock clock,
        IFileSystemService fileSystem,
        IProcessLauncher processLauncher,
        IUiDispatcher uiDispatcher,
        IPlatformCapabilitiesService platformCapabilities,
        ITaskCenterService taskCenter,
        TaskCenterService taskCenterService,
        LocalizationService localization,
        KeyboardShortcutRegistry keyboardShortcuts,
        ProjectManagerStore projectManagerStore,
        WorkspaceProductivityStore productivityStore,
        SessionRecoveryService sessionRecovery,
        ExternalMiddlewareRegistry externalMiddleware,
        ProjectAnalysisService projectAnalysis,
        ModHistoryStore modHistory,
        SettingsService settings,
        IUnexpectedErrorPresenter unexpectedErrors,
        INotificationService notifications,
        Action<Exception>? onDisposalError,
        MemoryBudgetTracker? memoryBudget,
        ResourceAccessCoordinator? resourceAccess)
        : this(
            clock,
            fileSystem,
            processLauncher,
            uiDispatcher,
            platformCapabilities,
            taskCenter,
            taskCenterService,
            localization,
            keyboardShortcuts,
            WrapRequiredLazy(projectManagerStore, nameof(projectManagerStore)),
            WrapRequiredLazy(productivityStore, nameof(productivityStore)),
            WrapRequiredLazy(sessionRecovery, nameof(sessionRecovery)),
            WrapRequiredLazy(externalMiddleware, nameof(externalMiddleware)),
            WrapRequiredLazy(projectAnalysis, nameof(projectAnalysis)),
            WrapRequiredLazy(modHistory, nameof(modHistory)),
            WrapRequiredLazy(settings, nameof(settings)),
            unexpectedErrors,
            notifications,
            onDisposalError,
            memoryBudget,
            resourceAccess)
    {
    }

    internal ApplicationScope(
        IClock clock,
        IFileSystemService fileSystem,
        IProcessLauncher processLauncher,
        IUiDispatcher uiDispatcher,
        IPlatformCapabilitiesService platformCapabilities,
        ITaskCenterService taskCenter,
        TaskCenterService taskCenterService,
        LocalizationService localization,
        KeyboardShortcutRegistry keyboardShortcuts,
        Lazy<ProjectManagerStore> projectManagerStoreLazy,
        Lazy<WorkspaceProductivityStore> productivityStoreLazy,
        Lazy<SessionRecoveryService> sessionRecoveryLazy,
        Lazy<ExternalMiddlewareRegistry> externalMiddlewareLazy,
        Lazy<ProjectAnalysisService> projectAnalysisLazy,
        Lazy<ModHistoryStore> modHistoryLazy,
        Lazy<SettingsService> settingsLazy,
        IUnexpectedErrorPresenter unexpectedErrors,
        INotificationService notifications,
        Action<Exception>? onDisposalError,
        MemoryBudgetTracker? memoryBudget,
        ResourceAccessCoordinator? resourceAccess)
        : base("app-scope", generationId: 1, CancellationToken.None, onDisposalError)
    {
        Clock = clock ?? throw new ArgumentNullException(nameof(clock));
        FileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        ProcessLauncher = processLauncher ?? throw new ArgumentNullException(nameof(processLauncher));
        UiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        PlatformCapabilities = platformCapabilities ?? throw new ArgumentNullException(nameof(platformCapabilities));
        TaskCenter = taskCenter ?? throw new ArgumentNullException(nameof(taskCenter));
        TaskCenterService = taskCenterService ?? throw new ArgumentNullException(nameof(taskCenterService));
        Localization = localization ?? throw new ArgumentNullException(nameof(localization));
        KeyboardShortcuts = keyboardShortcuts ?? throw new ArgumentNullException(nameof(keyboardShortcuts));
        _projectManagerStoreLazy = projectManagerStoreLazy ?? throw new ArgumentNullException(nameof(projectManagerStoreLazy));
        _productivityStoreLazy = productivityStoreLazy ?? throw new ArgumentNullException(nameof(productivityStoreLazy));
        _sessionRecoveryLazy = sessionRecoveryLazy ?? throw new ArgumentNullException(nameof(sessionRecoveryLazy));
        _externalMiddlewareLazy = externalMiddlewareLazy ?? throw new ArgumentNullException(nameof(externalMiddlewareLazy));
        _projectAnalysisLazy = projectAnalysisLazy ?? throw new ArgumentNullException(nameof(projectAnalysisLazy));
        _modHistoryLazy = modHistoryLazy ?? throw new ArgumentNullException(nameof(modHistoryLazy));
        _settingsLazy = settingsLazy ?? throw new ArgumentNullException(nameof(settingsLazy));
        UnexpectedErrors = unexpectedErrors ?? throw new ArgumentNullException(nameof(unexpectedErrors));
        Notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        ActiveSessionRegistry = new ActiveSessionRegistry();

        var ownsMemoryBudget = memoryBudget == null;
        MemoryBudget = memoryBudget ?? new MemoryBudgetTracker();
        ResourceAccess = resourceAccess ?? ResourceAccessCoordinator.Shared;
        if (taskCenterService.BudgetTracker == null)
        {
            taskCenterService.BudgetTracker = MemoryBudget;
        }

        GpuMemoryTelemetryHub = new GpuMemoryTelemetryHub();
        AdaptiveMemory = new AdaptiveMemoryCoordinator(
            MemoryBudget,
            sensor: new SystemMemorySensor(gpuTelemetryProvider: GpuMemoryTelemetryHub.CaptureAggregatedReport),
            ownsTracker: false);
        AdaptiveMemoryBridge = new AvaloniaAdaptiveMemoryBridge(
            AdaptiveMemory,
            MemoryBudget,
            sharedDevicePool: null,
            activeManagersProvider: () => ActiveSessionRegistry.GetSnapshot()
                .Where(static s => !s.IsTearingDownOrDisposed)
                .Select(static s => s.AssetsManager),
            gpuTelemetryHub: GpuMemoryTelemetryHub);

        TrackResource(taskCenter);
        if (ownsMemoryBudget)
        {
            TrackResource(MemoryBudget);
        }

        TrackResource(GpuMemoryTelemetryHub);
        TrackResource(AdaptiveMemory);
        TrackResource(AdaptiveMemoryBridge);
    }

    public IClock Clock { get; }
    public IFileSystemService FileSystem { get; }
    public IProcessLauncher ProcessLauncher { get; }
    public IUiDispatcher UiDispatcher { get; }
    public IPlatformCapabilitiesService PlatformCapabilities { get; }
    public ITaskCenterService TaskCenter { get; }
    public TaskCenterService TaskCenterService { get; }
    public LocalizationService Localization { get; }
    public KeyboardShortcutRegistry KeyboardShortcuts { get; }
    public ProjectManagerStore ProjectManagerStore => _projectManagerStoreLazy.Value;
    public WorkspaceProductivityStore ProductivityStore => _productivityStoreLazy.Value;
    public SessionRecoveryService SessionRecovery => _sessionRecoveryLazy.Value;
    public ExternalMiddlewareRegistry ExternalMiddleware => _externalMiddlewareLazy.Value;
    public ProjectAnalysisService ProjectAnalysis => _projectAnalysisLazy.Value;
    public ModHistoryStore ModHistory => _modHistoryLazy.Value;
    public SettingsService Settings => _settingsLazy.Value;

    internal bool IsProjectManagerStoreCreated => _projectManagerStoreLazy.IsValueCreated;
    internal bool IsProductivityStoreCreated => _productivityStoreLazy.IsValueCreated;
    internal bool IsSessionRecoveryCreated => _sessionRecoveryLazy.IsValueCreated;
    internal bool IsSettingsCreated => _settingsLazy.IsValueCreated;

    private static Lazy<T> WrapRequiredLazy<T>(T value, string paramName) where T : class
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        return new Lazy<T>(() => value);
    }
    public IUnexpectedErrorPresenter UnexpectedErrors { get; }
    public INotificationService Notifications { get; }
    public ActiveSessionRegistry ActiveSessionRegistry { get; }
    public MemoryBudgetTracker MemoryBudget { get; }
    public AdaptiveMemoryCoordinator AdaptiveMemory { get; }
    internal GpuMemoryTelemetryHub GpuMemoryTelemetryHub { get; }
    internal AvaloniaAdaptiveMemoryBridge AdaptiveMemoryBridge { get; }
    public ResourceAccessCoordinator ResourceAccess { get; }

    internal SharedPreviewDevicePool? SharedPreviewDevicePool =>
        _sharedPreviewDevicePoolRef != null && _sharedPreviewDevicePoolRef.TryGetTarget(out var pool) ? pool : null;

    internal void AttachSharedPreviewDevicePool(SharedPreviewDevicePool? sharedDevicePool)
    {
        _sharedPreviewDevicePoolRef = sharedDevicePool != null
            ? new WeakReference<SharedPreviewDevicePool>(sharedDevicePool)
            : null;
        sharedDevicePool?.AttachTelemetryHub(GpuMemoryTelemetryHub);
        AdaptiveMemoryBridge.AttachSharedDevicePool(sharedDevicePool);
    }

    public RefCountedSharedResource<RenderDeviceScope>? SharedRenderDevice
    {
        get
        {
            lock (_sharedRenderDeviceLock)
            {
                return _sharedRenderDevice;
            }
        }
    }

    public SharedResourceLease<RenderDeviceScope> AcquireRenderDeviceLease(string ownerTag)
    {
        ThrowIfScopeDisposed();
        lock (_sharedRenderDeviceLock)
        {
            ThrowIfScopeDisposed();
            if (_sharedRenderDevice != null
                && _sharedRenderDevice.TryAcquireLease(ownerTag, out var existingLease))
            {
                return existingLease;
            }

            var generation = Interlocked.Increment(ref _sharedRenderDeviceGenerationCounter);
            var renderScope = new RenderDeviceScope(this, generation, label: "shared");
            var shared = new RefCountedSharedResource<RenderDeviceScope>(
                renderScope,
                disposeWhenLastLeaseReleased: true);
            renderScope.TrackCleanup(() =>
            {
                lock (_sharedRenderDeviceLock)
                {
                    if (ReferenceEquals(_sharedRenderDevice, shared))
                    {
                        _sharedRenderDevice = null;
                    }
                }
            });
            _sharedRenderDevice = shared;
            return shared.AcquireLease(ownerTag);
        }
    }

    public int ActiveChildScopeCount
    {
        get
        {
            lock (_childScopesLock)
            {
                return _childScopes.Count;
            }
        }
    }

    public void RegisterChildScope(ICompositionScope childScope)
    {
        ArgumentNullException.ThrowIfNull(childScope);
        lock (_childScopesLock)
        {
            ThrowIfScopeDisposed();
            _childScopes.Add(childScope);
        }
    }

    public void UnregisterChildScope(ICompositionScope childScope)
    {
        ArgumentNullException.ThrowIfNull(childScope);
        lock (_childScopesLock)
        {
            _childScopes.Remove(childScope);
        }
    }

    protected override void OnBeforeDispose()
    {
        var children = SnapshotAndClearChildren();
        for (var i = children.Count - 1; i >= 0; i--)
        {
            DisposeSafely(children[i]);
        }

        DisposeSharedRenderDeviceWrapper();
        ActiveSessionRegistry.Clear();
    }

    protected override async ValueTask OnBeforeDisposeAsync()
    {
        var children = SnapshotAndClearChildren();
        for (var i = children.Count - 1; i >= 0; i--)
        {
            try
            {
                await children[i].DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReportDisposalError(ex);
            }
        }

        DisposeSharedRenderDeviceWrapper();
        ActiveSessionRegistry.Clear();
    }

    private void DisposeSharedRenderDeviceWrapper()
    {
        RefCountedSharedResource<RenderDeviceScope>? shared;
        lock (_sharedRenderDeviceLock)
        {
            shared = _sharedRenderDevice;
            _sharedRenderDevice = null;
        }

        DisposeSafely(shared);
    }

    private List<ICompositionScope> SnapshotAndClearChildren()
    {
        lock (_childScopesLock)
        {
            var copy = new List<ICompositionScope>(_childScopes);
            _childScopes.Clear();
            return copy;
        }
    }
}

public sealed class ProjectSelectionState
{
    public string? SelectedAssetUniqueId { get; set; }
    public long SelectedAssetPathId { get; set; }
    public string ActiveSearchQuery { get; set; } = string.Empty;
    public HashSet<ClassIDType> SelectedClassTypes { get; } = new();
    public string? SortColumn { get; set; }
    public bool SortDescending { get; set; }

    public void Clear()
    {
        SelectedAssetUniqueId = null;
        SelectedAssetPathId = 0;
        ActiveSearchQuery = string.Empty;
        SelectedClassTypes.Clear();
        SortColumn = null;
        SortDescending = false;
    }
}

public sealed class ProjectLoadState
{
    private int _foregroundLazyLoadCount;

    public ProjectScanResult? CurrentScanResult { get; set; }
    public bool IsBuildingAssetStructures { get; set; }
    public bool IsBuildingLazyConnections { get; set; }
    public string[]? LastLoadedPaths { get; set; }
    public int LastReadableAssetFileCount { get; set; }
    public int LastEncryptedFileCount { get; set; }
    public List<StreamEncryptionBarrier> LastDetectedBarriers { get; } = new();

    public int ForegroundLazyLoadCount
    {
        get => Volatile.Read(ref _foregroundLazyLoadCount);
        set => Volatile.Write(ref _foregroundLazyLoadCount, Math.Max(0, value));
    }

    public int IncrementForegroundLazyLoadCount() => Interlocked.Increment(ref _foregroundLazyLoadCount);

    public int DecrementForegroundLazyLoadCount()
    {
        while (true)
        {
            var current = Volatile.Read(ref _foregroundLazyLoadCount);
            if (current <= 0)
            {
                return 0;
            }

            if (Interlocked.CompareExchange(ref _foregroundLazyLoadCount, current - 1, current) == current)
            {
                return current - 1;
            }
        }
    }

    public void SetDetectedBarriers(IEnumerable<StreamEncryptionBarrier>? barriers)
    {
        LastDetectedBarriers.Clear();
        if (barriers != null)
        {
            LastDetectedBarriers.AddRange(barriers);
        }
    }

    public void Reset()
    {
        CurrentScanResult = null;
        IsBuildingAssetStructures = false;
        IsBuildingLazyConnections = false;
        LastLoadedPaths = null;
        LastReadableAssetFileCount = 0;
        LastEncryptedFileCount = 0;
        LastDetectedBarriers.Clear();
        Volatile.Write(ref _foregroundLazyLoadCount, 0);
    }
}

public sealed class ProjectExportState
{
    private long _exportGeneration;
    private int _isExportRunning;

    public string LastExportOutputDir { get; set; } = string.Empty;

    public bool IsExportRunning
    {
        get => Volatile.Read(ref _isExportRunning) != 0;
        set => Volatile.Write(ref _isExportRunning, value ? 1 : 0);
    }

    public long ExportGeneration => Interlocked.Read(ref _exportGeneration);

    public long BeginExport(string? outputDir = null)
    {
        var generation = Interlocked.Increment(ref _exportGeneration);
        if (!string.IsNullOrWhiteSpace(outputDir))
        {
            LastExportOutputDir = outputDir.Trim();
        }

        Volatile.Write(ref _isExportRunning, 1);
        return generation;
    }

    public void EndExport(long? generation = null)
    {
        if (!generation.HasValue || generation.Value == ExportGeneration)
        {
            Volatile.Write(ref _isExportRunning, 0);
        }
    }

    public void Reset()
    {
        LastExportOutputDir = string.Empty;
        Volatile.Write(ref _isExportRunning, 0);
        Interlocked.Increment(ref _exportGeneration);
    }
}

public sealed class ProjectRelationCaches
{
    public object SyncRoot { get; } = new();

    public HashSet<string> ActivePreviewDependencyFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal WeakPreviewNullableListCache<Mesh, Material>? MeshToMaterialsCache { get; set; }
    internal WeakPreviewValueCache<Mesh, List<string>>? MeshAssociatedRenderersCache { get; set; }
    internal WeakPreviewValueCache<Mesh, HashSet<string>>? MeshSourceTypesCache { get; set; }
    internal WeakPreviewObjectCache<Material, Texture2D>? MaterialMainTextureCache { get; set; }
    internal WeakPreviewObjectCache<Material, Material>? MaterialPreviewMaterialCache { get; set; }
    internal WeakPreviewTextureSlotsCache? MaterialTextureSlotsCache { get; set; }
    internal WeakPreviewValueCache<AssetStudio.Object, AssetItem>? ObjectToAssetItemCache { get; set; }
    internal WeakPreviewObjectCache<AnimationClip, Avatar>? AnimationClipAvatarCache { get; set; }
    internal WeakPreviewObjectCache<Avatar, Mesh>? AvatarMeshCache { get; set; }
    internal WeakPreviewObjectListCache<Avatar, Mesh>? AvatarMeshesCache { get; set; }
    internal WeakPreviewObjectCache<Mesh, Avatar>? MeshAvatarCache { get; set; }
    internal WeakPreviewObjectListCache<Mesh, SkinnedMeshRenderer>? MeshSkinnedRenderersCache { get; set; }
    internal WeakPreviewValueCache<AnimationClip, HashSet<uint>>? AnimationClipTransformBindingsCache { get; set; }

    public void Clear()
    {
        lock (SyncRoot)
        {
            MeshToMaterialsCache = null;
            MeshAssociatedRenderersCache = null;
            MeshSourceTypesCache = null;
            MaterialMainTextureCache = null;
            MaterialPreviewMaterialCache = null;
            MaterialTextureSlotsCache = null;
            ObjectToAssetItemCache = null;
            AnimationClipAvatarCache = null;
            AvatarMeshCache = null;
            AvatarMeshesCache = null;
            MeshAvatarCache = null;
            MeshSkinnedRenderersCache = null;
            AnimationClipTransformBindingsCache = null;
            ActivePreviewDependencyFileNames.Clear();
        }
    }
}

public sealed class ProjectSceneHierarchyState
{
    public string SearchQuery { get; set; } = string.Empty;

    public HashSet<string> HydratedSceneKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Reset()
    {
        SearchQuery = string.Empty;
        HydratedSceneKeys.Clear();
    }
}

public sealed class ProjectSessionScope : CompositionScopeBase
{
    private readonly ApplicationScope _applicationScope;
    private readonly object _lifecycleLock = new();
    private readonly List<Task> _inFlightTasks = new();
    private readonly List<PreviewScope> _activePreviews = new();
    private readonly List<OperationScope> _activeOperations = new();
    private readonly List<WorkspaceScope> _attachedWorkspaces = new();
    private readonly ConcurrentDictionary<string, object> _perProjectCaches = new(StringComparer.Ordinal);
    private readonly Action<string>? _onTeardownStage;
    private readonly Action? _onAfterTeardown;
    private readonly TimeSpan? _teardownAwaitTimeout;
    private long _sessionGeneration;
    private long _previewGenerationCounter;
    private long _operationGenerationCounter;
    private int _teardownStarted;
    private int _teardownBlockIssued;
    private int _teardownCancelIssued;
    private int _teardownAwaitCompleted;
    private int _teardownPreviewsDisposed;
    private int _teardownCachesCleared;
    private int _teardownConnectionsClosed;
    private int _teardownFilesReleased;
    private List<OperationScope>? _pendingTeardownOperations;
    private List<PreviewScope>? _pendingTeardownPreviews;
    private List<WorkspaceScope>? _pendingTeardownWorkspaces;
    private List<Task>? _pendingTeardownTasks;
    private Task? _teardownTask;
    private IDisposable? _adaptiveProjectRegistration;
    private IDisposable? _shaderCacheRecoveryRegistration;

    public ProjectSessionScope(
        ApplicationScope applicationScope,
        long sessionGenerationId,
        string projectKey,
        string? projectRootPath,
        ProjectLaunchContext? projectContext,
        AppSettings settings,
        bool isLazyMode,
        AssetsManager assetsManager,
        SQLiteProjectIndexCache sqliteIndexCache,
        AssemblyLoader assemblyLoader,
        AssetLoadingService assetLoadingService,
        ProjectSessionCoordinatorService sessionCoordinator,
        PreviewResolutionCoordinatorService previewCoordinator,
        AssetNavigationHistory navigationHistory,
        ModBatchQueueService modBatchQueue,
        Action<string>? onTeardownStage = null,
        Action? onAfterTeardown = null,
        TimeSpan? teardownAwaitTimeout = null,
        Action<Exception>? onDisposalError = null)
        : base(
            scopeId: $"project-session-{sessionGenerationId}",
            generationId: sessionGenerationId,
            parentCancellationToken: applicationScope?.CancellationToken ?? CancellationToken.None,
            onDisposalError: onDisposalError)
    {
        _applicationScope = applicationScope ?? throw new ArgumentNullException(nameof(applicationScope));
        ProjectKey = projectKey ?? string.Empty;
        ProjectRootPath = projectRootPath ?? string.Empty;
        ProjectContext = projectContext;
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        IsLazyMode = isLazyMode;
        AssetsManager = assetsManager ?? throw new ArgumentNullException(nameof(assetsManager));
        SqliteIndexCache = sqliteIndexCache ?? throw new ArgumentNullException(nameof(sqliteIndexCache));
        AssemblyLoader = assemblyLoader ?? throw new ArgumentNullException(nameof(assemblyLoader));
        AssetLoadingService = assetLoadingService ?? throw new ArgumentNullException(nameof(assetLoadingService));
        SessionCoordinator = sessionCoordinator ?? throw new ArgumentNullException(nameof(sessionCoordinator));
        PreviewCoordinator = previewCoordinator ?? throw new ArgumentNullException(nameof(previewCoordinator));
        NavigationHistory = navigationHistory ?? throw new ArgumentNullException(nameof(navigationHistory));
        ModBatchQueue = modBatchQueue ?? throw new ArgumentNullException(nameof(modBatchQueue));
        ShaderSceneCache = new ShaderPreviewSceneCache(
            maxReaderEntries: ShaderPreviewSceneCache.DefaultMaxReaderEntries,
            maxTextureEntries: ShaderPreviewSceneCache.DefaultMaxTextureEntries,
            maxTextureBytes: ShaderPreviewSceneCache.SharedMaxTextureBytes,
            maxReaderBytes: ShaderPreviewSceneCache.SharedMaxReaderBytes);
        Selection = new ProjectSelectionState();
        LoadState = new ProjectLoadState();
        ExportState = new ProjectExportState();
        RelationCaches = new ProjectRelationCaches();
        SceneHierarchyState = new ProjectSceneHierarchyState();
        _sessionGeneration = sessionGenerationId;
        _onTeardownStage = onTeardownStage;
        _onAfterTeardown = onAfterTeardown;
        _teardownAwaitTimeout = teardownAwaitTimeout;

        var childScopeRegistered = false;
        var sessionRegistered = false;
        try
        {
            _applicationScope.RegisterChildScope(this);
            childScopeRegistered = true;
            _applicationScope.ActiveSessionRegistry.Register(this);
            sessionRegistered = true;
            _adaptiveProjectRegistration = _applicationScope.AdaptiveMemory.RegisterActiveProject();
            _shaderCacheRecoveryRegistration = _applicationScope.AdaptiveMemory.RegisterRecoveryParticipant(
                AvaloniaAdaptiveMemoryBridge.CreateShaderSceneCacheParticipant(
                    $"ShaderPreviewSceneCache.{ScopeId}",
                    ShaderSceneCache));
            ProjectSessionMemoryReclaimer.CancelPendingReclaim();
        }
        catch
        {
            try { ReleaseShaderCacheRecoveryRegistration(); } catch { }
            try { ReleaseAdaptiveProjectRegistration(); } catch { }
            if (sessionRegistered)
            {
                try { _applicationScope.ActiveSessionRegistry.Unregister(this); } catch { }
            }

            if (childScopeRegistered)
            {
                try { _applicationScope.UnregisterChildScope(this); } catch { }
            }

            throw;
        }
    }

    internal ApplicationScope ApplicationScope => _applicationScope;
    public string SessionId => ScopeId;
    public long SessionGenerationId => GenerationId;
    public long SessionGeneration => Interlocked.Read(ref _sessionGeneration);
    public string ProjectKey { get; }
    public string ProjectRootPath { get; }
    public ProjectLaunchContext? ProjectContext { get; }
    public AppSettings Settings { get; }
    public bool IsLazyMode { get; }
    public bool IsTearingDownOrDisposed => Volatile.Read(ref _teardownStarted) != 0 || IsDisposed;

    public AssetsManager AssetsManager { get; }
    public ProjectIndex ProjectIndex => AssetsManager.ProjectIndex;
    public SQLiteProjectIndexCache SqliteIndexCache { get; }
    public AssemblyLoader AssemblyLoader { get; }
    public AssetLoadingService AssetLoadingService { get; }
    public ProjectSessionCoordinatorService SessionCoordinator { get; }
    public PreviewResolutionCoordinatorService PreviewCoordinator { get; }
    public AssetNavigationHistory NavigationHistory { get; }
    public ModBatchQueueService ModBatchQueue { get; }
    internal ShaderPreviewSceneCache ShaderSceneCache { get; }
    public ProjectSelectionState Selection { get; }
    public ProjectLoadState LoadState { get; }
    public ProjectExportState ExportState { get; }
    public ProjectRelationCaches RelationCaches { get; }
    public ProjectSceneHierarchyState SceneHierarchyState { get; }

    public long AdvanceSessionGeneration() => Interlocked.Increment(ref _sessionGeneration);

    public ExecutionContextToken CreateExecutionToken(
        string tabId = "",
        long tabGeneration = 0L,
        long requestGeneration = 0L,
        string operationId = "")
        => new(
            SessionId: SessionId,
            SessionGeneration: SessionGeneration,
            TabId: tabId ?? string.Empty,
            TabGeneration: tabGeneration,
            RequestGeneration: requestGeneration,
            OperationId: operationId ?? string.Empty);

    public CancellationTokenSource CreateLinkedCancellationTokenSource(CancellationToken external = default)
        => external.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(CancellationToken, external)
            : CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);

    public ConcurrentDictionary<string, string> LazySourcePathBySerializedFile { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, string> LazySourceFileSearchCache { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, string> ResolvedSourcePathCache { get; } = new(StringComparer.OrdinalIgnoreCase);

    public TCache GetOrCreateCache<TCache>(string cacheKey, Func<TCache> factory) where TCache : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        ArgumentNullException.ThrowIfNull(factory);
        ThrowIfBlockingNewWork();

        return (TCache)_perProjectCaches.GetOrAdd(cacheKey, _ =>
        {
            var created = factory();
            if (created is IDisposable disposable)
            {
                TryTrackResource(disposable);
            }

            return created;
        });
    }

    public bool TryGetCache<TCache>(string cacheKey, out TCache? cache) where TCache : class
    {
        if (!string.IsNullOrWhiteSpace(cacheKey)
            && _perProjectCaches.TryGetValue(cacheKey, out var value)
            && value is TCache typed)
        {
            cache = typed;
            return true;
        }

        cache = null;
        return false;
    }

    public void RegisterInFlightTask(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_lifecycleLock)
        {
            ThrowIfBlockingNewWork();
            PruneCompletedTasksUnsafe();
            _inFlightTasks.Add(task);
        }
    }

    public PreviewScope CreatePreviewScope(string previewIdentity, string? assetKey = null, PreviewSurfaceKind surfaceKind = PreviewSurfaceKind.None)
    {
        lock (_lifecycleLock)
        {
            ThrowIfBlockingNewWork();
            var generation = Interlocked.Increment(ref _previewGenerationCounter);
            var scope = new PreviewScope(
                previewIdentity: previewIdentity,
                assetKey: assetKey ?? previewIdentity,
                generationId: generation,
                surfaceKind: surfaceKind,
                parentCancellationToken: CancellationToken,
                onDisposed: UnregisterPreviewScope)
            {
                ExecutionContext = CreateExecutionToken(
                    tabId: string.Empty,
                    tabGeneration: 0L,
                    requestGeneration: generation,
                    operationId: $"preview-{generation}")
            };
            _activePreviews.Add(scope);
            return scope;
        }
    }

    public OperationScope CreateOperationScope(
        TaskCenterCategory category,
        string title,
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
                ProjectKey = ProjectKey,
                ProjectRootPath = ProjectRootPath,
                SessionId = SessionId,
                SessionGeneration = SessionGeneration,
                ExternalCancellationToken = externalCancellationToken
            },
            externalCancellationToken);
    }

    public OperationScope CreateOperationScope(
        OperationDescriptor descriptor,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        lock (_lifecycleLock)
        {
            ThrowIfBlockingNewWork();
            var generation = Interlocked.Increment(ref _operationGenerationCounter);
            var mergedDescriptor = descriptor with
            {
                ProjectKey = !string.IsNullOrWhiteSpace(descriptor.ProjectKey) ? descriptor.ProjectKey : ProjectKey,
                ProjectRootPath = !string.IsNullOrWhiteSpace(descriptor.ProjectRootPath) ? descriptor.ProjectRootPath : ProjectRootPath,
                SessionId = !string.IsNullOrWhiteSpace(descriptor.SessionId) ? descriptor.SessionId : SessionId,
                SessionGeneration = descriptor.SessionGeneration > 0 ? descriptor.SessionGeneration : SessionGeneration
            };
            var executionContext = CreateExecutionToken(
                tabId: mergedDescriptor.TabId,
                tabGeneration: mergedDescriptor.TabGeneration,
                requestGeneration: mergedDescriptor.RequestGeneration);
            var scope = new OperationScope(
                taskCenter: _applicationScope.TaskCenter,
                fileSystem: _applicationScope.FileSystem,
                category: mergedDescriptor.Category,
                title: mergedDescriptor.Title,
                generationId: generation,
                projectSessionId: mergedDescriptor.SessionId,
                detail: mergedDescriptor.Detail,
                canCancel: mergedDescriptor.CanCancel,
                parentCancellationToken: CancellationToken,
                externalCancellationToken: externalCancellationToken,
                onDisposed: UnregisterOperationScope,
                onDisposalError: null,
                descriptor: mergedDescriptor,
                executionContext: executionContext,
                projectKey: mergedDescriptor.ProjectKey,
                resourceAccess: _applicationScope.ResourceAccess);
            _activeOperations.Add(scope);
            return scope;
        }
    }

    internal void AttachWorkspace(WorkspaceScope workspaceScope)
    {
        lock (_lifecycleLock)
        {
            ThrowIfBlockingNewWork();
            if (!_attachedWorkspaces.Contains(workspaceScope))
            {
                _attachedWorkspaces.Add(workspaceScope);
            }
        }
    }

    internal void DetachWorkspace(WorkspaceScope workspaceScope)
    {
        lock (_lifecycleLock)
        {
            _attachedWorkspaces.Remove(workspaceScope);
        }
    }

    public Task TeardownAsync() => TeardownAsync(awaitTimeoutOverride: null);

    internal Task TeardownAsync(TimeSpan? awaitTimeoutOverride)
    {
        lock (_lifecycleLock)
        {
            if (_teardownTask != null)
            {
                return _teardownTask;
            }

            Interlocked.Exchange(ref _teardownStarted, 1);
            _teardownTask = ExecuteTeardownCoreAsync(awaitTimeoutOverride);
            return _teardownTask;
        }
    }

    public override void Dispose()
    {
        try
        {
            if (SynchronizationContext.Current != null)
            {
                Task.Run(() => TeardownAsync()).GetAwaiter().GetResult();
            }
            else
            {
                TeardownAsync().GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            ReportDisposalError(ex);
        }

        base.Dispose();
    }

    public override async ValueTask DisposeAsync()
    {
        await TeardownAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    internal void BlockNewOperationsForTeardown()
    {
        if (Interlocked.Exchange(ref _teardownBlockIssued, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _teardownStarted, 1);
        AdvanceSessionGeneration();
        _onTeardownStage?.Invoke("block-new-ops");
    }

    internal void CancelPendingOperationsForTeardown()
    {
        BlockNewOperationsForTeardown();
        if (Interlocked.Exchange(ref _teardownCancelIssued, 1) != 0)
        {
            return;
        }

        _onTeardownStage?.Invoke("cancel");
        CancelScopeToken();
        try
        {
            if (_applicationScope.TaskCenter is ITaskCenterOperationService opTaskCenter)
            {
                opTaskCenter.CancelSessionTasks(SessionId);
            }
            else
            {
                _applicationScope.TaskCenterService.CancelSessionTasks(SessionId);
            }
        }
        catch (Exception ex)
        {
            ReportDisposalError(ex);
        }

        try { AssetLoadingService.StopIndexing(); } catch (Exception ex) { ReportDisposalError(ex); }

        List<OperationScope> operations;
        List<PreviewScope> previews;
        List<WorkspaceScope> workspaces;
        List<Task> tasksToAwait;
        lock (_lifecycleLock)
        {
            operations = new List<OperationScope>(_activeOperations);
            _activeOperations.Clear();
            previews = new List<PreviewScope>(_activePreviews);
            _activePreviews.Clear();
            workspaces = new List<WorkspaceScope>(_attachedWorkspaces);
            _attachedWorkspaces.Clear();
            tasksToAwait = _inFlightTasks.Where(static t => !t.IsCompleted).ToList();
            _inFlightTasks.Clear();
            _pendingTeardownOperations = operations;
            _pendingTeardownPreviews = previews;
            _pendingTeardownWorkspaces = workspaces;
            _pendingTeardownTasks = tasksToAwait;
        }

        var indexingTask = AssetLoadingService.ActiveIndexingTask;
        if (indexingTask != null && !indexingTask.IsCompleted)
        {
            tasksToAwait.Add(indexingTask);
        }

        for (var i = 0; i < operations.Count; i++)
        {
            operations[i].Cancel();
        }

        for (var i = 0; i < previews.Count; i++)
        {
            previews[i].Cancel();
        }
    }

    internal async Task AwaitInFlightTasksForTeardownAsync(TimeSpan? awaitTimeoutOverride)
    {
        if (Interlocked.Exchange(ref _teardownAwaitCompleted, 1) != 0)
        {
            return;
        }

        List<Task>? tasksToAwait;
        lock (_lifecycleLock)
        {
            tasksToAwait = _pendingTeardownTasks;
            _pendingTeardownTasks = null;
        }

        _onTeardownStage?.Invoke("await");
        if (tasksToAwait == null || tasksToAwait.Count == 0)
        {
            return;
        }

        var effectiveTimeout = awaitTimeoutOverride ?? _teardownAwaitTimeout;
        var allTasks = Task.WhenAll(tasksToAwait);
        if (effectiveTimeout.HasValue)
        {
            if (effectiveTimeout.Value <= TimeSpan.Zero)
            {
                AsyncTaskObserver.Observe(allTasks, "ProjectSessionScope.TeardownTasks");
            }
            else
            {
                using var delayCts = new CancellationTokenSource();
                try
                {
                    var delayTask = Task.Delay(effectiveTimeout.Value, delayCts.Token);
                    var completed = await Task.WhenAny(allTasks, delayTask).ConfigureAwait(false);
                    if (!ReferenceEquals(completed, allTasks))
                    {
                        AsyncTaskObserver.Observe(allTasks, "ProjectSessionScope.TeardownTasks");
                    }
                }
                catch
                {
                }
                finally
                {
                    try { delayCts.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
        }
        else
        {
            try
            {
                await allTasks.ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    internal async ValueTask DisposePreviewsAndOperationsForTeardownAsync(bool disposeWorkspaces = true)
    {
        if (Interlocked.Exchange(ref _teardownPreviewsDisposed, 1) != 0)
        {
            return;
        }

        List<OperationScope>? operations;
        List<PreviewScope>? previews;
        List<WorkspaceScope>? workspaces = null;
        lock (_lifecycleLock)
        {
            operations = _pendingTeardownOperations;
            previews = _pendingTeardownPreviews;
            _pendingTeardownOperations = null;
            _pendingTeardownPreviews = null;
            if (disposeWorkspaces)
            {
                workspaces = _pendingTeardownWorkspaces;
                _pendingTeardownWorkspaces = null;
            }
        }

        _onTeardownStage?.Invoke("dispose-previews");
        if (previews != null)
        {
            for (var i = previews.Count - 1; i >= 0; i--)
            {
                try { await previews[i].DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { ReportDisposalError(ex); }
            }
        }

        if (operations != null)
        {
            for (var i = operations.Count - 1; i >= 0; i--)
            {
                try { await operations[i].DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { ReportDisposalError(ex); }
            }
        }

        if (workspaces != null)
        {
            for (var i = workspaces.Count - 1; i >= 0; i--)
            {
                try { await workspaces[i].DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { ReportDisposalError(ex); }
            }
        }

        try { PreviewCoordinator.ClearActivePreview(); } catch (Exception ex) { ReportDisposalError(ex); }
    }

    internal async ValueTask DisposeWorkspacesForTeardownAsync()
    {
        List<WorkspaceScope>? workspaces;
        lock (_lifecycleLock)
        {
            workspaces = _pendingTeardownWorkspaces;
            _pendingTeardownWorkspaces = null;
        }

        if (workspaces != null)
        {
            for (var i = workspaces.Count - 1; i >= 0; i--)
            {
                try { await workspaces[i].DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { ReportDisposalError(ex); }
            }
        }
    }

    internal void ClearSessionCachesForTeardown()
    {
        if (Interlocked.Exchange(ref _teardownCachesCleared, 1) != 0)
        {
            return;
        }

        _onTeardownStage?.Invoke("clear-caches");
        LazySourcePathBySerializedFile.Clear();
        LazySourceFileSearchCache.Clear();
        ResolvedSourcePathCache.Clear();
        _perProjectCaches.Clear();
        Selection.Clear();
        LoadState.Reset();
        ExportState.Reset();
        RelationCaches.Clear();
        SceneHierarchyState.Reset();
        NavigationHistory.Clear();
        var canResetGlobalState = !ActiveSessionRegistry.HasOtherActiveSessions(this);
        ReleaseShaderCacheRecoveryRegistration();
        try { ShaderSceneCache.Clear(clearSharedSegmentCache: canResetGlobalState); } catch (Exception ex) { ReportDisposalError(ex); }
        lock (AssemblyLoader)
        {
            try { AssemblyLoader.Clear(); } catch (Exception ex) { ReportDisposalError(ex); }
        }
    }

    internal void CloseConnectionsForTeardown()
    {
        if (Interlocked.Exchange(ref _teardownConnectionsClosed, 1) != 0)
        {
            return;
        }

        _applicationScope.ActiveSessionRegistry.Unregister(this);
        ReleaseAdaptiveProjectRegistration();
        DisposeSafely(SqliteIndexCache);
        if (!ActiveSessionRegistry.HasActiveSessions)
        {
            try { SqliteConnection.ClearAllPools(); } catch (Exception ex) { ReportDisposalError(ex); }
            try { AssetStudio.Avalonia.Services.Lifecycle.OperationCoordinator.DrainDeferredPluginManagersIfNoActiveSessions(); } catch (Exception ex) { ReportDisposalError(ex); }
        }
    }

    internal void ReleaseFilesAndDisposeContextForTeardown()
    {
        if (Interlocked.Exchange(ref _teardownFilesReleased, 1) != 0)
        {
            return;
        }

        _onTeardownStage?.Invoke("release-handles");
        _applicationScope.ActiveSessionRegistry.Unregister(this);
        var canResetGlobalState = !ActiveSessionRegistry.HasActiveSessions;

        Resources.Dispose();
        DisposeSafely(PreviewCoordinator);
        DisposeSafely(SessionCoordinator);
        DisposeSafely(AssetLoadingService);
        try
        {
            AssetsManager.Dispose(resetSharedState: canResetGlobalState);
        }
        catch (Exception ex)
        {
            ReportDisposalError(ex);
        }

        _applicationScope.UnregisterChildScope(this);

        try
        {
            _onAfterTeardown?.Invoke();
        }
        catch (Exception ex)
        {
            ReportDisposalError(ex);
        }
    }

    private async Task ExecuteTeardownCoreAsync(TimeSpan? awaitTimeoutOverride)
    {
        BlockNewOperationsForTeardown();
        CancelPendingOperationsForTeardown();
        await AwaitInFlightTasksForTeardownAsync(awaitTimeoutOverride).ConfigureAwait(false);
        await DisposePreviewsAndOperationsForTeardownAsync(disposeWorkspaces: true).ConfigureAwait(false);
        await DisposeWorkspacesForTeardownAsync().ConfigureAwait(false);
        ClearSessionCachesForTeardown();
        CloseConnectionsForTeardown();
        ReleaseFilesAndDisposeContextForTeardown();
    }

    protected override void OnAfterDispose()
    {
        ReleaseShaderCacheRecoveryRegistration();
        ReleaseAdaptiveProjectRegistration();
        _applicationScope.ActiveSessionRegistry.Unregister(this);
        if (!ActiveSessionRegistry.HasActiveSessions)
        {
            try { AssetStudio.Avalonia.Services.Lifecycle.OperationCoordinator.DrainDeferredPluginManagersIfNoActiveSessions(); } catch (Exception ex) { ReportDisposalError(ex); }
        }
    }

    private void ReleaseAdaptiveProjectRegistration() =>
        Interlocked.Exchange(ref _adaptiveProjectRegistration, null)?.Dispose();

    private void ReleaseShaderCacheRecoveryRegistration() =>
        Interlocked.Exchange(ref _shaderCacheRecoveryRegistration, null)?.Dispose();

    private void ThrowIfBlockingNewWork()
    {
        if (IsTearingDownOrDisposed)
        {
            throw new ObjectDisposedException(nameof(ProjectSessionScope), "Project session is tearing down or already disposed.");
        }
    }

    private void PruneCompletedTasksUnsafe()
    {
        for (var i = _inFlightTasks.Count - 1; i >= 0; i--)
        {
            if (_inFlightTasks[i].IsCompleted)
            {
                _inFlightTasks.RemoveAt(i);
            }
        }
    }

    private void UnregisterPreviewScope(PreviewScope scope)
    {
        lock (_lifecycleLock)
        {
            _activePreviews.Remove(scope);
        }
    }

    private void UnregisterOperationScope(OperationScope scope)
    {
        lock (_lifecycleLock)
        {
            _activeOperations.Remove(scope);
        }
    }
}

public sealed class WorkspaceTabCameraState
{
    public bool HasPose { get; set; }
    public float PositionX { get; set; }
    public float PositionY { get; set; }
    public float PositionZ { get; set; }
    public float Yaw { get; set; }
    public float Pitch { get; set; }
    public float FieldOfViewDegrees { get; set; } = 60f;
    public double MoveSpeed { get; set; } = 8.0;
    public bool IsFreeCameraEnabled { get; set; } = true;
    public WorkspaceTabScene3DState? Scene3DState { get; set; }

    public WorkspaceTabCameraState Clone() => new()
    {
        HasPose = HasPose,
        PositionX = PositionX,
        PositionY = PositionY,
        PositionZ = PositionZ,
        Yaw = Yaw,
        Pitch = Pitch,
        FieldOfViewDegrees = FieldOfViewDegrees,
        MoveSpeed = MoveSpeed,
        IsFreeCameraEnabled = IsFreeCameraEnabled,
        Scene3DState = Scene3DState?.Clone()
    };
}

public sealed class WorkspaceTabAnimationState
{
    public string? ActiveClipUniqueId { get; set; }
    public double CurrentTimeSeconds { get; set; }
    public double PlaybackSpeed { get; set; } = 1.0;
    public bool IsPlaying { get; set; }
    public bool IsLooping { get; set; } = true;
    public Dictionary<string, float> BlendShapeWeights { get; } = new(StringComparer.Ordinal);

    public WorkspaceTabAnimationState Clone()
    {
        var clone = new WorkspaceTabAnimationState
        {
            ActiveClipUniqueId = ActiveClipUniqueId,
            CurrentTimeSeconds = CurrentTimeSeconds,
            PlaybackSpeed = PlaybackSpeed,
            IsPlaying = IsPlaying,
            IsLooping = IsLooping
        };
        foreach (var kv in BlendShapeWeights)
        {
            clone.BlendShapeWeights[kv.Key] = kv.Value;
        }

        return clone;
    }
}

public sealed class WorkspaceTabInspectorState
{
    public WorkspaceLeftTab ActiveLeftTab { get; set; } = WorkspaceLeftTab.AssetList;
    public WorkspaceRightTab ActiveRightTab { get; set; } = WorkspaceRightTab.Preview;
    public string SearchQuery { get; set; } = string.Empty;
    public string? SortColumn { get; set; }
    public bool SortDescending { get; set; }
    public HashSet<ClassIDType> SelectedClassTypes { get; } = new();
    public HashSet<string> ExpandedInspectorSections { get; } = new(StringComparer.Ordinal);
    public bool IsPreviewInfoExpanded { get; set; } = true;

    public WorkspaceTabInspectorState Clone()
    {
        var clone = new WorkspaceTabInspectorState
        {
            ActiveLeftTab = ActiveLeftTab,
            ActiveRightTab = ActiveRightTab,
            SearchQuery = SearchQuery,
            SortColumn = SortColumn,
            SortDescending = SortDescending,
            IsPreviewInfoExpanded = IsPreviewInfoExpanded
        };
        foreach (var type in SelectedClassTypes)
        {
            clone.SelectedClassTypes.Add(type);
        }
        foreach (var section in ExpandedInspectorSections)
        {
            clone.ExpandedInspectorSections.Add(section);
        }

        return clone;
    }
}

public sealed record WorkspaceTabStateSnapshot(
    string TabId,
    string? SelectedAssetUniqueId,
    long SelectedAssetPathId,
    double AssetListScrollOffset,
    double SceneTreeScrollOffset,
    double ContainerTreeScrollOffset,
    IReadOnlyList<string> ExpandedHierarchyNodeIds,
    WorkspaceTabCameraState CameraState,
    WorkspaceTabAnimationState AnimationState,
    WorkspaceTabInspectorState InspectorState,
    string? ActiveDockedEditorKind,
    string? ActiveDockedEditorTargetId,
    bool HasUnsavedDockedEditorChanges);

public enum TabLifecycleState
{
    Active = 0,
    Suspending = 1,
    Suspended = 2,
    Resuming = 3,
    Disposed = 4
}

public sealed class WorkspaceTabScope : CompositionScopeBase
{
    private readonly Action<WorkspaceTabScope>? _onDisposed;
    private readonly object _previewLock = new();
    private readonly object _lifecycleLock = new();
    private readonly object _leaseLock = new();
    private readonly List<IDisposable> _sharedLeases = new();
    private readonly Queue<(TabLifecycleState Previous, TabLifecycleState Next, Action<TabLifecycleState, TabLifecycleState> Handlers)> _lifecycleNotifications = new();
    private bool _isDispatchingLifecycleNotifications;
    private ProjectSessionScope? _projectSession;
    private PreviewScope? _activePreviewScope;
    private long _tabGeneration;
    private long _previewGenerationCounter;
    private TabLifecycleState _lifecycleState = TabLifecycleState.Active;

    public WorkspaceTabScope(
        string tabId,
        long generationId,
        CancellationToken parentCancellationToken = default,
        WorkspaceTabContext? initialContext = null,
        Action<WorkspaceTabScope>? onDisposed = null,
        Action<Exception>? onDisposalError = null)
        : base($"workspace-tab-{tabId}", generationId, parentCancellationToken, onDisposalError)
    {
        TabId = string.IsNullOrWhiteSpace(tabId) ? Guid.NewGuid().ToString("N") : tabId.Trim();
        _tabGeneration = generationId;
        _onDisposed = onDisposed;
        ExpandedHierarchyNodeIds = new HashSet<string>(StringComparer.Ordinal);
        CameraState = new WorkspaceTabCameraState();
        AnimationState = new WorkspaceTabAnimationState();
        InspectorState = new WorkspaceTabInspectorState();
        LocalEditorHistory = new UndoRedoHistory();

        if (initialContext != null)
        {
            var normalized = initialContext.Normalize();
            SelectedAssetUniqueId = string.IsNullOrWhiteSpace(normalized.AssetUniqueId) ? null : normalized.AssetUniqueId;
            SelectedAssetPathId = normalized.PathId;
            InspectorState.ActiveLeftTab = normalized.ActiveLeftTab;
            InspectorState.ActiveRightTab = normalized.ActiveRightTab;
            InspectorState.SearchQuery = normalized.SearchQuery;
            if (normalized.Scene3DState != null)
            {
                CameraState.Scene3DState = normalized.Scene3DState.Clone();
                CameraState.HasPose = normalized.Scene3DState.HasCameraPose;
                CameraState.PositionX = normalized.Scene3DState.CameraPosX;
                CameraState.PositionY = normalized.Scene3DState.CameraPosY;
                CameraState.PositionZ = normalized.Scene3DState.CameraPosZ;
                CameraState.Yaw = normalized.Scene3DState.CameraYaw;
                CameraState.Pitch = normalized.Scene3DState.CameraPitch;
                CameraState.MoveSpeed = normalized.Scene3DState.CameraMoveSpeed;
                CameraState.IsFreeCameraEnabled = normalized.Scene3DState.IsFreeCameraEnabled;
            }
        }
    }

    public event Action<TabLifecycleState, TabLifecycleState>? LifecycleStateChanged;

    public string TabId { get; }
    public long TabGeneration => Interlocked.Read(ref _tabGeneration);

    public TabLifecycleState LifecycleState
    {
        get
        {
            lock (_lifecycleLock)
            {
                return IsDisposed ? TabLifecycleState.Disposed : _lifecycleState;
            }
        }
    }

    public int AttachedLeaseCount
    {
        get
        {
            lock (_leaseLock)
            {
                return _sharedLeases.Count;
            }
        }
    }

    public string? SelectedAssetUniqueId { get; set; }
    public long SelectedAssetPathId { get; set; }
    public double AssetListScrollOffset { get; set; }
    public double SceneTreeScrollOffset { get; set; }
    public double ContainerTreeScrollOffset { get; set; }
    public HashSet<string> ExpandedHierarchyNodeIds { get; }
    public WorkspaceTabCameraState CameraState { get; set; }
    public WorkspaceTabAnimationState AnimationState { get; set; }
    public WorkspaceTabInspectorState InspectorState { get; set; }
    public UndoRedoHistory LocalEditorHistory { get; }
    public string? ActiveDockedEditorKind { get; set; }
    public string? ActiveDockedEditorTargetId { get; set; }
    public bool HasUnsavedDockedEditorChanges { get; set; }

    public PreviewScope? ActivePreviewScope
    {
        get
        {
            lock (_previewLock)
            {
                return _activePreviewScope;
            }
        }
    }

    internal void BindProjectSession(ProjectSessionScope? projectSession)
    {
        lock (_lifecycleLock)
        {
            _projectSession = projectSession;
        }
    }

    public long AdvanceTabGeneration() => Interlocked.Increment(ref _tabGeneration);

    public bool Suspend()
    {
        bool shouldDrain;
        lock (_lifecycleLock)
        {
            if (IsDisposed || _lifecycleState == TabLifecycleState.Suspended || _lifecycleState == TabLifecycleState.Disposed)
            {
                return false;
            }

            var previous = _lifecycleState;
            _lifecycleState = TabLifecycleState.Suspending;
            shouldDrain = EnqueueLifecycleTransitionLocked(LifecycleStateChanged, previous, TabLifecycleState.Suspending);

            Interlocked.Increment(ref _tabGeneration);
            _lifecycleState = TabLifecycleState.Suspended;
            shouldDrain |= EnqueueLifecycleTransitionLocked(LifecycleStateChanged, TabLifecycleState.Suspending, TabLifecycleState.Suspended);
        }

        if (shouldDrain)
        {
            DrainLifecycleTransitions();
        }

        return true;
    }

    public bool Resume()
    {
        bool shouldDrain;
        lock (_lifecycleLock)
        {
            if (IsDisposed || _lifecycleState == TabLifecycleState.Active || _lifecycleState == TabLifecycleState.Disposed)
            {
                return false;
            }

            var previous = _lifecycleState;
            _lifecycleState = TabLifecycleState.Resuming;
            shouldDrain = EnqueueLifecycleTransitionLocked(LifecycleStateChanged, previous, TabLifecycleState.Resuming);

            _lifecycleState = TabLifecycleState.Active;
            shouldDrain |= EnqueueLifecycleTransitionLocked(LifecycleStateChanged, TabLifecycleState.Resuming, TabLifecycleState.Active);
        }

        if (shouldDrain)
        {
            DrainLifecycleTransitions();
        }

        return true;
    }

    private bool EnqueueLifecycleTransitionLocked(
        Action<TabLifecycleState, TabLifecycleState>? handlers,
        TabLifecycleState previousState,
        TabLifecycleState nextState)
    {
        if (handlers == null)
        {
            return false;
        }

        _lifecycleNotifications.Enqueue((previousState, nextState, handlers));
        if (_isDispatchingLifecycleNotifications)
        {
            return false;
        }

        _isDispatchingLifecycleNotifications = true;
        return true;
    }

    private void DrainLifecycleTransitions()
    {
        var completed = false;
        try
        {
            while (true)
            {
                (TabLifecycleState Previous, TabLifecycleState Next, Action<TabLifecycleState, TabLifecycleState> Handlers) entry;
                lock (_lifecycleLock)
                {
                    if (_lifecycleNotifications.Count == 0)
                    {
                        _isDispatchingLifecycleNotifications = false;
                        completed = true;
                        return;
                    }

                    entry = _lifecycleNotifications.Dequeue();
                }

                InvokeLifecycleStateChangedSafely(entry.Handlers, entry.Previous, entry.Next);
            }
        }
        finally
        {
            if (!completed)
            {
                lock (_lifecycleLock)
                {
                    _isDispatchingLifecycleNotifications = false;
                }
            }
        }
    }

    private void InvokeLifecycleStateChangedSafely(
        Action<TabLifecycleState, TabLifecycleState>? handlers,
        TabLifecycleState previousState,
        TabLifecycleState nextState)
    {
        if (handlers == null)
        {
            return;
        }

        var invocationList = handlers.GetInvocationList();
        for (var i = 0; i < invocationList.Length; i++)
        {
            try
            {
                ((Action<TabLifecycleState, TabLifecycleState>)invocationList[i])(previousState, nextState);
            }
            catch (Exception ex)
            {
                ReportDisposalError(ex);
            }
        }
    }

    public ExecutionContextToken CreateExecutionToken(long requestGeneration = 0L, string operationId = "")
    {
        ProjectSessionScope? session;
        lock (_lifecycleLock)
        {
            session = _projectSession;
        }

        return new ExecutionContextToken(
            SessionId: session?.SessionId ?? string.Empty,
            SessionGeneration: session?.SessionGeneration ?? 0L,
            TabId: TabId,
            TabGeneration: TabGeneration,
            RequestGeneration: requestGeneration,
            OperationId: operationId ?? string.Empty);
    }

    public void AttachSharedLease(IDisposable lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_leaseLock)
        {
            if (IsDisposed)
            {
                DisposeSafely(lease);
                throw new ObjectDisposedException(nameof(WorkspaceTabScope));
            }

            _sharedLeases.Add(lease);
        }
    }

    public PreviewScope BeginPreview(string previewIdentity, string? assetKey = null, PreviewSurfaceKind surfaceKind = PreviewSurfaceKind.None)
    {
        PreviewScope? previous;
        PreviewScope next;
        lock (_previewLock)
        {
            ThrowIfScopeDisposed();
            previous = _activePreviewScope;
            var gen = Interlocked.Increment(ref _previewGenerationCounter);
            next = new PreviewScope(
                previewIdentity: previewIdentity,
                assetKey: assetKey ?? previewIdentity,
                generationId: gen,
                surfaceKind: surfaceKind,
                parentCancellationToken: CancellationToken)
            {
                TabId = TabId,
                ExecutionContext = CreateExecutionToken(gen, $"preview-{gen}")
            };
            _activePreviewScope = next;
        }

        DisposeSafely(previous);
        return next;
    }

    public void ClearPreview()
    {
        PreviewScope? previous;
        lock (_previewLock)
        {
            previous = _activePreviewScope;
            _activePreviewScope = null;
        }

        DisposeSafely(previous);
    }

    public WorkspaceTabStateSnapshot CaptureSnapshot()
    {
        return new WorkspaceTabStateSnapshot(
            TabId: TabId,
            SelectedAssetUniqueId: SelectedAssetUniqueId,
            SelectedAssetPathId: SelectedAssetPathId,
            AssetListScrollOffset: AssetListScrollOffset,
            SceneTreeScrollOffset: SceneTreeScrollOffset,
            ContainerTreeScrollOffset: ContainerTreeScrollOffset,
            ExpandedHierarchyNodeIds: ExpandedHierarchyNodeIds.OrderBy(static id => id, StringComparer.Ordinal).ToArray(),
            CameraState: CameraState.Clone(),
            AnimationState: AnimationState.Clone(),
            InspectorState: InspectorState.Clone(),
            ActiveDockedEditorKind: ActiveDockedEditorKind,
            ActiveDockedEditorTargetId: ActiveDockedEditorTargetId,
            HasUnsavedDockedEditorChanges: HasUnsavedDockedEditorChanges);
    }

    public void RestoreSnapshot(WorkspaceTabStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        SelectedAssetUniqueId = snapshot.SelectedAssetUniqueId;
        SelectedAssetPathId = snapshot.SelectedAssetPathId;
        AssetListScrollOffset = snapshot.AssetListScrollOffset;
        SceneTreeScrollOffset = snapshot.SceneTreeScrollOffset;
        ContainerTreeScrollOffset = snapshot.ContainerTreeScrollOffset;
        ExpandedHierarchyNodeIds.Clear();
        for (var i = 0; i < snapshot.ExpandedHierarchyNodeIds.Count; i++)
        {
            ExpandedHierarchyNodeIds.Add(snapshot.ExpandedHierarchyNodeIds[i]);
        }

        CameraState = snapshot.CameraState.Clone();
        AnimationState = snapshot.AnimationState.Clone();
        InspectorState = snapshot.InspectorState.Clone();
        ActiveDockedEditorKind = snapshot.ActiveDockedEditorKind;
        ActiveDockedEditorTargetId = snapshot.ActiveDockedEditorTargetId;
        HasUnsavedDockedEditorChanges = snapshot.HasUnsavedDockedEditorChanges;
    }

    protected override void OnBeforeDispose()
    {
        bool shouldDrain = false;
        lock (_lifecycleLock)
        {
            var previousState = _lifecycleState;
            _lifecycleState = TabLifecycleState.Disposed;
            Interlocked.Increment(ref _tabGeneration);
            if (previousState != TabLifecycleState.Disposed)
            {
                shouldDrain = EnqueueLifecycleTransitionLocked(LifecycleStateChanged, previousState, TabLifecycleState.Disposed);
            }
            LifecycleStateChanged = null;
        }

        if (shouldDrain)
        {
            DrainLifecycleTransitions();
        }

        List<IDisposable> leasesToRelease;
        lock (_leaseLock)
        {
            leasesToRelease = new List<IDisposable>(_sharedLeases);
            _sharedLeases.Clear();
        }

        for (var i = leasesToRelease.Count - 1; i >= 0; i--)
        {
            DisposeSafely(leasesToRelease[i]);
        }

        ClearPreview();
        LocalEditorHistory.Clear();
        ExpandedHierarchyNodeIds.Clear();
        AnimationState.BlendShapeWeights.Clear();
        InspectorState.SelectedClassTypes.Clear();
        InspectorState.ExpandedInspectorSections.Clear();
    }

    protected override void OnAfterDispose()
    {
        _onDisposed?.Invoke(this);
    }
}

public sealed class WorkspaceScope : CompositionScopeBase
{
    private readonly ApplicationScope _applicationScope;
    private readonly object _tabsLock = new();
    private readonly Dictionary<string, WorkspaceTabScope> _tabScopes = new(StringComparer.Ordinal);
    private WorkspaceTabScope? _activeTabScope;
    private long _tabGenerationCounter;

    public WorkspaceScope(
        ApplicationScope applicationScope,
        long generationId,
        ProjectSessionScope? projectSession,
        IDialogService dialogService,
        IClipboardService? clipboard,
        IWindowInteractionHost? windowHost,
        WorkspaceLayoutViewModel layout,
        WorkspaceTabsViewModel tabs,
        SessionRecoveryViewModel sessionRecovery,
        WindowOptionsViewModel options,
        EditHistoryViewModel editHistory,
        Action<Exception>? onDisposalError = null)
        : base(
            scopeId: $"workspace-{generationId}",
            generationId: generationId,
            parentCancellationToken: projectSession?.CancellationToken ?? applicationScope?.CancellationToken ?? CancellationToken.None,
            onDisposalError: onDisposalError)
    {
        _applicationScope = applicationScope ?? throw new ArgumentNullException(nameof(applicationScope));
        ProjectSession = projectSession;
        DialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        Clipboard = clipboard;
        WindowHost = windowHost;
        Layout = layout ?? throw new ArgumentNullException(nameof(layout));
        Tabs = tabs ?? throw new ArgumentNullException(nameof(tabs));
        SessionRecovery = sessionRecovery ?? throw new ArgumentNullException(nameof(sessionRecovery));
        Options = options ?? throw new ArgumentNullException(nameof(options));
        EditHistory = editHistory ?? throw new ArgumentNullException(nameof(editHistory));

        TrackResource(Tabs);

        if (projectSession != null)
        {
            projectSession.AttachWorkspace(this);
        }
        else
        {
            _applicationScope.RegisterChildScope(this);
        }
    }

    public string WorkspaceId => ScopeId;
    public ProjectSessionScope? ProjectSession { get; }
    public IDialogService DialogService { get; }
    public IClipboardService? Clipboard { get; }
    public IWindowInteractionHost? WindowHost { get; }
    public WorkspaceLayoutViewModel Layout { get; }
    public WorkspaceTabsViewModel Tabs { get; }
    public SessionRecoveryViewModel SessionRecovery { get; }
    public WindowOptionsViewModel Options { get; }
    public EditHistoryViewModel EditHistory { get; }

    public WorkspaceTabScope? ActiveTabScope
    {
        get
        {
            lock (_tabsLock)
            {
                return _activeTabScope;
            }
        }
    }

    public IReadOnlyCollection<WorkspaceTabScope> OpenTabScopes
    {
        get
        {
            lock (_tabsLock)
            {
                return _tabScopes.Values.ToArray();
            }
        }
    }

    public WorkspaceTabScope CreateTabScope(string tabId, WorkspaceTabContext? initialContext = null, bool activate = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        WorkspaceTabScope? previousActive = null;
        WorkspaceTabScope result;
        var shouldSuspendResult = false;
        var shouldResumeResult = false;

        lock (_tabsLock)
        {
            ThrowIfScopeDisposed();
            if (_tabScopes.TryGetValue(tabId, out var existing) && !existing.IsDisposed)
            {
                if (activate && !ReferenceEquals(_activeTabScope, existing))
                {
                    previousActive = _activeTabScope;
                    _activeTabScope = existing;
                    shouldResumeResult = true;
                }

                result = existing;
            }
            else
            {
                var gen = Interlocked.Increment(ref _tabGenerationCounter);
                var tabScope = new WorkspaceTabScope(
                    tabId: tabId,
                    generationId: gen,
                    parentCancellationToken: CancellationToken,
                    initialContext: initialContext,
                    onDisposed: OnTabScopeDisposed);
                tabScope.BindProjectSession(ProjectSession);
                _tabScopes[tabId] = tabScope;
                if (activate || _activeTabScope == null)
                {
                    if (!ReferenceEquals(_activeTabScope, tabScope))
                    {
                        previousActive = _activeTabScope;
                    }

                    _activeTabScope = tabScope;
                }
                else
                {
                    shouldSuspendResult = true;
                }

                result = tabScope;
            }
        }

        previousActive?.Suspend();
        if (shouldSuspendResult)
        {
            result.Suspend();
        }
        else if (shouldResumeResult)
        {
            result.Resume();
        }

        return result;
    }

    public WorkspaceTabScope? GetTabScope(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId))
        {
            return null;
        }

        lock (_tabsLock)
        {
            return _tabScopes.TryGetValue(tabId, out var scope) ? scope : null;
        }
    }

    public bool ActivateTabScope(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId))
        {
            return false;
        }

        WorkspaceTabScope? previousActive;
        WorkspaceTabScope target;
        lock (_tabsLock)
        {
            if (!_tabScopes.TryGetValue(tabId, out var scope) || scope.IsDisposed)
            {
                return false;
            }

            if (ReferenceEquals(_activeTabScope, scope))
            {
                target = scope;
                previousActive = null;
            }
            else
            {
                previousActive = _activeTabScope;
                _activeTabScope = scope;
                target = scope;
            }
        }

        previousActive?.Suspend();
        target.Resume();
        return true;
    }

    public bool CloseTabScope(string tabId)
    {
        WorkspaceTabScope? scope;
        WorkspaceTabScope? nextActive = null;
        lock (_tabsLock)
        {
            if (!_tabScopes.TryGetValue(tabId, out scope))
            {
                return false;
            }

            _tabScopes.Remove(tabId);
            if (ReferenceEquals(_activeTabScope, scope))
            {
                _activeTabScope = _tabScopes.Values.FirstOrDefault();
                nextActive = _activeTabScope;
            }
        }

        DisposeSafely(scope);
        nextActive?.Resume();
        return true;
    }

    protected override void OnBeforeDispose()
    {
        List<WorkspaceTabScope> scopes;
        lock (_tabsLock)
        {
            scopes = _tabScopes.Values.ToList();
            _tabScopes.Clear();
            _activeTabScope = null;
        }

        for (var i = scopes.Count - 1; i >= 0; i--)
        {
            DisposeSafely(scopes[i]);
        }
    }

    protected override async ValueTask OnBeforeDisposeAsync()
    {
        List<WorkspaceTabScope> scopes;
        lock (_tabsLock)
        {
            scopes = _tabScopes.Values.ToList();
            _tabScopes.Clear();
            _activeTabScope = null;
        }

        for (var i = scopes.Count - 1; i >= 0; i--)
        {
            try
            {
                await scopes[i].DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReportDisposalError(ex);
            }
        }
    }

    protected override void OnAfterDispose()
    {
        if (ProjectSession != null)
        {
            ProjectSession.DetachWorkspace(this);
        }
        else
        {
            _applicationScope.UnregisterChildScope(this);
        }
    }

    private void OnTabScopeDisposed(WorkspaceTabScope tabScope)
    {
        WorkspaceTabScope? nextActive = null;
        lock (_tabsLock)
        {
            if (_tabScopes.TryGetValue(tabScope.TabId, out var current) && ReferenceEquals(current, tabScope))
            {
                _tabScopes.Remove(tabScope.TabId);
            }

            if (ReferenceEquals(_activeTabScope, tabScope))
            {
                _activeTabScope = _tabScopes.Values.FirstOrDefault();
                nextActive = _activeTabScope;
            }
        }

        nextActive?.Resume();
    }
}

public sealed class PreviewScope : CompositionScopeBase
{
    private readonly Action<PreviewScope>? _onDisposed;
    private long _estimatedManagedBytes;
    private long _estimatedGpuBytes;

    public PreviewScope(
        string previewIdentity,
        string assetKey,
        long generationId,
        PreviewSurfaceKind surfaceKind = PreviewSurfaceKind.None,
        CancellationToken parentCancellationToken = default,
        Action<PreviewScope>? onDisposed = null,
        Action<Exception>? onDisposalError = null)
        : base($"preview-{generationId}", generationId, parentCancellationToken, onDisposalError)
    {
        PreviewIdentity = previewIdentity ?? string.Empty;
        AssetKey = assetKey ?? string.Empty;
        SurfaceKind = surfaceKind;
        _onDisposed = onDisposed;
    }

    public string PreviewIdentity { get; }
    public string AssetKey { get; }
    public PreviewSurfaceKind SurfaceKind { get; set; }
    public long PreviewGeneration => GenerationId;
    public ExecutionContextToken? ExecutionContext { get; set; }
    public string? TabId { get; set; }
    public long EstimatedManagedBytes => Interlocked.Read(ref _estimatedManagedBytes);
    public long EstimatedGpuBytes => Interlocked.Read(ref _estimatedGpuBytes);
    public int AcquiredResourceCount => Resources.ResourceCount;

    public void Cancel() => CancelScopeToken();

    public void RecordMemoryMetrics(long managedBytes, long gpuBytes)
    {
        Interlocked.Exchange(ref _estimatedManagedBytes, Math.Max(0L, managedBytes));
        Interlocked.Exchange(ref _estimatedGpuBytes, Math.Max(0L, gpuBytes));
    }

    public T AcquireResource<T>(T resource, long estimatedManagedBytes = 0, long estimatedGpuBytes = 0)
        where T : class, IDisposable
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (IsDisposed || CancellationToken.IsCancellationRequested)
        {
            DisposeSafely(resource);
            throw new ObjectDisposedException(nameof(PreviewScope), "Preview scope has been cancelled or disposed.");
        }

        TrackResource(resource);
        if (estimatedManagedBytes > 0)
        {
            Interlocked.Add(ref _estimatedManagedBytes, estimatedManagedBytes);
        }

        if (estimatedGpuBytes > 0)
        {
            Interlocked.Add(ref _estimatedGpuBytes, estimatedGpuBytes);
        }

        return resource;
    }

    public bool TryAcquireResource<T>(T? resource, long estimatedManagedBytes = 0, long estimatedGpuBytes = 0)
        where T : class, IDisposable
    {
        if (resource == null)
        {
            return false;
        }

        if (IsDisposed || CancellationToken.IsCancellationRequested)
        {
            DisposeSafely(resource);
            return false;
        }

        if (!TryTrackResource(resource))
        {
            return false;
        }

        if (estimatedManagedBytes > 0)
        {
            Interlocked.Add(ref _estimatedManagedBytes, estimatedManagedBytes);
        }

        if (estimatedGpuBytes > 0)
        {
            Interlocked.Add(ref _estimatedGpuBytes, estimatedGpuBytes);
        }

        return true;
    }

    protected override void OnAfterDispose()
    {
        Interlocked.Exchange(ref _estimatedManagedBytes, 0);
        Interlocked.Exchange(ref _estimatedGpuBytes, 0);
        _onDisposed?.Invoke(this);
    }
}

public sealed class RenderDeviceScope : CompositionScopeBase
{
    private readonly ApplicationScope _applicationScope;
    private readonly object _deviceLock = new();
    private readonly Queue<Action> _deferredDestructions = new();
    private IDisposable? _activeDevice;
    private ShaderPreviewBackendKind? _activeBackend;
    private string _backendName = string.Empty;
    private long _deviceEpoch;

    public RenderDeviceScope(
        ApplicationScope applicationScope,
        long generationId,
        string? label = null,
        Action<Exception>? onDisposalError = null)
        : base(
            scopeId: string.IsNullOrWhiteSpace(label) ? $"render-device-{generationId}" : $"render-device-{label.Trim()}-{generationId}",
            generationId: generationId,
            parentCancellationToken: applicationScope?.CancellationToken ?? CancellationToken.None,
            onDisposalError: onDisposalError)
    {
        _applicationScope = applicationScope ?? throw new ArgumentNullException(nameof(applicationScope));
        _applicationScope.RegisterChildScope(this);
    }

    public event Action<ShaderPreviewBackendKind?, ShaderPreviewBackendKind?, long>? BackendSwitched;

    public ShaderPreviewBackendKind? ActiveBackend
    {
        get
        {
            lock (_deviceLock)
            {
                return _activeBackend;
            }
        }
    }

    public string BackendName
    {
        get
        {
            lock (_deviceLock)
            {
                return _backendName;
            }
        }
    }

    public long DeviceEpoch => Interlocked.Read(ref _deviceEpoch);

    public bool HasDevice
    {
        get
        {
            lock (_deviceLock)
            {
                return _activeDevice != null;
            }
        }
    }

    public int DeferredDestructionQueueCount
    {
        get
        {
            lock (_deviceLock)
            {
                return _deferredDestructions.Count;
            }
        }
    }

    internal IShaderPreviewDevice? ShaderPreviewDevice
    {
        get
        {
            lock (_deviceLock)
            {
                return _activeDevice as IShaderPreviewDevice;
            }
        }
    }

    public bool IsCurrentEpoch(long epoch) => DeviceEpoch == epoch && !IsDisposed;

    public void AttachDevice(IDisposable device, ShaderPreviewBackendKind backend, string? backendName = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        SwitchBackend(backend, backendName ?? backend.ToString(), device);
    }

    public void EnqueueDeferredDestruction(IDisposable? resource)
    {
        if (resource == null)
        {
            return;
        }

        EnqueueDeferredDestruction(resource.Dispose);
    }

    public void EnqueueDeferredDestruction(Action releaseAction)
    {
        ArgumentNullException.ThrowIfNull(releaseAction);
        if (IsDisposed)
        {
            ExecuteDeferredActionSafely(releaseAction);
            return;
        }

        lock (_deviceLock)
        {
            if (IsDisposed)
            {
                ExecuteDeferredActionSafely(releaseAction);
                return;
            }

            _deferredDestructions.Enqueue(releaseAction);
        }
    }

    public int FlushDeferredDestructions()
    {
        Action[] batch;
        lock (_deviceLock)
        {
            if (_deferredDestructions.Count == 0)
            {
                return 0;
            }

            batch = _deferredDestructions.ToArray();
            _deferredDestructions.Clear();
        }

        for (var i = 0; i < batch.Length; i++)
        {
            ExecuteDeferredActionSafely(batch[i]);
        }

        return batch.Length;
    }

    public void SwitchBackend(
        ShaderPreviewBackendKind? nextBackend,
        string? backendName = null,
        IDisposable? nextDevice = null)
    {
        ThrowIfScopeDisposed();

        ShaderPreviewBackendKind? previousBackend;
        IDisposable? previousDevice;
        Action[] pendingReleases;
        long nextEpoch;

        lock (_deviceLock)
        {
            previousBackend = _activeBackend;
            previousDevice = _activeDevice;
            pendingReleases = _deferredDestructions.ToArray();
            _deferredDestructions.Clear();

            _activeDevice = nextDevice;
            _activeBackend = nextBackend;
            _backendName = backendName ?? nextBackend?.ToString() ?? string.Empty;
            nextEpoch = Interlocked.Increment(ref _deviceEpoch);
        }

        for (var i = 0; i < pendingReleases.Length; i++)
        {
            ExecuteDeferredActionSafely(pendingReleases[i]);
        }

        if (!ReferenceEquals(previousDevice, nextDevice))
        {
            DisposeSafely(previousDevice);
        }

        BackendSwitched?.Invoke(previousBackend, nextBackend, nextEpoch);
    }

    protected override void OnBeforeDispose()
    {
        IDisposable? deviceToDispose;
        lock (_deviceLock)
        {
            deviceToDispose = _activeDevice;
            _activeDevice = null;
            _activeBackend = null;
            _backendName = string.Empty;
            Interlocked.Increment(ref _deviceEpoch);
        }

        FlushDeferredDestructions();
        DisposeSafely(deviceToDispose);
    }

    protected override void OnAfterDispose()
    {
        _applicationScope.UnregisterChildScope(this);
    }

    private void ExecuteDeferredActionSafely(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            ReportDisposalError(ex);
        }
    }
}

public sealed class OperationScope : CompositionScopeBase
{
    private readonly IFileSystemService _fileSystem;
    private readonly Action<OperationScope>? _onDisposed;
    private readonly object _tempCleanupsLock = new();
    private readonly List<TempCleanupEntry> _tempCleanups = new();
    private readonly CancellationTokenSource? _linkedExternalCts;
    private readonly CancellationTokenSource _linkedOperationCts;
    private readonly CancellationToken _linkedOperationToken;
    private int _scopeCancelled;
    private int _completedOrTerminated;

    public OperationScope(
        ITaskCenterService taskCenter,
        IFileSystemService fileSystem,
        TaskCenterCategory category,
        string title,
        long generationId,
        string? projectSessionId = null,
        string? detail = null,
        bool canCancel = true,
        CancellationToken parentCancellationToken = default,
        CancellationToken externalCancellationToken = default,
        Action<OperationScope>? onDisposed = null,
        Action<Exception>? onDisposalError = null)
        : this(
            taskCenter,
            fileSystem,
            category,
            title,
            generationId,
            projectSessionId,
            detail,
            canCancel,
            parentCancellationToken,
            externalCancellationToken,
            onDisposed,
            onDisposalError,
            descriptor: null,
            executionContext: null,
            projectKey: null,
            resourceAccess: null)
    {
    }

    public OperationScope(
        ITaskCenterService taskCenter,
        IFileSystemService fileSystem,
        TaskCenterCategory category,
        string title,
        long generationId,
        string? projectSessionId,
        string? detail,
        bool canCancel,
        CancellationToken parentCancellationToken,
        CancellationToken externalCancellationToken,
        Action<OperationScope>? onDisposed,
        Action<Exception>? onDisposalError,
        OperationDescriptor? descriptor,
        ExecutionContextToken? executionContext,
        string? projectKey,
        ResourceAccessCoordinator? resourceAccess)
        : base($"operation-{generationId}", generationId, parentCancellationToken, onDisposalError)
    {
        ArgumentNullException.ThrowIfNull(taskCenter);
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _onDisposed = onDisposed;
        Category = category;
        Title = string.IsNullOrWhiteSpace(title) ? category.ToString() : title.Trim();
        var effectiveSessionId = !string.IsNullOrWhiteSpace(descriptor?.SessionId)
            ? descriptor.SessionId
            : projectSessionId;
        ProjectSessionId = effectiveSessionId;
        ProjectKey = !string.IsNullOrWhiteSpace(descriptor?.ProjectKey)
            ? descriptor.ProjectKey
            : (projectKey ?? string.Empty);
        CompletionStrategy = descriptor?.CompletionStrategy ?? OperationCompletionStrategy.CommitIfCurrent;
        ResourceKeys = descriptor?.ResourceKeys is { Count: > 0 } resourceKeys
            ? resourceKeys.ToArray()
            : Array.Empty<string>();
        ResourceAccess = resourceAccess ?? ResourceAccessCoordinator.Shared;

        var descriptorExternalToken = descriptor?.ExternalCancellationToken ?? default;
        CancellationToken effectiveExternalToken;
        if (externalCancellationToken.CanBeCanceled
            && descriptorExternalToken.CanBeCanceled
            && externalCancellationToken != descriptorExternalToken)
        {
            _linkedExternalCts = CancellationTokenSource.CreateLinkedTokenSource(
                descriptorExternalToken,
                externalCancellationToken);
            effectiveExternalToken = _linkedExternalCts.Token;
        }
        else
        {
            effectiveExternalToken = externalCancellationToken.CanBeCanceled
                ? externalCancellationToken
                : descriptorExternalToken;
        }
        var callerCancelCallback = descriptor?.OnCancelRequested;
        Action combinedCancelCallback = callerCancelCallback == null
            ? CancelScopeTokenOnce
            : () =>
            {
                CancelScopeTokenOnce();
                callerCancelCallback();
            };

        if (taskCenter is ITaskCenterOperationService opService)
        {
            var resolvedDescriptor = (descriptor ?? new OperationDescriptor()) with
            {
                Category = category,
                Title = Title,
                Detail = detail ?? descriptor?.Detail,
                CanCancel = canCancel,
                StartImmediately = true,
                ProjectKey = ProjectKey,
                SessionId = effectiveSessionId ?? string.Empty,
                SessionGeneration = descriptor?.SessionGeneration is > 0
                    ? descriptor.SessionGeneration
                    : (executionContext?.SessionGeneration ?? 0L),
                TabId = !string.IsNullOrWhiteSpace(descriptor?.TabId)
                    ? descriptor.TabId
                    : (executionContext?.TabId ?? string.Empty),
                TabGeneration = descriptor?.TabGeneration is > 0
                    ? descriptor.TabGeneration
                    : (executionContext?.TabGeneration ?? 0L),
                RequestGeneration = descriptor?.RequestGeneration is > 0
                    ? descriptor.RequestGeneration
                    : (executionContext?.RequestGeneration ?? 0L),
                ExternalCancellationToken = effectiveExternalToken,
                OnCancelRequested = combinedCancelCallback
            };
            TaskHandle = opService.BeginOperation(resolvedDescriptor);
            OperationId = TaskHandle.TaskId;
            ExecutionContext = executionContext is { IsEmpty: false } ec
                ? ec.WithOperation(OperationId)
                : new ExecutionContextToken(
                    resolvedDescriptor.SessionId,
                    resolvedDescriptor.SessionGeneration,
                    resolvedDescriptor.TabId,
                    resolvedDescriptor.TabGeneration,
                    resolvedDescriptor.RequestGeneration,
                    OperationId);
        }
        else
        {
            TaskHandle = taskCenter.BeginTrackedTask(
                category: category,
                title: Title,
                detail: detail,
                canCancel: canCancel,
                onCancelRequested: combinedCancelCallback,
                startImmediately: true);
            OperationId = TaskHandle.TaskId;
            ExecutionContext = executionContext is { IsEmpty: false } ec
                ? ec.WithOperation(OperationId)
                : new ExecutionContextToken(
                    effectiveSessionId ?? string.Empty,
                    0L,
                    string.Empty,
                    0L,
                    0L,
                    OperationId);
        }

        _linkedOperationCts = effectiveExternalToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(base.CancellationToken, TaskHandle.Token, effectiveExternalToken)
            : CancellationTokenSource.CreateLinkedTokenSource(base.CancellationToken, TaskHandle.Token);
        _linkedOperationToken = _linkedOperationCts.Token;
    }

    public string OperationId { get; }
    public string? ProjectSessionId { get; }
    public string ProjectKey { get; }
    public TaskCenterCategory Category { get; }
    public string Title { get; }
    public TaskCenterTaskHandle TaskHandle { get; }
    public ExecutionContextToken ExecutionContext { get; }
    public OperationCompletionStrategy CompletionStrategy { get; }
    public IReadOnlyList<string> ResourceKeys { get; }
    public ResourceAccessCoordinator ResourceAccess { get; }

    public override CancellationToken CancellationToken =>
        IsDisposed ? new CancellationToken(canceled: true) : _linkedOperationToken;

    public IReadOnlyList<string> OwnedTempPaths
    {
        get
        {
            lock (_tempCleanupsLock)
            {
                var paths = new List<string>();
                for (var i = 0; i < _tempCleanups.Count; i++)
                {
                    if (_tempCleanups[i].Path != null)
                    {
                        paths.Add(_tempCleanups[i].Path!);
                    }
                }

                return paths;
            }
        }
    }

    public async ValueTask<IDisposable> AcquireResourceLockAsync(
        string key,
        bool exclusive = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfScopeDisposed();
        using var linkedCts = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(CancellationToken, cancellationToken)
            : null;
        var effectiveToken = linkedCts?.Token ?? CancellationToken;
        var lease = exclusive
            ? await ResourceAccess.AcquireWriteAsync(key, effectiveToken).ConfigureAwait(false)
            : await ResourceAccess.AcquireReadAsync(key, effectiveToken).ConfigureAwait(false);
        return AttachMemoryLease(lease);
    }

    public async ValueTask<IDisposable> AcquireResourceLocksAsync(
        IReadOnlyList<(string Key, bool Exclusive)> keys,
        CancellationToken cancellationToken = default)
    {
        ThrowIfScopeDisposed();
        using var linkedCts = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(CancellationToken, cancellationToken)
            : null;
        var effectiveToken = linkedCts?.Token ?? CancellationToken;
        var lease = await ResourceAccess.AcquireManyAsync(keys, effectiveToken).ConfigureAwait(false);
        return AttachMemoryLease(lease);
    }

    public T AttachMemoryLease<T>(T lease) where T : class, IDisposable
    {
        ArgumentNullException.ThrowIfNull(lease);
        TrackResource(lease);
        return lease;
    }

    public void Cancel()
    {
        if (!TaskHandle.RequestCancel())
        {
            CancelScopeTokenOnce();
        }

        try
        {
            _linkedOperationCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public string RegisterTempFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (_tempCleanupsLock)
        {
            ThrowIfScopeDisposed();
            _tempCleanups.Add(new TempCleanupEntry(path, isDirectory: false, cleanup: null));
        }

        return path;
    }

    public string RegisterTempDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (_tempCleanupsLock)
        {
            ThrowIfScopeDisposed();
            _tempCleanups.Add(new TempCleanupEntry(path, isDirectory: true, cleanup: null));
        }

        return path;
    }

    public void RegisterTempCleanup(Action cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        lock (_tempCleanupsLock)
        {
            ThrowIfScopeDisposed();
            _tempCleanups.Add(new TempCleanupEntry(path: null, isDirectory: false, cleanup));
        }
    }

    public string CreateOwnedTempFile(string prefix, string extension)
    {
        var path = _fileSystem.CreateTempFilePath(prefix, extension);
        return RegisterTempFile(path);
    }

    public void ReportProgress(double? progressPercent, string? detail = null, string? title = null)
    {
        if (!IsDisposed)
        {
            TaskHandle.ReportProgress(progressPercent, detail, title);
        }
    }

    public void Complete(string? detail = null)
    {
        if (Interlocked.Exchange(ref _completedOrTerminated, 1) == 0)
        {
            TaskHandle.Complete(detail);
        }
    }

    public void MarkCancelled(string? detail = null)
    {
        if (Interlocked.Exchange(ref _completedOrTerminated, 1) == 0)
        {
            TaskHandle.MarkCancelled(detail);
        }
    }

    public void MarkSuperseded(string? detail = null)
    {
        if (Interlocked.Exchange(ref _completedOrTerminated, 1) == 0)
        {
            TaskHandle.MarkSuperseded(detail);
            CancelScopeTokenOnce();
            try
            {
                _linkedOperationCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void CompleteWithResult(
        OperationOutcomeKind outcome,
        string? summary = null,
        IReadOnlyList<OperationDiagnosticRecord>? diagnostics = null)
    {
        if (Interlocked.Exchange(ref _completedOrTerminated, 1) != 0)
        {
            return;
        }

        TaskHandle.SetResult(outcome, summary, diagnostics);
        switch (outcome)
        {
            case OperationOutcomeKind.Superseded:
                TaskHandle.MarkSuperseded(summary);
                CancelScopeTokenOnce();
                break;
            case OperationOutcomeKind.Cancelled:
                TaskHandle.MarkCancelled(summary);
                CancelScopeTokenOnce();
                break;
            case OperationOutcomeKind.Failed:
            case OperationOutcomeKind.UnsupportedFormat:
            case OperationOutcomeKind.MissingDependency:
            case OperationOutcomeKind.UnavailableResource:
            case OperationOutcomeKind.InvalidData:
            case OperationOutcomeKind.DeviceFailed:
            case OperationOutcomeKind.IoFailed:
            case OperationOutcomeKind.RecoveryFailed:
                TaskHandle.Fail(string.IsNullOrWhiteSpace(summary) ? outcome.ToString() : summary);
                break;
            default:
                TaskHandle.Complete(summary);
                break;
        }
    }

    public void Fail(Exception exception, string? errorSummary = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (Interlocked.Exchange(ref _completedOrTerminated, 1) == 0)
        {
            TaskHandle.Fail(exception, errorSummary);
        }
    }

    public void Fail(string errorSummary, string? diagnosticDetail = null)
    {
        if (Interlocked.Exchange(ref _completedOrTerminated, 1) == 0)
        {
            TaskHandle.Fail(errorSummary, diagnosticDetail);
        }
    }

    protected override void OnBeforeDispose()
    {
        if (Interlocked.Exchange(ref _completedOrTerminated, 1) == 0)
        {
            TaskHandle.MarkCancelled("Operation scope disposed before completion.");
        }

        try
        {
            _linkedOperationCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        ExecuteTempCleanupsLifo();
    }

    protected override void OnAfterDispose()
    {
        DisposeSafely(_linkedOperationCts);
        DisposeSafely(_linkedExternalCts);
        DisposeSafely(TaskHandle);
        _onDisposed?.Invoke(this);
    }

    private void CancelScopeTokenOnce()
    {
        if (Interlocked.Exchange(ref _scopeCancelled, 1) == 0)
        {
            CancelScopeToken();
        }
    }

    private void ExecuteTempCleanupsLifo()
    {
        List<TempCleanupEntry> cleanups;
        lock (_tempCleanupsLock)
        {
            if (_tempCleanups.Count == 0)
            {
                return;
            }

            cleanups = new List<TempCleanupEntry>(_tempCleanups);
            _tempCleanups.Clear();
        }

        for (var i = cleanups.Count - 1; i >= 0; i--)
        {
            var entry = cleanups[i];
            try
            {
                if (entry.Cleanup != null)
                {
                    entry.Cleanup();
                }
                else if (entry.Path != null)
                {
                    if (entry.IsDirectory)
                    {
                        _fileSystem.DeleteDirectoryIfExists(entry.Path, recursive: true);
                    }
                    else
                    {
                        _fileSystem.DeleteFileIfExists(entry.Path);
                    }
                }
            }
            catch (Exception ex)
            {
                ReportDisposalError(ex);
            }
        }
    }

    private readonly struct TempCleanupEntry
    {
        public TempCleanupEntry(string? path, bool isDirectory, Action? cleanup)
        {
            Path = path;
            IsDirectory = isDirectory;
            Cleanup = cleanup;
        }

        public string? Path { get; }
        public bool IsDirectory { get; }
        public Action? Cleanup { get; }
    }
}
