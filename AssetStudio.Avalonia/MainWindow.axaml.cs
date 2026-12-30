#nullable enable
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Editing;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow : Window, IProjectLoadingHost, IResourceLifetimeTeardownHost, ITabSuspensionTarget
{
    private readonly ApplicationCompositionRoot? _compositionRoot;
    private readonly bool _ownsCompositionRoot;
    private readonly ProjectSessionScope? _projectSessionScope;
    private readonly WorkspaceScope? _workspaceScope;
    private readonly SharedResourceLease<RenderDeviceScope>? _renderDeviceLease;
    private readonly RenderDeviceScope? _renderDeviceScope;
    private readonly TabSuspensionCoordinator _tabSuspensionCoordinator = new();
    private ApplicationLifecycleCoordinator? _applicationLifecycleCoordinator;
    private ProjectSessionCoordinator? _sessionLifecycleCoordinator;
    private ProjectLoadingCoordinator? _loadingCoordinator;
    private ResourceLifetimeCoordinator? _resourceLifetimeCoordinator;
    private ShaderPreviewCamera? _lastMaterialShaderCamera;

    public MainWindowViewModel ViewModel { get; }
    private AssetsManager assetsManager;
    private List<AssetItem> _eagerExportableAssets
    {
        get => ViewModel.AssetList.EagerExportableAssets;
        set => ViewModel.AssetList.EagerExportableAssets = value;
    }
    private List<AssetItem> exportableAssets
    {
        get => ViewModel.AssetList.GetExportableAssetsSnapshot();
        set => ViewModel.AssetList.EagerExportableAssets = value;
    }
    private Texture2D? currentPreviewTexture;
    private Sprite? currentPreviewSprite;
    private Mesh? currentPreviewMesh;
    private Avatar? currentPreviewAvatar;
    private AnimationClip? currentPreviewAnimationClip;
    private VideoClip? currentPreviewVideoClip;
    private bool useGpuTexturePreview = true;
    private readonly bool[] textureChannels = new bool[4] { true, true, true, true };
    private long texturePreviewIdCounter;
    private readonly ProjectSessionCoordinatorService _projectSessionCoordinator;
    private readonly PreviewResolutionCoordinatorService _previewResolutionCoordinator;
    private const int PreviewDebounceMilliseconds = 180;
    private const int MaxInlinePreviewTextureDimension = 1024;
    private const int MaxCachedPreviewTextureDimension = 512;
    private const int TexturePreviewThumbnailAlgorithmVersion = AssetStudio.Models.ThumbnailDecoderVersions.TexturePreviewThumbnailAlgorithmVersion;
    private const int ProgressiveIndexingUiThrottleMilliseconds = 500;
    private const int CachedIndexLoadBatchSize = 2500;
    private const int UserInteractionPriorityMilliseconds = Services.Lifecycle.ProjectSessionCoordinator.DefaultUserInteractionPriorityMilliseconds;
    private const int UserPreviewPriorityMilliseconds = 1800;
    private const int UserInteractionYieldDelayMilliseconds = Services.Lifecycle.ProjectSessionCoordinator.DefaultUserInteractionYieldDelayMilliseconds;
    private List<AssetItem> _eagerVisibleAssets => ViewModel.AssetList.EagerVisibleAssets;
    private IReadOnlyList<AssetItem> visibleAssets => ViewModel.AssetList.GetVisibleAssetsView();
    private VirtualAssetList visibleAssetItems => ViewModel.AssetList.VisibleItems;
    private List<AssetClassItem> assetClassItems
    {
        get => ViewModel.AssetList.AllAssetClasses.ToList();
        set => ViewModel.AssetList.SetAssetClasses(value);
    }
    private BulkObservableCollection<AssetClassItem> visibleAssetClassItems => ViewModel.AssetList.AssetClasses;

    private AssetClassItem? classFilterOverride
    {
        get => ViewModel.AssetList.ClassFilterOverride;
        set => ViewModel.AssetList.ClassFilterOverride = value;
    }
    private List<GameObjectNode> sceneTreeNodes = new List<GameObjectNode>();
    private readonly List<GameObjectNode> treeSearchResults = new List<GameObjectNode>();
    private readonly ExportOptionsState exportOptions = new();
    private readonly AppSettings appSettings;
    private readonly ProjectLaunchContext? projectContext;
    private readonly AssemblyLoader assemblyLoader;
    private readonly GUILogger logger;
    private string? assetListSortMember
    {
        get => ViewModel.AssetList.SortColumn;
        set => ViewModel.AssetList.SortColumn = value;
    }
    private string assetContextCellText = string.Empty;
    private AssetItem? assetContextItem;
    private int nextGameObjectSearchIndex;
    private bool assetListSortDescending
    {
        get => ViewModel.AssetList.SortDescending;
        set => ViewModel.AssetList.SortDescending = value;
    }
    private bool updatingFilterTypeMenu;
    private ProjectRelationCaches? _fallbackRelationCaches;
    private readonly object previewCacheLock = new();
    private ProjectRelationCaches RelationCaches => _projectSessionScope?.RelationCaches ?? (_fallbackRelationCaches ??= new ProjectRelationCaches());
    private WeakPreviewNullableListCache<Mesh, Material>? meshToMaterialsCache { get => RelationCaches.MeshToMaterialsCache; set => RelationCaches.MeshToMaterialsCache = value; }
    private WeakPreviewValueCache<Mesh, List<string>>? meshAssociatedRenderersCache { get => RelationCaches.MeshAssociatedRenderersCache; set => RelationCaches.MeshAssociatedRenderersCache = value; }
    private WeakPreviewValueCache<Mesh, HashSet<string>>? meshSourceTypesCache { get => RelationCaches.MeshSourceTypesCache; set => RelationCaches.MeshSourceTypesCache = value; }
    private WeakPreviewObjectCache<Material, Texture2D>? materialMainTextureCache { get => RelationCaches.MaterialMainTextureCache; set => RelationCaches.MaterialMainTextureCache = value; }
    private WeakPreviewObjectCache<Material, Material>? materialPreviewMaterialCache { get => RelationCaches.MaterialPreviewMaterialCache; set => RelationCaches.MaterialPreviewMaterialCache = value; }
    private WeakPreviewTextureSlotsCache? materialTextureSlotsCache { get => RelationCaches.MaterialTextureSlotsCache; set => RelationCaches.MaterialTextureSlotsCache = value; }
    private WeakPreviewValueCache<AssetStudio.Object, AssetItem>? objectToAssetItemCache { get => RelationCaches.ObjectToAssetItemCache; set => RelationCaches.ObjectToAssetItemCache = value; }
    private WeakPreviewObjectCache<AnimationClip, Avatar>? animationClipAvatarCache { get => RelationCaches.AnimationClipAvatarCache; set => RelationCaches.AnimationClipAvatarCache = value; }
    private WeakPreviewObjectCache<Avatar, Mesh>? avatarMeshCache { get => RelationCaches.AvatarMeshCache; set => RelationCaches.AvatarMeshCache = value; }
    private WeakPreviewObjectListCache<Avatar, Mesh>? avatarMeshesCache { get => RelationCaches.AvatarMeshesCache; set => RelationCaches.AvatarMeshesCache = value; }
    private WeakPreviewObjectCache<Mesh, Avatar>? meshAvatarCache { get => RelationCaches.MeshAvatarCache; set => RelationCaches.MeshAvatarCache = value; }
    private WeakPreviewObjectListCache<Mesh, SkinnedMeshRenderer>? meshSkinnedRenderersCache { get => RelationCaches.MeshSkinnedRenderersCache; set => RelationCaches.MeshSkinnedRenderersCache = value; }
    private WeakPreviewValueCache<AnimationClip, HashSet<uint>>? animationClipTransformBindingsCache { get => RelationCaches.AnimationClipTransformBindingsCache; set => RelationCaches.AnimationClipTransformBindingsCache = value; }

    private void ResetPreviewRelationCaches() => RelationCaches.Clear();

    private readonly SQLiteProjectIndexCache _sqliteCache;
    private ProjectScanResult? currentScanResult
    {
        get => _projectSessionScope?.LoadState.CurrentScanResult;
        set
        {
            if (_projectSessionScope != null)
            {
                _projectSessionScope.LoadState.CurrentScanResult = value;
            }
        }
    }
    private bool isBuildingAssetStructures
    {
        get => _projectSessionScope?.LoadState.IsBuildingAssetStructures ?? false;
        set
        {
            if (_projectSessionScope != null)
            {
                _projectSessionScope.LoadState.IsBuildingAssetStructures = value;
            }
        }
    }
    private bool isBuildingLazyConnections
    {
        get => _projectSessionScope?.LoadState.IsBuildingLazyConnections ?? false;
        set
        {
            if (_projectSessionScope != null)
            {
                _projectSessionScope.LoadState.IsBuildingLazyConnections = value;
            }
        }
    }
    private readonly ConcurrentDictionary<string, string> lazySourcePathBySerializedFile;
    private readonly ConcurrentDictionary<string, string> lazySourceFileSearchCache;
    private readonly ConcurrentDictionary<string, string> resolvedSourcePathCache;

    private string? _currentlySelectedUniqueID;
    private bool isRefreshingClassesList
    {
        get => ViewModel.AssetList.IsRefreshingClasses;
        set => ViewModel.AssetList.IsRefreshingClasses = value;
    }
    private Dictionary<AssetHandleKey, AssetItem> lazyAssetItemsByHandleId
    {
        get => ViewModel.AssetList.LazyAssetItemsByHandleId;
        set => ViewModel.AssetList.LazyAssetItemsByHandleId = value;
    }
    private HashSet<AssetHandleKey> exportableAssetHandleIds
    {
        get => ViewModel.AssetList.ExportableAssetHandleIds;
        set => ViewModel.AssetList.ExportableAssetHandleIds = value;
    }
    private HashSet<ClassIDType> exportableAssetTypes
    {
        get => ViewModel.AssetList.ExportableAssetTypes;
        set => ViewModel.AssetList.ExportableAssetTypes = value;
    }
    private long lazyIndexingSessionId
    {
        get => _sessionLifecycleCoordinator?.LazyIndexingSessionId ?? 0;
        set
        {
            if (_sessionLifecycleCoordinator != null)
            {
                _sessionLifecycleCoordinator.LazyIndexingSessionId = value;
            }
        }
    }
    private int foregroundLazyLoadCount;
    private int _projectSessionTornDown;
    internal static readonly TimeSpan GpuPresentationShutdownTimeout = TimeSpan.FromSeconds(5);
    private Task _gpuPresentationShutdown = Task.CompletedTask;
    private readonly TaskCompletionSource _gpuPresentationShutdownCompletionTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _projectSessionTeardown = Task.CompletedTask;
    internal Task GpuPresentationShutdown
    {
        get => Volatile.Read(ref _gpuPresentationShutdown);
        private set => Volatile.Write(ref _gpuPresentationShutdown, value);
    }
    internal Task GpuPresentationShutdownCompletion => _gpuPresentationShutdownCompletionTcs.Task;
    internal Task ProjectSessionTeardown
    {
        get => Volatile.Read(ref _projectSessionTeardown);
        private set => Volatile.Write(ref _projectSessionTeardown, value);
    }
    private bool _waitingForGpuShutdown;
    private bool _gpuShutdownTimedOut;
    private int _gpuShutdownCompleted;
    private int _deferredGpuScopesReleased;
    private bool _scene3DCloseConfirmed;
    private bool _suspendedForWindowVisibility;
    private bool _windowOpenedOnce;
    private Bitmap? _windowIconBitmap;
    private readonly object _windowInFlightTasksLock = new();
    private readonly List<Task> _windowInFlightTasks = new();

    private void TrackWindowInFlightTask(Task task, string operationName)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.IsCompleted)
        {
            AsyncTaskObserver.Observe(task, operationName);
            return;
        }

        lock (_windowInFlightTasksLock)
        {
            for (var i = _windowInFlightTasks.Count - 1; i >= 0; i--)
            {
                if (_windowInFlightTasks[i].IsCompleted)
                {
                    _windowInFlightTasks.RemoveAt(i);
                }
            }
            _windowInFlightTasks.Add(task);
        }

        var session = _projectSessionScope;
        if (session != null && !session.IsTearingDownOrDisposed)
        {
            try
            {
                session.RegisterInFlightTask(task);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        AsyncTaskObserver.Observe(task, operationName);
    }

    private IReadOnlyList<Task> SnapshotWindowInFlightTasks()
    {
        var list = new List<Task>();
        lock (_windowInFlightTasksLock)
        {
            for (var i = _windowInFlightTasks.Count - 1; i >= 0; i--)
            {
                if (_windowInFlightTasks[i].IsCompleted)
                {
                    _windowInFlightTasks.RemoveAt(i);
                }
                else
                {
                    list.Add(_windowInFlightTasks[i]);
                }
            }
        }

        if (_assetNavigationCoordinator != null)
        {
            list.AddRange(_assetNavigationCoordinator.GetInFlightTasksSnapshot());
        }

        return list;
    }
    private bool _isReturningToProjectManager => _applicationLifecycleCoordinator?.IsReturningToProjectManager == true;
    private bool IsWindowClosingOrClosed => Volatile.Read(ref _projectSessionTornDown) != 0;
    private readonly Func<bool> _shouldYieldForUserInteractionDelegate;
    private readonly Func<string, int, int, MemoryPressureResult> _memoryPressureCallback;
    private readonly IProgress<int> _progressReporter;
    private readonly EventHandler<SizeChangedEventArgs> _previewContentHostSizeChangedHandler;
    private readonly EventHandler<RoutedEventArgs> _specifyUnityVersionLostFocusHandler;
    private readonly Action<string> _textureGlGpuErrorHandler;
    private readonly Action<string> _glGpuErrorHandler;
    private readonly Action<int, int> _glAnimationFrameChangedHandler;
    private readonly Action<bool> _glAnimationPlaybackStateChangedHandler;
    private readonly Action<ShaderPreviewCamera> _glMaterialShaderCameraChangedHandler;

    internal ApplicationCompositionRoot? CompositionRoot => _compositionRoot;
    internal ProjectSessionScope? ActiveProjectSessionScope => _projectSessionScope;
    internal WorkspaceScope? ActiveWorkspaceScope => _workspaceScope;
    internal RenderDeviceScope? ActiveRenderDeviceScope => _renderDeviceScope;
    internal SharedResourceLease<RenderDeviceScope>? ActiveRenderDeviceLease => _renderDeviceLease;
    internal TabSuspensionCoordinator TabSuspensionCoordinator => _tabSuspensionCoordinator;

    internal ExecutionContextToken CaptureCurrentExecutionToken(
        long requestGeneration = 0L,
        string operationId = "",
        bool includeActiveTab = true)
        => _sessionLifecycleCoordinator?.CaptureCurrentExecutionToken(requestGeneration, operationId, includeActiveTab)
            ?? _projectSessionScope?.CreateExecutionToken(requestGeneration: requestGeneration, operationId: operationId)
            ?? ExecutionContextToken.Empty;

    private bool IsExecutionTokenCurrentForActiveContext(ExecutionContextToken token)
    {
        if (IsWindowClosingOrClosed)
        {
            return false;
        }

        if (token.IsEmpty)
        {
            return true;
        }

        var current = CaptureCurrentExecutionToken(includeActiveTab: token.HasTab);
        return token.HasTab
            ? ExecutionContextValidator.IsTabCurrent(token, current)
            : ExecutionContextValidator.IsSessionCurrent(token, current);
    }

    private ProjectLoadingCoordinator GetLoadingCoordinator() => _loadingCoordinator ??= new ProjectLoadingCoordinator();
    private ResourceLifetimeCoordinator GetResourceLifetimeCoordinator() => _resourceLifetimeCoordinator ??= new ResourceLifetimeCoordinator(_compositionRoot?.UiDispatcher);
    private ProjectSessionCoordinator GetSessionLifecycleCoordinator() => _sessionLifecycleCoordinator ??= new ProjectSessionCoordinator(
        _compositionRoot?.Scope,
        _projectSessionScope,
        _workspaceScope,
        _projectSessionCoordinator ?? new ProjectSessionCoordinatorService(),
        _previewResolutionCoordinator ?? new PreviewResolutionCoordinatorService(),
        _compositionRoot?.UiDispatcher ?? AvaloniaUiDispatcher.Instance)
    {
        DetachGalleryThumbnailCache = () => _assetSelectionCoordinator?.DetachPersistentThumbnailCache()
    };

    internal OperationScope? BeginScopedOperation(
        TaskCenterCategory category,
        string title,
        string? detail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
        => _sessionLifecycleCoordinator?.BeginScopedOperation(category, title, detail, canCancel, externalCancellationToken);

    internal OperationScope? BeginScopedOperation(
        OperationDescriptor descriptor,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var sessionScope = _projectSessionScope;
        if (sessionScope != null && !sessionScope.IsTearingDownOrDisposed)
        {
            return sessionScope.CreateOperationScope(descriptor, externalCancellationToken);
        }

        var compositionRoot = _compositionRoot;
        if (compositionRoot != null && !compositionRoot.IsDisposed)
        {
            CancellationTokenSource? linkedExternalCts = null;
            var effectiveDescriptor = descriptor;
            var effectiveToken = externalCancellationToken;
            if (externalCancellationToken.CanBeCanceled
                && descriptor.ExternalCancellationToken.CanBeCanceled
                && externalCancellationToken != descriptor.ExternalCancellationToken)
            {
                linkedExternalCts = CancellationTokenSource.CreateLinkedTokenSource(
                    descriptor.ExternalCancellationToken,
                    externalCancellationToken);
                effectiveToken = linkedExternalCts.Token;
                effectiveDescriptor = descriptor with { ExternalCancellationToken = effectiveToken };
            }

            OperationScope? scope = null;
            try
            {
                scope = compositionRoot.CreateOperationScope(effectiveDescriptor, sessionScope, effectiveToken);
            }
            catch (ObjectDisposedException)
            {
                linkedExternalCts?.Dispose();
                return null;
            }
            catch
            {
                linkedExternalCts?.Dispose();
                throw;
            }

            if (linkedExternalCts != null)
            {
                if (scope != null)
                {
                    scope.TrackResource(linkedExternalCts);
                }
                else
                {
                    linkedExternalCts.Dispose();
                }
            }

            return scope;
        }

        return null;
    }

    internal PreviewScope? BeginScopedPreview(
        string previewIdentity,
        string? assetKey = null,
        PreviewSurfaceKind surfaceKind = PreviewSurfaceKind.None)
        => _sessionLifecycleCoordinator?.BeginScopedPreview(previewIdentity, assetKey, surfaceKind);

    private static (ApplicationCompositionRoot Root, bool OwnsRoot) ResolveDefaultCompositionRoot()
    {
        if (global::Avalonia.Application.Current is App desktopApp)
        {
            return (desktopApp.CompositionRoot, false);
        }

        return (new ApplicationCompositionRoot(), true);
    }

    public MainWindow() : this(null)
    {
    }

    public MainWindow(ProjectLaunchContext? projectContext)
        : this(ResolveDefaultCompositionRoot(), projectContext)
    {
    }

    internal MainWindow(ApplicationCompositionRoot compositionRoot, ProjectLaunchContext? projectContext)
        : this((compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot)), false), projectContext)
    {
    }

    private MainWindow((ApplicationCompositionRoot Root, bool OwnsRoot) resolvedComposition, ProjectLaunchContext? projectContext)
    {
        var compositionRoot = resolvedComposition.Root;
        _compositionRoot = compositionRoot;
        _ownsCompositionRoot = resolvedComposition.OwnsRoot;
        this.projectContext = projectContext;
        appSettings = projectContext?.Settings ?? compositionRoot.Settings.LoadGlobalSettings();

        var projectSessionScope = compositionRoot.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectContext = projectContext,
            ProjectRootPath = projectContext?.Project.ProjectRoot ?? appSettings.ProjectRoot,
            Settings = appSettings,
            IsLazyMode = false
        });
        _projectSessionScope = projectSessionScope;
        previewCacheLock = projectSessionScope.RelationCaches.SyncRoot;
        _moddingCoordinator.DefaultBatchQueue = projectSessionScope.ModBatchQueue;
        assetsManager = projectSessionScope.AssetsManager;
        _sqliteCache = projectSessionScope.SqliteIndexCache;
        assemblyLoader = projectSessionScope.AssemblyLoader;
        _projectSessionCoordinator = projectSessionScope.SessionCoordinator;
        _previewResolutionCoordinator = projectSessionScope.PreviewCoordinator;
        lazySourcePathBySerializedFile = projectSessionScope.LazySourcePathBySerializedFile;
        lazySourceFileSearchCache = projectSessionScope.LazySourceFileSearchCache;
        resolvedSourcePathCache = projectSessionScope.ResolvedSourcePathCache;

        var dialogService = compositionRoot.CreateDialogService(this);
        var clipboardService = compositionRoot.CreateClipboardService(this);
        var workspaceScope = compositionRoot.CreateWorkspaceScope(
            projectSession: projectSessionScope,
            dialogService: dialogService,
            clipboard: clipboardService);
        _workspaceScope = workspaceScope;
        _renderDeviceLease = compositionRoot.Scope.AcquireRenderDeviceLease(projectSessionScope.SessionId);
        var renderDeviceScope = _renderDeviceLease.Value;
        _renderDeviceScope = renderDeviceScope;

        var appLifecycle = new ApplicationLifecycleCoordinator(
            compositionRoot.Scope,
            renderDeviceScope: null,
            () => compositionRoot.UpdateCoordinator);
        _applicationLifecycleCoordinator = appLifecycle;
        _sessionLifecycleCoordinator = new ProjectSessionCoordinator(
            compositionRoot.Scope,
            projectSessionScope,
            workspaceScope,
            _projectSessionCoordinator,
            _previewResolutionCoordinator,
            compositionRoot.UiDispatcher,
            (category, title, detail, canCancel, ct) =>
                compositionRoot.CreateOperationScope(category, title, projectSessionScope, detail, canCancel, ct))
        {
            DetachGalleryThumbnailCache = () => _assetSelectionCoordinator?.DetachPersistentThumbnailCache()
        };
        _loadingCoordinator = new ProjectLoadingCoordinator();
        _resourceLifetimeCoordinator = new ResourceLifetimeCoordinator(compositionRoot.UiDispatcher);

        Action<Action> dispatchToUi = action =>
        {
            if (compositionRoot.UiDispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                compositionRoot.UiDispatcher.Post(action, UiDispatchPriority.Normal);
            }
        };
        var previewSessionVm = new PreviewSessionViewModel(
            dispatchToUi: dispatchToUi,
            dialogueCardBuilder: null,
            textureMipmap: null,
            textureArraySlice: null,
            navigationHistory: projectSessionScope.NavigationHistory);
        previewSessionVm.ShaderPreview.SetSceneCache(projectSessionScope.ShaderSceneCache);
        previewSessionVm.ShaderPreview.SetDevicePool(compositionRoot.SharedPreviewDevicePool);

        ViewModel = new MainWindowViewModel(
            loadingService: projectSessionScope.AssetLoadingService,
            assetList: null,
            indexingProgress: null,
            previewSession: previewSessionVm,
            meshPreview: null,
            export: null,
            sceneHierarchy: null,
            projectSession: null,
            mediaPlayback: null,
            options: workspaceScope.Options,
            dialogService: workspaceScope.DialogService,
            dispatchToUi: dispatchToUi,
            updateState: compositionRoot.EnsureUpdateViewModel(),
            unexpectedErrors: compositionRoot.UnexpectedErrors.Errors,
            localizationService: compositionRoot.Localization,
            productivityStore: compositionRoot.ProductivityStore,
            taskCenterService: compositionRoot.TaskCenterService,
            sessionRecoveryService: compositionRoot.SessionRecovery,
            keyboardShortcuts: compositionRoot.KeyboardShortcuts,
            workspaceTabs: workspaceScope.Tabs,
            workspaceLayout: workspaceScope.Layout,
            sessionRecovery: workspaceScope.SessionRecovery,
            editHistory: workspaceScope.EditHistory,
            scene3DPreview: null,
            live2DPreview: null,
            uiCanvasPreview: null,
            particleSystemPreview: null,
            unreadableFiles: null);
        GraphicsSettingsDialog.Connect(this, ViewModel, appSettings, compositionRoot.ProjectManagerStore, projectContext, () => _sceneRenderingCoordinator);
        DataContext = ViewModel;
        ViewModel.Options.LoadFromSettings(appSettings);
        if (projectContext?.Project != null)
        {
            ViewModel.ProjectSession.SetLoadedProject(projectContext.Project, isLazyMode: assetsManager.LazyLoading);
        }
        else
        {
            ViewModel.ProjectSession.UpdateWindowTitle(null);
        }

        ApplicationLifecycleCoordinator.InitializeThreadCulture();
        InitializeComponent();
        AssetListDataGrid.ItemsSource = visibleAssetItems;
        AssetListDataGrid.SelectionChanged += OnAssetListInspectorSelectionChanged;
        InitializeAssetGallery();
        _editingCoordinator.InvalidateAssetThumbnail = uid => _assetSelectionCoordinator?.InvalidateAssetThumbnail(uid);
        _editingCoordinator.InvalidateSourceFileThumbnails = key => _assetSelectionCoordinator?.InvalidateSourceFileThumbnails(key);
        _uiVirtualizationState.ProjectSessionPropertyChangedHandler = (_, e) =>
        {
            if (ViewModel.AssetList.IsGalleryViewMode && e.PropertyName is nameof(ProjectSessionViewModel.ProjectFolderPath)
                or nameof(ProjectSessionViewModel.HasLoadedProject) or nameof(ProjectSessionViewModel.CacheStatusSummary))
                _assetSelectionCoordinator?.AttachPersistentThumbnailCache(GetCurrentCacheFolderPath());
        };
        ViewModel.ProjectSession.PropertyChanged += _uiVirtualizationState.ProjectSessionPropertyChangedHandler;
        AssetClassesDataGrid.ItemsSource = visibleAssetClassItems;
        GLPreviewControl.LoadMeshPreviewGeometryCache = LoadMeshPreviewGeometryCache;
        GLPreviewControl.SaveMeshPreviewGeometryCache = SaveMeshPreviewGeometryCache;
        GLPreviewControl.GetNativeMeshSurface = GetNativeMeshSurfaceAsync;
        SceneOverlayHost.Child = GLPreviewControl.CreateSceneOverlayControl();
        _previewContentHostSizeChangedHandler = (_, _) => Update2DAnimationImageLayout();
        PreviewContentHost.SizeChanged += _previewContentHostSizeChangedHandler;
        PreviewContentHost.PointerWheelChanged += ImagePreviewBox_PointerWheelChanged;
        ImagePreviewBox.PointerWheelChanged += ImagePreviewBox_PointerWheelChanged;
        InitializeTheme();
        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://AssetStudio.Avalonia/Assets/as.png"));
            _windowIconBitmap = new Bitmap(iconStream);
            Icon = new WindowIcon(_windowIconBitmap);
        }
        catch { }

        logger = new GUILogger(StatusStripUpdate, compositionRoot.Notifications);
        logger.ShowErrorMessage = ViewModel.Options.ShowErrorMessage;
        assetsManager.InstanceLogger = logger;
        var isSoleActiveSession = !ActiveSessionRegistry.HasOtherActiveSessions(projectSessionScope);
        if (isSoleActiveSession)
        {
            Logger.Default = logger;
        }
        exportOptions.CopyFrom(appSettings.ExportOptions);
        _specifyUnityVersionLostFocusHandler = (_, _) => ApplyUnityVersionOption();
        SpecifyUnityVersionTextBox.LostFocus += _specifyUnityVersionLostFocusHandler;
        ApplyUnityVersionOption();
        WireViewModelCommandsAndOptions();
        WireUnreadableFiles();
        OperationCoordinator.ProjectSessionScope = projectSessionScope;
        OperationCoordinator.ExecutionContextProvider = () => CaptureCurrentExecutionToken();
        OperationCoordinator.ScheduleLocalDecryptionLoad(projectContext?.Project.ProjectRoot);
        InitializePreviewPipeline();
        OperationCoordinator.SchedulePluginRuntimeInitialization(EnsureExternalMiddlewareRegistry(), _compositionRoot?.PreviewProviderRegistry);
        assetsManager.ProjectRoot = appSettings.ProjectRoot;
        assetsManager.InstanceCacheDirectory = string.Empty;
        _shouldYieldForUserInteractionDelegate = ShouldPauseBackgroundWork;
        assetsManager.InstanceShouldYieldForUserInteraction = _shouldYieldForUserInteractionDelegate;
        assetsManager.InstanceDisableMemoryPressureCheck = AssetsManager.DisableMemoryPressureCheck;
        assetsManager.ShouldKeepFileCallback = fileName => Services.Lifecycle.ProjectSessionCoordinator.ShouldKeepFile(
            fileName,
            preloaderLock,
            preloadedUniqueIds,
            () => _currentlySelectedUniqueID,
            _activePreviewDependencyFileNames);
        _progressReporter = new Progress<int>(SetProgressBarValue);
        assetsManager.InstanceProgress = _progressReporter;
        if (isSoleActiveSession)
        {
            Progress.Default = _progressReporter;
        }
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, Window_DragOver);
        AddHandler(DragDrop.DropEvent, Window_Drop);

        _memoryPressureCallback = (operation, loadPercent, limitPercent) =>
            GetResourceLifetimeCoordinator().HandleMemoryPressureCallback(
                () => IsWindowClosingOrClosed,
                ShowMemoryPressureWarningDialog,
                operation,
                loadPercent,
                limitPercent,
                _projectSessionScope?.CancellationToken ?? CancellationToken.None);
        assetsManager.InstanceMemoryPressureCallback = _memoryPressureCallback;
        projectSessionScope.TryTrackResource(
            projectSessionScope.CancellationToken.Register(() => ViewModel.Export.RequestCancel()));

        VideoProgressBar.AddHandler(global::Avalonia.Controls.Primitives.Thumb.DragStartedEvent, VideoProgressBar_DragStarted);
        VideoProgressBar.AddHandler(global::Avalonia.Controls.Primitives.Thumb.DragCompletedEvent, VideoProgressBar_DragCompleted);
        AnimationProgressBar?.AddHandler(global::Avalonia.Controls.Primitives.Thumb.DragStartedEvent, AnimationProgressBar_DragStarted);
        AnimationProgressBar?.AddHandler(global::Avalonia.Controls.Primitives.Thumb.DragCompletedEvent, AnimationProgressBar_DragCompleted);
        InitializeVideoPlayer();
        FfmpegVideoPlayer.MediaEnded += FfmpegVideoPlayer_MediaEnded;
        FfmpegVideoPlayer.PositionUpdated += FfmpegVideoPlayer_PositionUpdated;
        FfmpegVideoPlayer.IsVisible = false;

        try
        {
            _audioTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(AudioTimerIntervalMs) };
            _audioTimer.Tick += AudioTimer_Tick;
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Error, $"Failed to initialize audio timer: {ex.Message}");
        }

        useGpuTexturePreview = appLifecycle.DetectGpuTexturePreviewSupport((evt, msg) => logger.Log(evt, msg));

        _textureGlGpuErrorHandler = errMsg =>
        {
            if (IsWindowClosingOrClosed) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsWindowClosingOrClosed && TextureGLPreview?.IsVisible == true)
                    ShowTextureGpuError(errMsg);
            });
        };
        if (TextureGLPreview != null)
        {
            TextureGLPreview.GpuErrorOccurred += _textureGlGpuErrorHandler;
        }

        _glGpuErrorHandler = errMsg =>
        {
            if (!IsWindowClosingOrClosed)
            {
                logger.Log(LoggerEvent.Warning, $"GPU mesh preview error: {errMsg}.");
            }
        };
        _glAnimationFrameChangedHandler = (currentFrame, totalFrames) =>
        {
            if (IsWindowClosingOrClosed) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsWindowClosingOrClosed) UpdateAnimationPlaybackFrame(currentFrame, totalFrames);
            });
        };
        _glAnimationPlaybackStateChangedHandler = isPlaying =>
        {
            if (IsWindowClosingOrClosed) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsWindowClosingOrClosed && !_is2dAnimationPreviewActive) SetAnimationPlaybackPaused(!isPlaying);
            });
        };
        _glMaterialShaderCameraChangedHandler = camera =>
        {
            _lastMaterialShaderCamera = camera;
            PreviewSession.ShaderPreview.UpdateCamera(camera);
        };
        if (GLPreviewControl != null)
        {
            GLPreviewControl.ReadPreviewGenerationCallback = () => Volatile.Read(ref texturePreviewIdCounter);
            GLPreviewControl.IsMeshPreviewSurfaceActiveCallback = () =>
                !IsWindowClosingOrClosed
                && RightTabControl?.SelectedIndex == 0
                && PreviewSession.ActiveKind is PreviewSurfaceKind.Mesh3D
                    or PreviewSurfaceKind.Animation3D
                    or PreviewSurfaceKind.Avatar
                    or PreviewSurfaceKind.Prefab
                    or PreviewSurfaceKind.Terrain;
            GLPreviewControl.GpuErrorOccurred += _glGpuErrorHandler;
            GLPreviewControl.AnimationFrameChanged += _glAnimationFrameChangedHandler;
            GLPreviewControl.AnimationPlaybackStateChanged += _glAnimationPlaybackStateChangedHandler;
            GLPreviewControl.IsAnimationLooping = MeshPreview.IsLooping;
            GLPreviewControl.AnimationPlaybackSpeed = MeshPreview.PlaybackSpeed;
            GLPreviewControl.MaterialShaderCameraChanged += _glMaterialShaderCameraChangedHandler;
            GLPreviewControl.MeshGeometryLoaded += OnMeshPreviewGeometryLoaded;
            GLPreviewControl.DisplayOptionsChanged += OnGlPreviewDisplayOptionsChanged;
        }
        PreviewSession.ShaderPreview.PropertyChanged += OnMaterialShaderPreviewChanged;
        MeshPreview.PropertyChanged += OnMeshPreviewViewModelPropertyChanged;
        ApplyAvatarPreviewControlSettings();
        InitializeWorkspaceUx();
        InitializeWorkspaceTabs();
    }

    private void WireViewModelCommandsAndOptions()
    {
        var handlers = ViewModel.CommandHandlers;
        PreviewSession.ShaderInspection.AttachContext(this, EnsureIndexedExternalSourcesLoaded, ResolveSemanticRelationHandleForPreview, Presentation.PreviewBitmapConversion.FromShaderFrame);
        handlers.LoadFileAsync = LoadFileCommandHandlerAsync;
        handlers.LoadFolderAsync = LoadFolderCommandHandlerAsync;
        handlers.LoadFolderEagerAsync = LoadFolderEagerCommandHandlerAsync;
        handlers.ExtractFileAsync = ExtractFileCommandHandlerAsync;
        handlers.ExtractBundleAsync = ExtractBundleAsync;
        handlers.ExtractFolderAsync = ExtractFolderCommandHandlerAsync;
        handlers.OpenProjectManagerAsync = ReturnToProjectManagerCommandHandlerAsync;

        handlers.SetProjectRootAsync = SetProjectRootCommandHandlerAsync;
        handlers.OpenDecryptionSettingsAsync = OpenDecryptionSettingsCommandHandlerAsync;
        handlers.ShowExportOptionsAsync = ShowExportOptionsCommandHandlerAsync;
        handlers.ClearProjectCacheAsync = ClearCurrentProjectCacheCommandHandlerAsync;
        handlers.CheckForUpdatesAsync = CheckForUpdatesCommandHandlerAsync;
        handlers.ShowAboutDialogAsync = ShowAboutDialogCommandHandlerAsync;

        handlers.ExportAllObjectsSplitAsync = ExportAllObjectsSplitCommandHandlerAsync;
        handlers.ExportSelectedObjectsSplitAsync = () => ExportSelectedObjectsSplit(false);
        handlers.ExportSelectedObjectsSplitWithAnimationClipAsync = () => ExportSelectedObjectsSplit(true);
        handlers.ExportSelectedObjectsMergeAsync = () => ExportSelectedObjectsMerge(false);
        handlers.ExportSelectedObjectsMergeWithAnimationClipAsync = () => ExportSelectedObjectsMerge(true);
        handlers.ExportSceneGlbAsync = ExportSceneGlbCommandHandlerAsync;
        handlers.ExportSelectedSubtreeGlbAsync = ExportSelectedSubtreeGlbWithLazySupportAsync;
        handlers.ExportSceneToUnityProjectAsync = ExportSceneToUnityProjectCommandHandlerAsync;
        handlers.ExportSceneToUnityPackageAsync = ExportSceneToUnityPackageCommandHandlerAsync;
        handlers.ExportObjectAsync = ExportObjectAsync;
        handlers.ExportSelectedPrefabToUnityProjectAsync = () => ExportSelectedPrefabToUnityProjectCommandHandlerAsync(buildUnityPackage: false);
        handlers.ExportSelectedPrefabToUnityPackageAsync = () => ExportSelectedPrefabToUnityProjectCommandHandlerAsync(buildUnityPackage: true);
        handlers.OpenBuildDiffDialogAsync = OpenBuildDiffDialogCommandHandlerAsync;
        handlers.OpenGlobalSearchDialogAsync = OpenGlobalSearchDialogCommandHandlerAsync;
        handlers.QuerySelectedAssetGraphUsageAsync = QuerySelectedAssetGraphUsageCommandHandlerAsync;
        handlers.OpenAnimatorGraphDialogAsync = OpenAnimatorGraphDialogCommandHandlerAsync;
        handlers.ExportSelectedAnimationClipMetadataAsync = ExportSelectedAnimationClipMetadataCommandHandlerAsync;
        handlers.ExportCurrentTextureMipChainAsync = ExportCurrentTextureMipChainCommandHandlerAsync;
        handlers.ExportCurrentTextureHdrExrAsync = ExportCurrentTextureHdrExrCommandHandlerAsync;
        handlers.ExportCurrentTextureHdrTiffAsync = ExportCurrentTextureHdrTiffCommandHandlerAsync;
        handlers.ExportSelectedSpriteAtlasMetadataAsync = ExportSelectedSpriteAtlasMetadataCommandHandlerAsync;
        handlers.ExportLive2DModelsAsync = ExportLive2DModelsCommandHandlerAsync;
        handlers.OpenFullScene3DPreviewAsync = OpenFullScene3DPreviewCommandHandlerAsync;
        handlers.OpenLive2DInteractivePreviewAsync = OpenLive2DInteractivePreviewCommandHandlerAsync;
        handlers.EditSelectedTextAssetCopyAsync = EditSelectedTextAssetCopyCommandHandlerAsync;
        handlers.EditSelectedTexture2DCopyAsync = EditSelectedTexture2DCopyCommandHandlerAsync;
        handlers.EditSelectedMonoBehaviourCopyAsync = EditSelectedMonoBehaviourCopyCommandHandlerAsync;
        handlers.EditSelectedMeshCopyAsync = EditSelectedMeshCopyCommandHandlerAsync;
        handlers.EditSelectedMaterialCopyAsync = EditSelectedMaterialCopyCommandHandlerAsync;
        handlers.EditSelectedAudioClipCopyAsync = EditSelectedAudioClipCopyCommandHandlerAsync;
        handlers.EditSelectedAnimationClipCopyAsync = EditSelectedAnimationClipCopyCommandHandlerAsync;
        handlers.LoadExternalTypeTreeSchemaAsync = LoadExternalTypeTreeSchemaCommandHandlerAsync;
        handlers.CreateModPatchPackageAsync = CreateModPatchPackageCommandHandlerAsync;
        handlers.ApplyModPatchPackageAsync = ApplyModPatchPackageCommandHandlerAsync;
        handlers.RestoreModPatchPackageAsync = RestoreModPatchPackageCommandHandlerAsync;
        handlers.OpenModdingHubAsync = OpenModdingHubCommandHandlerAsync;
        handlers.OpenExternalMiddlewareAsync = OpenExternalMiddlewareCommandHandlerAsync;
        handlers.OpenPluginManagerAsync = OpenPluginManagerCommandHandlerAsync;
        handlers.RunPluginAnalyzerOnSelectedAssetAsync = RunPluginAnalyzerOnSelectedAssetCommandHandlerAsync;
        handlers.OpenCommandPaletteAsync = () => OpenEnhancedCommandPaletteAsync();
        handlers.ToggleSelectedAssetBookmark = ToggleSelectedAssetBookmarkCommandHandler;
        handlers.SaveCurrentAssetFilter = () => _ = SaveCurrentAssetListFilterQuery();
        handlers.OpenSelectedAssetInNewTab = OpenSelectedAssetInNewTabCommandHandler;
        handlers.OpenStructuredInspectorAsync = OpenStructuredInspectorCommandHandlerAsync;
        handlers.OpenStructuredEditWorkbenchAsync = OpenStructuredEditWorkbenchCommandHandlerAsync;
        handlers.ExportSanitizedDiagnosticReportAsync = ExportSanitizedDiagnosticReportCommandHandlerAsync;
        InitializeScene3DAndLive2DPreviewHooks();
        InitializeScene3DPickingHooks();
        WireSceneHierarchyViewModelHandlers();
        WireTextureMipmapViewModel();
        WireTextureArraySliceViewModel();

        handlers.ExportAllAssetsAsync = () => ExportAllAssetsAsync(ExportMode.Convert);
        handlers.ExportSelectedAssetsAsync = ExportSelectedAssetsCommandHandlerAsync;
        handlers.ExportFilteredAssetsAsync = () => ExportFilteredAssetsAsync(ExportMode.Convert);
        handlers.ExportModelGroupFbxAsync = ExportSelectedModelGroupFbxAsync;
        handlers.ExportAnimatorWithSelectedAnimationClipAsync = () => ExportAnimatorWithSelectedAnimationClips(GetSelectedAssets());
        handlers.ExportAllAssetsRawAsync = () => ExportAllAssetsAsync(ExportMode.Raw);
        handlers.ExportSelectedAssetsRawAsync = ExportSelectedAssetsRawCommandHandlerAsync;
        handlers.ExportFilteredAssetsRawAsync = () => ExportFilteredAssetsAsync(ExportMode.Raw);
        handlers.ExportAllAssetsDumpAsync = () => ExportAllAssetsAsync(ExportMode.Dump);
        handlers.ExportSelectedAssetsDumpAsync = ExportSelectedAssetsDumpCommandHandlerAsync;
        handlers.ExportFilteredAssetsDumpAsync = () => ExportFilteredAssetsAsync(ExportMode.Dump);
        handlers.ExportAllAssetsXmlAsync = ExportAllAssetsListAsync;
        handlers.ExportSelectedAssetsXmlAsync = ExportSelectedAssetsXmlCommandHandlerAsync;
        handlers.ExportFilteredAssetsXmlAsync = ExportFilteredAssetsListAsync;
        handlers.ExportErrorLogAsync = ExportErrorLogCommandHandlerAsync;

        handlers.FilterTypeAll = ExecuteFilterTypeAllFromUi;
        handlers.ToggleFilterType = ExecuteToggleFilterTypeFromUi;
        handlers.ExportClassStructuresAsync = ExportClassStructuresCommandHandlerAsync;
        handlers.PauseIndexing = () => AsyncTaskObserver.Observe(BuildAssetStructuresAsync(incremental: true), "BuildAssetStructures.PauseIndexing");

        handlers.ClearClassFilter = ExecuteClearClassFilter;
        handlers.CopyAssetCellTextAsync = CopyAssetCellTextCommandHandlerAsync;
        handlers.CopyAssetPathAsync = CopyAssetPathCommandHandlerAsync;
        handlers.GoToSceneHierarchy = ExecuteGoToSceneHierarchy;
        handlers.ShowOriginalFileAsync = ShowOriginalFileCommandHandlerAsync;
        handlers.ShowClassInstances = ExecuteShowClassInstances;

        handlers.SetTextAssetDisplayMode = ExecuteSetTextAssetDisplayMode;
        handlers.ToggleAnimationPlayPause = ExecuteToggleAnimationPlayPause;
        handlers.StopAnimation = ExecuteStopAnimation;
        handlers.RestartAnimation = ExecuteRestartAnimation;
        handlers.StepPreviousAnimationFrame = () => ExecuteStepAnimationFrame(-1);
        handlers.StepNextAnimationFrame = () => ExecuteStepAnimationFrame(1);
        handlers.ResetBlendShapes = ExecuteResetBlendShapes;
        handlers.ResetMeshView = ExecuteResetMeshView;
        handlers.RotateMeshLeft = ExecuteRotateMeshLeft;
        handlers.RotateMeshRight = ExecuteRotateMeshRight;
        handlers.RotateMeshUp = ExecuteRotateMeshUp;
        handlers.RotateMeshDown = ExecuteRotateMeshDown;
        handlers.ResetMeshMaterialColor = ExecuteResetMeshMaterialColor;
        handlers.ExportPreviewModelAsync = ExportPreviewModelCommandHandlerAsync;
        handlers.BatchExportPreviewAnimationsAsync = BatchExportPreviewAnimationsCommandHandlerAsync;
        handlers.NavigateToReferencedAssetAsync = NavigateToReferencedAssetCommandHandlerAsync;
        handlers.ExportLinkedAssetsAsync = ExportLinkedAssetsCommandHandlerAsync;
        handlers.CopyMonoBehaviourJsonAsync = CopyMonoBehaviourJsonCommandHandlerAsync;
        handlers.NavigateToPPtrAsync = NavigateToReferencedAssetCommandHandlerAsync;
        handlers.NavigateToInspectorTargetAsync = NavigateToReferencedAssetCommandHandlerAsync;
        handlers.NavigateBackAsync = NavigateBackForActiveWorkspaceTabAsync;
        handlers.NavigateForwardAsync = NavigateForwardForActiveWorkspaceTabAsync;

        handlers.ViewSelectedScriptAsync = ViewSelectedScriptCommandHandlerAsync;
        handlers.CopyScriptCodeAsync = CopyScriptCodeCommandHandlerAsync;
        handlers.SaveScriptCodeAsync = SaveScriptCodeCommandHandlerAsync;
        handlers.ExportGhidraScriptAsync = ExportGhidraScriptCommandHandlerAsync;
        handlers.SelectScriptsFolderAsync = SelectScriptsFolderCommandHandlerAsync;
        handlers.ExportCSharpProjectAsync = ExportCSharpProjectCommandHandlerAsync;
        handlers.AuditIl2CppMetadataAsync = AuditIl2CppMetadataCommandHandlerAsync;
        handlers.SelectAssemblyExplorerTypeAsync = SelectAssemblyExplorerTypeCommandHandlerAsync;
        handlers.NavigateToScriptUsageAsync = NavigateToScriptUsageCommandHandlerAsync;
        WireScriptExplorerEvents();

        handlers.VideoPlayPauseAsync = ExecuteVideoPlayPauseAsync;
        handlers.VideoStopAsync = VideoStopAsync;
        handlers.VideoExportAsync = ExecuteVideoExportAsync;
        handlers.AudioPlayPauseAsync = ExecuteAudioPlayPauseAsync;
        handlers.AudioPlayAsync = ExecuteAudioPlayAsync;
        handlers.AudioPause = ExecuteAudioPause;
        handlers.AudioStop = AudioStop;

        handlers.WireframeModeChanged = mode => ApplyUnifiedDisplayWireframeMode(mode, saveSettings: true);
        handlers.ShadeModeChanged = mode => { if (GLPreviewControl != null) GLPreviewControl.ShadeMode = mode; };
        handlers.NormalModeChanged = mode => { if (GLPreviewControl != null) GLPreviewControl.NormalMode = mode; };
        handlers.ShowSkeletonChanged = visible =>
        {
            appSettings.ModelPreviewShowSkeleton = visible;
            if (GLPreviewControl != null) GLPreviewControl.ShowSkeleton = visible;
            QueueAvatarPreviewSettingsSave();
        };
        handlers.TextureChannelToggled = _ =>
        {
            PreviewSession.CopyChannelsTo(textureChannels);
            if (useGpuTexturePreview && TextureGLPreview?.IsVisible == true)
            {
                TextureGLPreview.SetChannels(textureChannels);
                UpdateGpuTextureInfo();
                return;
            }
            UpdateImagePreview();
        };

        ViewModel.Options.DisplayAllChanged += OnDisplayAllOptionChanged;
        ViewModel.Options.EnablePreviewChanged += OnEnablePreviewOptionChanged;
        ViewModel.Options.DisplayInfoChanged += OnDisplayInfoOptionChanged;
        ViewModel.Options.UseDiskDecompressionCacheChanged += OnUseDiskDecompressionCacheOptionChanged;
        ViewModel.Options.AutoLoadCatalogDependenciesChanged += OnAutoLoadCatalogDependenciesOptionChanged;
        ViewModel.Options.AutoLoadExternalDependenciesChanged += OnAutoLoadExternalDependenciesOptionChanged;
        ViewModel.Options.ShowErrorMessageChanged += OnShowErrorMessageOptionChanged;
        ViewModel.Options.ThemeChanged += OnThemeOptionChanged;
    }

    private void OnAssetListInspectorSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (isRefreshingFilterList || IsWindowClosingOrClosed) return;

        if (AssetListDataGrid.SelectedItem is AssetItem assetItem)
        {
            PreviewSession.ClearGameObjectInspector();
            RecordCurrentAssetInNavigationHistory(assetItem);
            OnWorkspaceTabsAssetSelected(assetItem);
        }
        else
        {
            PreviewSession.ClearMonoBehaviourTree();
            PreviewSession.ClearGameObjectInspector();
        }
    }

    private async Task CopyMonoBehaviourJsonCommandHandlerAsync()
    {
        var json = PreviewSession.MonoBehaviourFullJsonText;
        if (string.IsNullOrEmpty(json) && PreviewSession.HasDeferredMonoBehaviourJson)
        {
            var materialized = await PreviewSession.EnsureMonoBehaviourJsonMaterializedAsync();
            if (IsWindowClosingOrClosed)
            {
                return;
            }

            json = materialized.FullText;
        }

        if (!string.IsNullOrEmpty(json) && await ViewModel.DialogService.CopyTextToClipboardAsync(json))
        {
            StatusStripUpdate("Copied MonoBehaviour JSON to clipboard.");
        }
    }

    private void UnwireViewModelOptions()
    {
        ViewModel.Options.DisplayAllChanged -= OnDisplayAllOptionChanged;
        ViewModel.Options.EnablePreviewChanged -= OnEnablePreviewOptionChanged;
        ViewModel.Options.DisplayInfoChanged -= OnDisplayInfoOptionChanged;
        ViewModel.Options.UseDiskDecompressionCacheChanged -= OnUseDiskDecompressionCacheOptionChanged;
        ViewModel.Options.AutoLoadCatalogDependenciesChanged -= OnAutoLoadCatalogDependenciesOptionChanged;
        ViewModel.Options.AutoLoadExternalDependenciesChanged -= OnAutoLoadExternalDependenciesOptionChanged;
        ViewModel.Options.ShowErrorMessageChanged -= OnShowErrorMessageOptionChanged;
        ViewModel.Options.ThemeChanged -= OnThemeOptionChanged;
        UnwireUnreadableFiles();
    }

    private Task LoadFileCommandHandlerAsync() => GetLoadingCoordinator().LoadFileAsync(this);
    private Task LoadSingleFilesCoreAsync(string[] filePaths, bool allowPrompt, string statusPrefix) => GetLoadingCoordinator().LoadSingleFilesCoreAsync(this, filePaths, allowPrompt, statusPrefix);
    private bool PromptConfirmExternalCascade(int enqueuedSoFar, int currentFileExternalsCount) => _applicationLifecycleCoordinator?.PromptConfirmExternalCascade(ViewModel.DialogService, () => IsWindowClosingOrClosed || _isReturningToProjectManager, enqueuedSoFar, currentFileExternalsCount, _projectSessionScope?.CancellationToken ?? CancellationToken.None) ?? false;
    private Task LoadFolderCommandHandlerAsync() => GetLoadingCoordinator().LoadFolderAsync(this);
    private Task LoadFolderEagerCommandHandlerAsync() => GetLoadingCoordinator().LoadFolderEagerCommandAsync(this);
    private Task LoadFolderEagerAsync(string folderPath, bool promptForDecryptionKey = true, bool forceProjectAnalysisRefresh = false) => GetLoadingCoordinator().LoadFolderEagerAsync(this, folderPath, promptForDecryptionKey, forceProjectAnalysisRefresh);
    private void CancelProgressiveScan() => GetLoadingCoordinator().CancelProgressiveScan();
    private Task BeginProgressiveLoadAsync(string[] paths, string statusPrefix, bool promptForDecryptionKey = true, bool forceProjectAnalysisRefresh = false) => GetLoadingCoordinator().BeginProgressiveLoadAsync(this, paths, statusPrefix, promptForDecryptionKey, forceProjectAnalysisRefresh);
    private void LoadPathsProgressiveAsync(string[] paths, bool forceProjectAnalysisRefresh = false) =>
        TrackWindowInFlightTask(
            GetLoadingCoordinator().LoadPathsProgressiveAsync(this, paths, forceProjectAnalysisRefresh),
            "load-paths-progressive");
    internal static List<string> ResolveColdIndexFiles(string folderPath, ProjectScanResult? scanResult, Action<string>? mergeSplitAssets = null, Func<string, string[]>? enumerateFiles = null) => ProjectLoadingCoordinator.ResolveColdIndexFiles(folderPath, scanResult, mergeSplitAssets, enumerateFiles);
    private int AppendNewLazyAssetsFromProjectIndex(int? maxHandlesToDrain = null) => GetLoadingCoordinator().AppendNewLazyAssetsFromProjectIndex(this, maxHandlesToDrain);
    private int AppendLazyArenaIndices(ReadOnlySpan<int> pendingIndices) => GetLoadingCoordinator().AppendLazyArenaIndices(this, pendingIndices);
    private static void UpdateLazyAssetItemHandle(AssetItem assetItem, AssetHandle handle) => ProjectLoadingCoordinator.UpdateLazyAssetItemHandle(assetItem, handle);
    private void BuildAssetStructures(bool incremental = false) => AsyncTaskObserver.Observe(BuildAssetStructuresAsync(incremental), "BuildAssetStructures");
    private Task BuildAssetStructuresAsync(bool incremental = false, bool showStructureProgress = false) => GetLoadingCoordinator().BuildAssetStructuresAsync(this, incremental, showStructureProgress);
    private void SaveCurrentProjectAfterLoad(string? productName, int assetCount, int exportableAssetCount) => Services.Lifecycle.ProjectSessionCoordinator.SaveCurrentProjectAfterLoad(projectContext, _sqliteCache, currentScanResult, productName, assetCount, exportableAssetCount);
    internal static string BuildSafeClassStructurePath(string savePath, string? unityVersion, string? typeName) => ProjectLoadingCoordinator.BuildSafeClassStructurePath(savePath, unityVersion, typeName);
    internal static int ExportClassStructuresToDisk(string savePath, IEnumerable<(string UnityVersion, string TypeName, string Content)> items, Action<int, int>? progressCallback = null) => ProjectLoadingCoordinator.ExportClassStructuresToDisk(savePath, items, progressCallback);
    private Task ExportClassStructuresCommandHandlerAsync() => GetLoadingCoordinator().ExportClassStructuresAsync(this);
    private void HideProjectAnalysisBanner() => ProjectSession.ApplyProjectAnalysis((ProjectAnalysisReport?)null);

    private void Window_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void Window_Drop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;

        var paths = e.DataTransfer.TryGetFiles()?
            .Select(x => x.Path.LocalPath)
            .Where(x => File.Exists(x) || Directory.Exists(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (paths == null || paths.Length == 0) return;

        await AsyncTaskObserver.RunGuardedUiEventAsync(
            () => GetLoadingCoordinator().LoadDroppedPathsAsync(this, paths),
            "MainWindow.Window_Drop");
    }

    private async Task ReturnToProjectManagerCommandHandlerAsync()
    {
        var coordinator = _applicationLifecycleCoordinator;
        if (coordinator == null)
        {
            return;
        }

        try
        {
            var navigated = await coordinator.ExecuteReturnToProjectManagerAsync(
                () => IsWindowClosingOrClosed,
                ConfirmLeaveScene3DSessionAsync,
                () => GetResourceLifetimeCoordinator().StopActiveBackgroundWorkForNavigationAsync(this),
                () => projectContext?.Project.Id ?? ViewModel.ProjectSession.SelectedProjectRecord?.Id,
                NavigateHostToProjectManager);
            if (!navigated && !IsWindowClosingOrClosed)
            {
                _resourceLifetimeCoordinator?.ResetPendingPrompts();
            }
        }
        catch
        {
            if (!IsWindowClosingOrClosed)
            {
                _resourceLifetimeCoordinator?.ResetPendingPrompts();
            }
            throw;
        }
    }

    private bool NavigateHostToProjectManager(string? currentProjectId)
    {
        if (global::Avalonia.Application.Current is App app)
        {
            return app.NavigateToProjectManager(this, currentProjectId);
        }

        var projectManager = new ProjectManagerWindow(initialSelectedProjectId: currentProjectId, autoRefresh: false);
        if (global::Avalonia.Application.Current?.ApplicationLifetime is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            desktop.MainWindow = projectManager;
        }

        projectManager.Show();
        projectManager.Activate();
        TeardownProjectSession();
        Close();
        projectManager.BeginRefreshProjects(currentProjectId);
        return true;
    }

    internal void TeardownProjectSession()
    {
        if (Interlocked.Exchange(ref _projectSessionTornDown, 1) != 0)
        {
            return;
        }

        _applicationLifecycleCoordinator?.CancelPendingPrompts();
        var lifetime = GetResourceLifetimeCoordinator();
        ProjectSessionTeardown = TeardownProjectSessionAsync(lifetime);
    }

    private async Task TeardownProjectSessionAsync(ResourceLifetimeCoordinator lifetime)
    {
        try
        {
            await lifetime.ExecuteUnifiedTeardownAsync(this, GpuPresentationShutdownTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Project session teardown failed: {ex.Message}");
        }
        finally
        {
            var realShutdown = GpuPresentationShutdown;
            if (realShutdown.IsCompleted)
            {
                _gpuPresentationShutdownCompletionTcs.TrySetResult();
            }
            else
            {
                _ = realShutdown.ContinueWith(
                    static (_, state) => ((TaskCompletionSource)state!).TrySetResult(),
                    _gpuPresentationShutdownCompletionTcs,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _windowOpenedOnce = true;
        _applicationLifecycleCoordinator?.ScheduleStartupUpdateCheck();
        UpdateWindowVisibilitySuspension();
    }

    protected override void OnPropertyChanged(global::Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty || change.Property == IsVisibleProperty)
        {
            UpdateWindowVisibilitySuspension();
        }
    }

    private void UpdateWindowVisibilitySuspension()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        bool hiddenOrMinimized = WindowState == WindowState.Minimized || !IsVisible;
        if (hiddenOrMinimized)
        {
            if (!_windowOpenedOnce || _suspendedForWindowVisibility)
            {
                return;
            }

            _suspendedForWindowVisibility = true;
            SuspendPreviewForHiddenTab();
            return;
        }

        if (!_suspendedForWindowVisibility)
        {
            return;
        }

        _suspendedForWindowVisibility = false;
        if (RightTabControl != null && RightTabControl.SelectedIndex != 0)
        {
            return;
        }

        if (ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading)
        {
            ResumeScene3DPreviewForVisibleTab();
        }
        else if (ViewModel.Live2DPreview.IsActive)
        {
            ResumeLive2DPreviewForVisibleTab();
        }
        else
        {
            _previewLifecycle.ResumeActiveSession();
            _tabSuspensionCoordinator.ResumeTab(ActiveWorkspaceScope?.ActiveTabScope, this);
        }
    }

    private Task CheckForUpdatesCommandHandlerAsync()
        => _applicationLifecycleCoordinator?.CheckForUpdatesAsync(ViewModel.UpdateState) ?? ViewModel.UpdateState.OpenUpdateDialogCommand.ExecuteAsync();

    private Task ShowAboutDialogCommandHandlerAsync()
    {
        var message = ApplicationLifecycleCoordinator.BuildAboutDialogMessage(ViewModel.UpdateState);
        return ViewModel.DialogService.ShowMessageAsync("About AssetStudio", message);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_scene3DCloseConfirmed && _scene3DCoordinator?.State.SessionEdits.HasPendingEdits == true && IsVisible)
        {
            e.Cancel = true;
            base.OnClosing(e);
            TrackWindowInFlightTask(ConfirmScene3DSessionBeforeClosingAsync(), "confirm-scene3d-close");
            return;
        }

        TeardownProjectSession();
        if (!_gpuShutdownTimedOut && (!GpuPresentationShutdownCompletion.IsCompleted || !ProjectSessionTeardown.IsCompleted))
        {
            // Keep the dispatcher alive for the compositor's in-flight update and active teardown drain.
            // Blocking here would prevent the producer from learning which
            // binary semaphore the compositor consumed.
            e.Cancel = true;
            if (!_waitingForGpuShutdown)
            {
                _waitingForGpuShutdown = true;
                AsyncTaskObserver.Observe(CloseAfterGpuPresentationAsync(), "MainWindow.CloseAfterGpuPresentation");
            }
        }
        base.OnClosing(e);
    }

    private async Task CloseAfterGpuPresentationAsync()
    {
        var teardown = ProjectSessionTeardown;
        if (!teardown.IsCompleted)
        {
            try
            {
                await teardown.ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Project session teardown faulted during window close: {ex.Message}");
            }
        }

        var shutdownCompletion = GpuPresentationShutdownCompletion;
        if (!shutdownCompletion.IsCompleted)
        {
            try
            {
                await shutdownCompletion.WaitAsync(GpuPresentationShutdownTimeout).ConfigureAwait(true);
            }
            catch (TimeoutException)
            {
                AsyncTaskObserver.Observe(shutdownCompletion, "MainWindow.GpuPresentationShutdown");
                _gpuShutdownTimedOut = true;
                Logger.Warning($"Timed out waiting {GpuPresentationShutdownTimeout.TotalSeconds:0.#}s for GPU presentation shutdown; proceeding with window close.");
            }
            catch (Exception ex)
            {
                Logger.Warning($"GPU presentation shutdown faulted during window close: {ex.Message}");
            }
        }
        Dispatcher.UIThread.Post(Close);
    }

    private async Task ShutdownGpuPresentationAsync()
    {
        try
        {
            await Task.WhenAll(
                CloseSceneGpuPresentationAsync(),
                GLPreviewControl?.DisposeNativeMeshRendererAsync(finalTeardown: true) ?? Task.CompletedTask).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Logger.Warning($"GPU presentation shutdown failed: {ex.Message}");
        }
    }

    private void ScheduleDeferredGpuScopesRelease()
    {
        var shutdown = GpuPresentationShutdown;
        if (shutdown.IsCompleted)
        {
            ReleaseDeferredGpuScopes();
            return;
        }

        AsyncTaskObserver.Observe(ReleaseDeferredGpuScopesAfterShutdownAsync(shutdown), "MainWindow.ReleaseDeferredGpuScopes");
    }

    private async Task ReleaseDeferredGpuScopesAfterShutdownAsync(Task shutdown)
    {
        try
        {
            await shutdown.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning($"Error awaiting GPU shutdown before releasing deferred GPU scopes: {ex.Message}");
        }

        ReleaseDeferredGpuScopes();
    }

    private void ReleaseDeferredGpuScopes()
    {
        if (Interlocked.Exchange(ref _deferredGpuScopesReleased, 1) != 0)
        {
            return;
        }

        try
        {
            _renderDeviceLease?.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to dispose render device lease: {ex.Message}");
        }

        if (_ownsCompositionRoot)
        {
            try
            {
                _compositionRoot?.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to dispose owned composition root: {ex.Message}");
            }
        }
    }

    private async Task ConfirmScene3DSessionBeforeClosingAsync()
    {
        if (!await ConfirmLeaveScene3DSessionAsync())
        {
            return;
        }

        _scene3DCloseConfirmed = true;
        Close();
    }

    // Explicit IProjectLoadingHost implementation
    MainWindowViewModel IProjectLoadingHost.ViewModel => ViewModel;
    AssetsManager IProjectLoadingHost.AssetsManager => assetsManager;
    SQLiteProjectIndexCache IProjectLoadingHost.SqliteCache => _sqliteCache;
    AppSettings IProjectLoadingHost.AppSettings => appSettings;
    ProjectLaunchContext? IProjectLoadingHost.ProjectContext => projectContext;
    ProjectSessionScope? IProjectLoadingHost.ProjectSessionScope => _projectSessionScope;
    IUiDispatcher IProjectLoadingHost.UiDispatcher => _compositionRoot?.UiDispatcher ?? AvaloniaUiDispatcher.Instance;
    ProjectScanResult? IProjectLoadingHost.CurrentScanResult { get => currentScanResult; set => currentScanResult = value; }
    bool IProjectLoadingHost.IsWindowClosingOrClosed => IsWindowClosingOrClosed;
    bool IProjectLoadingHost.IsReturningToProjectManager => _isReturningToProjectManager;
    long IProjectLoadingHost.LazyIndexingSessionId => lazyIndexingSessionId;
    int IProjectLoadingHost.LastReadableAssetFileCount => _lastReadableAssetFileCount;
    int IProjectLoadingHost.LastEncryptedFileCount => _lastEncryptedFileCount;
    bool IProjectLoadingHost.IsArenaAssetListMode { get => _isArenaAssetListMode; set => _isArenaAssetListMode = value; }
    bool IProjectLoadingHost.IsBuildingAssetStructures { get => isBuildingAssetStructures; set => isBuildingAssetStructures = value; }
    bool IProjectLoadingHost.IsBuildingLazyConnections { get => isBuildingLazyConnections; set => isBuildingLazyConnections = value; }
    int IProjectLoadingHost.ExportableAssetCount => ExportableAssetCount;
    int IProjectLoadingHost.VisibleAssetCount => VisibleAssetCount;
    IReadOnlyList<AssetItem> IProjectLoadingHost.VisibleAssets => visibleAssets;
    VirtualAssetList IProjectLoadingHost.VisibleAssetItems => visibleAssetItems;
    IReadOnlyList<AssetClassItem> IProjectLoadingHost.AssetClassItems => assetClassItems;
    AssetClassItem? IProjectLoadingHost.ClassFilterOverride => classFilterOverride;
    string? IProjectLoadingHost.AssetListSortMember => assetListSortMember;
    bool IProjectLoadingHost.AssetListSortDescending => assetListSortDescending;
    string? IProjectLoadingHost.CurrentSearchText => listSearch?.Text?.Trim();
    string? IProjectLoadingHost.CurrentlySelectedUniqueId => _currentlySelectedUniqueID;
    int IProjectLoadingHost.ForegroundLazyLoadCount => Volatile.Read(ref foregroundLazyLoadCount);
    bool IProjectLoadingHost.ActiveMeshMaterialsLoading => _activeMeshMaterialsLoading;
    bool IProjectLoadingHost.IsVideoPreviewBusyForPreload => IsVideoPreviewBusyForPreload();
    ConcurrentDictionary<string, string> IProjectLoadingHost.LazySourcePathBySerializedFile => lazySourcePathBySerializedFile;
    ConcurrentDictionary<string, string> IProjectLoadingHost.LazySourceFileSearchCache => lazySourceFileSearchCache;
    ConcurrentDictionary<string, string> IProjectLoadingHost.ResolvedSourcePathCache => resolvedSourcePathCache;
    object IProjectLoadingHost.PreviewCacheLock => previewCacheLock ?? RelationCaches.SyncRoot;
    object IProjectLoadingHost.PreloaderLock => preloaderLock;
    HashSet<string> IProjectLoadingHost.PreloadedUniqueIds => preloadedUniqueIds;
    HashSet<ClassIDType>? IProjectLoadingHost.GetSelectedFilterTypesIfNotAll() => filterTypeAll.IsChecked != true ? GetFilterTypeItems().Where(x => x.IsChecked == true && x.Tag is ClassIDType).Select(x => (ClassIDType)x.Tag!).ToHashSet() : null;
    List<ClassIDType> IProjectLoadingHost.GetActiveFilterTypesList() => filterTypeAll.IsChecked != true ? GetFilterTypeItems().Where(x => x.IsChecked == true && x.Tag is ClassIDType).Select(x => (ClassIDType)x.Tag!).ToList() : new List<ClassIDType>();
    Task<IReadOnlyList<string>> IProjectLoadingHost.PickOpenFilesDialogAsync(string title, bool allowMultiple) => PickOpenFilesDialogAsync(title, allowMultiple);
    Task<string?> IProjectLoadingHost.PickLoadFolderDialogAsync(string title) => PickLoadFolderDialogAsync(title);
    Task<string?> IProjectLoadingHost.PickExportFolderDialogAsync(string title) => PickExportFolderDialogAsync(title);
    Task<RiskyLoadChoice> IProjectLoadingHost.ConfirmFolderLoadIfRiskyAsync(string folderPath) => ConfirmFolderLoadIfRisky(folderPath);
    Task<(int ReadableCount, int EncryptedCount, IReadOnlyList<StreamEncryptionBarrier> Barriers)> IProjectLoadingHost.InspectSingleFilesForEncryptionAsync(string[] filePaths, bool allowPrompt) => InspectSingleFilesForEncryptionAsync(filePaths, allowPrompt);
    Task<ProjectScanResult> IProjectLoadingHost.PromptForDecryptionKeyOnScanIfNeededAsync(string folderPath, ProjectScanResult scanResult, string statusPrefix) => PromptForDecryptionKeyOnScanIfNeededAsync(folderPath, scanResult, statusPrefix);
    void IProjectLoadingHost.EnsureLocalDecryptionLoaded(string? projectRoot) => EnsureLocalDecryptionLoaded(projectRoot);
    void IProjectLoadingHost.RecordLoadedSourcePaths(string[] paths, bool isEager, bool isSingleFiles, string statusPrefix) => RecordLoadedSourcePaths(paths, isEager, isSingleFiles, statusPrefix);
    void IProjectLoadingHost.ApplyManualCoverageToUi(int readableCount, int encryptedCount, IReadOnlyList<StreamEncryptionBarrier> barriers) => ApplyManualCoverageToUi(readableCount, encryptedCount, barriers);
    void IProjectLoadingHost.ApplyScanCoverageToUi(ProjectScanResult? scanResult) => ApplyScanCoverageToUi(scanResult);
    double IProjectLoadingHost.ComputeEffectiveLoadingProgress(double stagePercent) => ComputeEffectiveLoadingProgress(stagePercent);
    string IProjectLoadingHost.FormatPartialCoverageSuffix() => FormatPartialCoverageSuffix();
    void IProjectLoadingHost.SaveLoadFolder(string path) => SaveLoadFolder(path);
    void IProjectLoadingHost.SaveExportFolder(string path) => SaveExportFolder(path);
    void IProjectLoadingHost.ResetFormPreservingWorkspaceTabs() => ResetFormPreservingWorkspaceTabs();
    void IProjectLoadingHost.PrepareWorkspaceTabsForLoadedProject() => PrepareWorkspaceTabsForLoadedProject();
    void IProjectLoadingHost.ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad() => ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad();
    void IProjectLoadingHost.ApplyUnityVersionOption() => ApplyUnityVersionOption();
    void IProjectLoadingHost.StartProjectAnalysisAsync(string folderPath, bool forceRefresh) => StartProjectAnalysisAsync(folderPath, forceRefresh);
    bool IProjectLoadingHost.PromptConfirmExternalCascade(int enqueuedSoFar, int currentFileExternalsCount) => PromptConfirmExternalCascade(enqueuedSoFar, currentFileExternalsCount);
    void IProjectLoadingHost.ShowMemoryPressureError(MemoryPressureException ex) => ShowMemoryPressureError(ex);
    void IProjectLoadingHost.StatusStripUpdate(string text) => StatusStripUpdate(text);
    void IProjectLoadingHost.Log(LoggerEvent loggerEvent, string message) => logger.Log(loggerEvent, message);
    void IProjectLoadingHost.ShowIndexingProgressPanel(IndexingProgressUpdate update, int percentDecimals) => ShowIndexingProgressPanel(update, percentDecimals);
    void IProjectLoadingHost.ShowIndexingProgressPanel(ProjectIndexingState state, int percentDecimals) => ShowIndexingProgressPanel(state, percentDecimals);
    void IProjectLoadingHost.ShowIndexingProgressPanel(string status, int processedFiles, int totalFiles, int pendingFiles, double percentComplete, string currentFile, string lastReadFile, DateTime? updatedAt, int percentDecimals) => ShowIndexingProgressPanel(status, processedFiles, totalFiles, pendingFiles, percentComplete, currentFile, lastReadFile, updatedAt, percentDecimals);
    void IProjectLoadingHost.BuildFilterTypeMenu() => BuildFilterTypeMenu();
    void IProjectLoadingHost.EnsureAssetListItemsSource() => EnsureAssetListItemsSource();
    void IProjectLoadingHost.SyncFilterInputsToAssetListViewModel() => SyncFilterInputsToAssetListViewModel();
    Task IProjectLoadingHost.FilterAssetListAsync(CancellationToken token) => FilterAssetListAsync(token);
    void IProjectLoadingHost.FilterAssetClasses() => FilterAssetClasses();
    void IProjectLoadingHost.UpdateAssetClassesIncremental(List<AssetClassItem> items) => UpdateAssetClassesIncremental(items);
    void IProjectLoadingHost.RefreshLazySceneHierarchyAsync(long sessionId) => RefreshLazySceneHierarchyAsync(sessionId);
    void IProjectLoadingHost.ResetAssetGalleryThumbnails() => ResetAssetGalleryThumbnails();
    void IProjectLoadingHost.TriggerAutoRefreshActivePreviewIfNeeded() => TriggerAutoRefreshActivePreviewIfNeeded();
    void IProjectLoadingHost.SaveCurrentProjectAfterLoad(string? productName, int assetCount, int exportableAssetCount) => SaveCurrentProjectAfterLoad(productName, assetCount, exportableAssetCount);
    void IProjectLoadingHost.ClearObjectToAssetItemCache() { lock (previewCacheLock ?? RelationCaches.SyncRoot) { objectToAssetItemCache = null; } }
    void IProjectLoadingHost.ClearPreviewSessionCachesAfterCacheClear()
    {
        lock (previewCacheLock ?? RelationCaches.SyncRoot)
        {
            meshToMaterialsCache = null;
            meshAssociatedRenderersCache = null;
            meshSourceTypesCache = null;
            materialMainTextureCache = null;
            materialPreviewMaterialCache = null;
            materialTextureSlotsCache = null;
        }
        _animationRigPreviewCache.Clear();
        ClearPreparedCompositePreviewCache();
        _assetSelectionCoordinator?.InvalidateAllGalleryThumbnails();
    }
    void IProjectLoadingHost.ApplyEagerBuildResult(ProjectAssetStructuresBuildResult result, bool incremental)
    {
        var legacy = ToLegacyBuildResult(result);
        if (incremental)
        {
            _eagerExportableAssets = result.ExportableAssets;
            ApplyExportableAssetIndexes(legacy);
            assetClassItems = result.AssetClassItems;
            BuildFilterTypeMenu();
            if (result.NewExportableAssets.Count > 0) AppendFilteredAssetsToVisible(result.NewExportableAssets);
            UpdateAssetClassesIncremental(result.AssetClassItems);
            return;
        }

        _eagerExportableAssets = result.ExportableAssets;
        ApplyExportableAssetIndexes(legacy);
        sceneTreeNodes = result.SceneTreeNodes;
        treeSearchSession.Invalidate();
        appliedTreeSearchMatches = null;
        treeSearchResults.Clear();
        nextGameObjectSearchIndex = 0;
        objectToAssetItemCache = result.ObjectToAssetItemCache;
        meshToMaterialsCache = result.MeshToMaterialsCache;
        meshAssociatedRenderersCache = result.MeshAssociatedRenderersCache;
        meshSourceTypesCache = result.MeshSourceTypesCache;
        materialMainTextureCache = result.MaterialMainTextureCache;
        materialPreviewMaterialCache = result.MaterialPreviewMaterialCache;
        materialTextureSlotsCache = result.MaterialTextureSlotsCache;
        animationClipAvatarCache = result.AnimationClipAvatarCache;
        avatarMeshCache = result.AvatarMeshCache;
        avatarMeshesCache = BuildAvatarMeshListCache(result.AvatarMeshCache);
        meshAvatarCache = result.MeshAvatarCache;
        animationClipTransformBindingsCache = result.AnimationClipTransformBindingsCache;
        assetClassItems = result.AssetClassItems;
        BuildFilterTypeMenu();
    }
    void IProjectLoadingHost.ApplyEagerSceneHierarchy(List<GameObjectNode> eagerRoots) => ApplyEagerSceneHierarchy(eagerRoots);
    bool IProjectLoadingHost.IsIdentityArenaIndices(int[] indices, int count) => IsIdentityArenaIndices(indices, count);
    bool IProjectLoadingHost.IsStrictlyIncreasingIndices(int[] indices, int count) => IsStrictlyIncreasingIndices(indices, count);
    bool IProjectLoadingHost.ShouldPauseBackgroundWork() => ShouldPauseBackgroundWork();
    Task IProjectLoadingHost.WaitForUserInteractionPriorityToClearAsync(CancellationToken token) => WaitForUserInteractionPriorityToClearAsync(token);
    void IProjectLoadingHost.YieldBackgroundWorkForUserInteraction() => YieldBackgroundWorkForUserInteraction();
    string IProjectLoadingHost.FormatAssetClass(AssetClassItem item) => FormatAssetClass(item);
    bool IProjectLoadingHost.ShouldSkipPreloadWindowForVideo(AssetItem currentItem) => ShouldSkipPreloadWindowForVideo(currentItem);
    void IProjectLoadingHost.RemovePendingFileFromProgressiveQueue(string sourcePath) => RemovePendingFileFromProgressiveQueue(sourcePath);
    string? IProjectLoadingHost.ResolveLazyHandleSourcePath(AssetHandle handle) => ResolveLazyHandleSourcePath(handle);
    void IProjectLoadingHost.RememberLazySourcePath(string? sourcePath) => RememberLazySourcePath(sourcePath);
    void IProjectLoadingHost.RememberLazyHandleSourcePath(AssetHandle handle) => RememberLazyHandleSourcePath(handle);
    void IProjectLoadingHost.RememberLazySourcePathForSerializedFile(string? serializedFileName, string? sourcePath) => RememberLazySourcePathForSerializedFile(serializedFileName, sourcePath);
    OperationScope? IProjectLoadingHost.BeginScopedOperation(TaskCenterCategory category, string title, string? detail, bool canCancel, CancellationToken externalCancellationToken) => BeginScopedOperation(category, title, detail, canCancel, externalCancellationToken);
    ExecutionContextToken IProjectLoadingHost.CaptureExecutionContextToken() => CaptureCurrentExecutionToken(includeActiveTab: false);
    ShaderPreviewSceneCache? IProjectLoadingHost.SessionShaderSceneCache => _projectSessionScope?.ShaderSceneCache;

    ModBatchQueueService? IModdingWorkflowHost.SessionBatchQueue => _projectSessionScope?.ModBatchQueue;
    ExecutionContextToken IWorkspaceHost.CaptureExecutionContextToken() => CaptureCurrentExecutionToken();
    CancellationToken IWorkspaceHost.SessionCancellationToken => _projectSessionScope?.CancellationToken ?? CancellationToken.None;
    CancellationToken IWorkspaceHost.ActiveTabCancellationToken => _workspaceScope?.ActiveTabScope?.CancellationToken ?? CancellationToken.None;
    ModBatchQueueService? IWorkspaceHost.SessionModBatchQueue => _projectSessionScope?.ModBatchQueue;

    // Explicit IResourceLifetimeTeardownHost implementation
    AssetLoadingService IResourceLifetimeNavigationHost.LoadingService => ViewModel.LoadingService;
    void IResourceLifetimeNavigationHost.SnapshotAndSaveWorkspaceTabsIfReady() => SnapshotAndSaveWorkspaceTabsIfReady();
    void IResourceLifetimeNavigationHost.TeardownActiveProjectSession() => TeardownActiveProjectSession();
    void IResourceLifetimeNavigationHost.CancelLazySceneHierarchyOperations() => CancelLazySceneHierarchyOperations();
    void IResourceLifetimeNavigationHost.CancelProgressiveScan() => CancelProgressiveScan();
    void IResourceLifetimeNavigationHost.CancelProjectAnalysis() => CancelProjectAnalysis();
    void IResourceLifetimeNavigationHost.CancelPendingArenaCoalescedSort() => CancelPendingArenaCoalescedSort();
    void IResourceLifetimeNavigationHost.CancelPendingPreview() => CancelPendingPreview();
    void IResourceLifetimeNavigationHost.CancelRequestCoordinators()
    {
        _previewRequestCoordinator.CancelCurrent();
        _dumpRequestCoordinator.CancelCurrent();
        _referencesRequestCoordinator.CancelCurrent();
        _scriptRequestCoordinator.CancelCurrent();
        _animationPreviewCoordinator.CancelCurrent();
    }
    void IResourceLifetimeNavigationHost.CancelPreloader()
        => AssetStudio.Modding.ProjectLoadingService.CancelPreloadWindow(preloaderLock, ref preloaderCts, preloadedUniqueIds, clearPreloadedIds: true);
    void IResourceLifetimeNavigationHost.StopMediaAndTimersForNavigation()
    {
        Stop2DAnimation();
        AudioReset(recreateAudioPlayer: false);
        VideoReset(clearTempCache: true);
    }
    void IResourceLifetimeNavigationHost.FlushAvatarPreviewSettingsSave() => FlushAvatarPreviewSettingsSave();

    MainWindowViewModel IResourceLifetimeTeardownHost.ViewModel => ViewModel;
    AssetsManager IResourceLifetimeTeardownHost.AssetsManager => assetsManager;
    AssemblyLoader IResourceLifetimeTeardownHost.AssemblyLoader => assemblyLoader;
    SQLiteProjectIndexCache IResourceLifetimeTeardownHost.SqliteCache => _sqliteCache;
    ProjectSessionCoordinatorService IResourceLifetimeTeardownHost.ProjectSessionCoordinatorService => _projectSessionCoordinator;
    PreviewResolutionCoordinatorService IResourceLifetimeTeardownHost.PreviewResolutionCoordinatorService => _previewResolutionCoordinator;
    ProjectSessionScope? IResourceLifetimeTeardownHost.ProjectSessionScope => _projectSessionScope;
    WorkspaceScope? IResourceLifetimeTeardownHost.WorkspaceScope => _workspaceScope;
    RenderDeviceScope? IResourceLifetimeTeardownHost.RenderDeviceScope => null;
    ApplicationCompositionRoot? IResourceLifetimeTeardownHost.OwnedCompositionRoot => null;
    bool IResourceLifetimeTeardownHost.UsesExplicitTeardownStages => true;

    IReadOnlyList<Task> IResourceLifetimeTeardownHost.GetInFlightTasks() => SnapshotWindowInFlightTasks();

    void IResourceLifetimeTeardownHost.StopStreamingForTeardown()
    {
        _scene3DCoordinator?.SuspendForHiddenTab();
        Stop2DAnimation();
        AudioReset(recreateAudioPlayer: false);
        VideoReset(clearTempCache: true);
    }

    async Task IResourceLifetimeTeardownHost.DrainStreamingForTeardownAsync(TimeSpan timeout)
    {
        var cacheFolder = GetCurrentCacheFolderPath();
        var clearAll = !ActiveSessionRegistry.HasOtherActiveSessions(_projectSessionScope);
        var galleryFlushTask = _assetSelectionCoordinator?.FlushPersistentThumbnailCacheAsync() ?? Task.CompletedTask;
        var drainTask = Task.Run(() =>
        {
            try
            {
                if (clearAll)
                {
                    AssetStudio.Modding.ProjectPreviewCache.CancelAndDrainAll();
                }
                else
                {
                    AssetStudio.Modding.ProjectPreviewCache.CancelAndDrainForProject(cacheFolder);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to drain project preview cache during teardown: {ex.Message}");
            }
        });

        if (!drainTask.IsCompleted)
        {
            if (timeout <= TimeSpan.Zero)
            {
                AsyncTaskObserver.Observe(drainTask, "MainWindow.DrainProjectPreviewCache");
                Logger.Warning("No remaining budget to wait for project preview cache drain during teardown.");
            }
            else
            {
                try { await drainTask.WaitAsync(timeout).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    AsyncTaskObserver.Observe(drainTask, "MainWindow.DrainProjectPreviewCache");
                    Logger.Warning($"Timed out waiting {timeout.TotalSeconds:0.#}s for project preview cache drain during teardown.");
                }
            }
        }
        else
        {
            await drainTask.ConfigureAwait(false);
        }
        await galleryFlushTask.ConfigureAwait(false);
    }

    void IResourceLifetimeTeardownHost.SuspendRenderingForTeardown()
    {
        _tabSuspensionCoordinator.SuspendTab(ActiveWorkspaceScope?.ActiveTabScope, this);
        StopScene3DShaderFrameLoop();
        StopParticleAnimationLoop();
        _scene3DAnimationTimer?.Stop();
        _scene3DShaderTimer?.Stop();
        _live2DPreviewTimer?.Stop();
        _particlePreviewTimer?.Stop();
        _2dAnimTimer?.Stop();
        _audioTimer?.Stop();
        _ffmpegVideoTimer?.Stop();
        avatarPreviewSettingsSaveTimer?.Stop();
    }

    async Task<bool> IResourceLifetimeTeardownHost.SynchronizeGraphicsAsync(TimeSpan timeout)
    {
        Task shutdownTask;
        if (Dispatcher.UIThread.CheckAccess())
        {
            shutdownTask = ShutdownGpuPresentationAsync();
            GpuPresentationShutdown = shutdownTask;
        }
        else
        {
            Task? dispatchedTask = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var task = ShutdownGpuPresentationAsync();
                GpuPresentationShutdown = task;
                dispatchedTask = task;
            });
            shutdownTask = dispatchedTask ?? Task.CompletedTask;
        }

        if (shutdownTask.IsCompleted)
        {
            Volatile.Write(ref _gpuShutdownCompleted, 1);
            _gpuPresentationShutdownCompletionTcs.TrySetResult();
            return true;
        }

        _ = shutdownTask.ContinueWith(
            static (_, state) => ((TaskCompletionSource)state!).TrySetResult(),
            _gpuPresentationShutdownCompletionTcs,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            await shutdownTask.WaitAsync(timeout).ConfigureAwait(false);
            Volatile.Write(ref _gpuShutdownCompleted, 1);
            return true;
        }
        catch (TimeoutException)
        {
            _gpuShutdownTimedOut = true;
            AsyncTaskObserver.Observe(shutdownTask, "MainWindow.GpuPresentationShutdown");
            Logger.Warning($"Timed out waiting {timeout.TotalSeconds:0.#}s for GPU presentation shutdown; deferring render device lease release until shutdown exits.");
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warning($"GPU presentation shutdown faulted: {ex.Message}");
            Volatile.Write(ref _gpuShutdownCompleted, 1);
            return true;
        }
    }

    async ValueTask IResourceLifetimeTeardownHost.ReleasePreviewsForTeardownAsync()
    {
        TextureGLPreviewControl? textureGl = null;
        Action releaseAction = () =>
        {
            _tabSuspensionCoordinator.ClearAllSnapshots();
            TeardownWorkspaceTabs();
            ClearPreview();
            ClearMaterialShaderPreviewSession();
            DisposeAssetGallery();
            CloseAllDockedEditors(restoreLivePreview: false);
            _previewResolutionCoordinator.ClearActivePreview();
            DisposeLive2DDisplayBitmap();
            Stop2DAnimation();
            DisposePendingPostedBitmaps();
            ReleaseGlPreviewResources();
            textureGl = TextureGLPreview;
            Interlocked.Exchange(ref _previewSurfaceHost, null)?.Dispose();
            TeardownPreviewPipelineTelemetry();
            _previewLifecycle.Dispose();
            Interlocked.Exchange(ref _meshPreviewCoordinator, null)?.Dispose();
            Interlocked.Exchange(ref _scene3DCoordinator, null)?.Dispose();
            TeardownWorkspaceUx();
            DetachAssetListScrollViewer();
            DetachAssetClassesScrollViewer();
            _uiVirtualizationState.Dispose();
            Interlocked.Exchange(ref _assetReferenceCoordinator, null)?.Dispose();
            Interlocked.Exchange(ref _assetNavigationCoordinator, null)?.Dispose();
        };

        if (Dispatcher.UIThread.CheckAccess())
        {
            releaseAction();
        }
        else
        {
            await Dispatcher.UIThread.InvokeAsync(releaseAction);
        }

        if (textureGl != null)
        {
            try
            {
                await textureGl.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to dispose TextureGLPreview: {ex.Message}");
            }
        }
    }

    void IResourceLifetimeTeardownHost.UnregisterEventsForTeardown()
    {
        UnwireScene3DAndLive2DPreviewHooks();
        UnwireSceneHierarchyViewModelHandlers();
        UnwireViewModelOptions();
        ViewModel.CommandHandlers.Clear();
        ((IResourceLifetimeTeardownHost)this).DetachUiEventHandlersAndTimers();
    }

    void IResourceLifetimeTeardownHost.ReleaseNativeResourcesForTeardown(bool graphicsSynchronized)
    {
        CloseActiveGlobalSearchDialog();
        if (_unreadableFilesWindow != null)
        {
            var unreadableWindow = _unreadableFilesWindow;
            _unreadableFilesWindow = null;
            try { unreadableWindow.Close(); } catch { }
        }

        ((IResourceLifetimeTeardownHost)this).DisposeMediaAndAudioServices();
        GLPreviewControl?.DisposeViewportCoordinators();

        Icon = null;
        var iconBitmap = _windowIconBitmap;
        _windowIconBitmap = null;
        try { iconBitmap?.Dispose(); } catch { }

        if (graphicsSynchronized || Volatile.Read(ref _gpuShutdownCompleted) != 0)
        {
            ReleaseDeferredGpuScopes();
        }
        else
        {
            AsyncTaskObserver.Observe(
                ReleaseDeferredGpuScopesAfterShutdownAsync(GpuPresentationShutdown),
                "MainWindow.ReleaseDeferredGpuScopes");
        }
    }

    void IResourceLifetimeTeardownHost.CloseConnectionsForTeardown()
    {
        try { ViewModel.WorkspaceTabs.FlushPendingSave(); }
        catch (Exception ex) { Logger.Warning($"Failed to flush workspace tabs during teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}"); }
        try { ViewModel.SessionRecoveryService.FlushPendingCheckpoint(); }
        catch (Exception ex) { Logger.Warning($"Failed to flush session recovery checkpoint during teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}"); }
    }

    async Task IResourceLifetimeTeardownHost.ReleaseFilesForTeardownAsync()
    {
        try
        {
            await ViewModel.SessionRecoveryService.DrainActiveWritesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to drain session recovery writes during teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    void IResourceLifetimeTeardownHost.ReleaseFilesForTeardown()
    {
    }

    void IResourceLifetimeTeardownHost.DisposeProjectContextForTeardown()
    {
        _workspaceTabCoordinator = null;
        _workspaceCoordinator = null;
        _assetNavigationCoordinator = null;
        _assetSearchCoordinator = null;
        _scene3DCoordinator = null;
        _scene3DInteractionCoordinator = null;
        _live2DAndEditCoordinator = null;
        _meshPreviewCoordinator = null;
        _audioVideoPreviewCoordinator = null;
        _previewSurfaceHost = null;
        _previewControlsCoordinator = null;
        Interlocked.Exchange(ref _loadingCoordinator, null)?.Dispose();
    }

    void IResourceLifetimeTeardownHost.CancelAdditionalTeardownWork()
    {
        _workspaceTabCoordinator?.CancelPendingActivation();
        _assetSelectionCoordinator?.CancelAndDisposeSearchDebounce();
        _previewControlsCoordinator?.CancelCandidateSelection();
        (_previewControlsCoordinator as IDisposable)?.Dispose();
        _previewControlsCoordinator = null;
        _audioVideoPreviewCoordinator?.CancelVideoPreviewLoad();
    }
    void IResourceLifetimeTeardownHost.ClearPreviewAndAnimationCaches()
    {
        _animationRigPreviewCache.Clear();
        ClearPreparedCompositePreviewCache();
        treeSearchSession.Invalidate();
        appliedTreeSearchMatches = null;
    }
    void IResourceLifetimeTeardownHost.TeardownWorkspaceAndPreviews()
    {
        _tabSuspensionCoordinator.ClearAllSnapshots();
        TeardownWorkspaceTabs();
        ClearPreview();
        ClearMaterialShaderPreviewSession();
        DisposeLive2DDisplayBitmap();
        Stop2DAnimation();
        DisposePendingPostedBitmaps();
        GpuPresentationShutdown = ShutdownGpuPresentationAsync();
        ReleaseGlPreviewResources();
        TextureGLPreview?.Dispose();
        Interlocked.Exchange(ref _previewSurfaceHost, null)?.Dispose();
        TeardownPreviewPipelineTelemetry();
        _previewLifecycle.Dispose();
        Interlocked.Exchange(ref _meshPreviewCoordinator, null)?.Dispose();
        Interlocked.Exchange(ref _scene3DCoordinator, null)?.Dispose();
        TeardownWorkspaceUx();
        UnwireScene3DAndLive2DPreviewHooks();
        UnwireSceneHierarchyViewModelHandlers();
        UnwireViewModelOptions();
        ViewModel.CommandHandlers.Clear();
        CloseAllDockedEditors(restoreLivePreview: false);
        DisposeAssetGallery();
        DetachAssetListScrollViewer();
        DetachAssetClassesScrollViewer();
        _uiVirtualizationState.Dispose();
        Interlocked.Exchange(ref _assetReferenceCoordinator, null)?.Dispose();
        Interlocked.Exchange(ref _assetNavigationCoordinator, null)?.Dispose();
    }
    void IResourceLifetimeTeardownHost.DetachUiEventHandlersAndTimers()
    {
        PreviewContentHost.SizeChanged -= _previewContentHostSizeChangedHandler;
        PreviewContentHost.PointerWheelChanged -= ImagePreviewBox_PointerWheelChanged;
        ImagePreviewBox.PointerWheelChanged -= ImagePreviewBox_PointerWheelChanged;
        SpecifyUnityVersionTextBox.LostFocus -= _specifyUnityVersionLostFocusHandler;
        RemoveHandler(DragDrop.DragOverEvent, Window_DragOver);
        RemoveHandler(DragDrop.DropEvent, Window_Drop);
        VideoProgressBar.RemoveHandler(global::Avalonia.Controls.Primitives.Thumb.DragStartedEvent, VideoProgressBar_DragStarted);
        VideoProgressBar.RemoveHandler(global::Avalonia.Controls.Primitives.Thumb.DragCompletedEvent, VideoProgressBar_DragCompleted);
        AnimationProgressBar?.RemoveHandler(global::Avalonia.Controls.Primitives.Thumb.DragStartedEvent, AnimationProgressBar_DragStarted);
        AnimationProgressBar?.RemoveHandler(global::Avalonia.Controls.Primitives.Thumb.DragCompletedEvent, AnimationProgressBar_DragCompleted);
        if (_audioProgressHandlersAttached && AudioProgressBar != null)
        {
            AudioProgressBar.RemoveHandler(global::Avalonia.Controls.Primitives.Thumb.DragStartedEvent, AudioProgressBar_DragStarted);
            AudioProgressBar.RemoveHandler(global::Avalonia.Controls.Primitives.Thumb.DragCompletedEvent, AudioProgressBar_DragCompleted);
            _audioProgressHandlersAttached = false;
        }
        FfmpegVideoPlayer.MediaEnded -= FfmpegVideoPlayer_MediaEnded;
        FfmpegVideoPlayer.PositionUpdated -= FfmpegVideoPlayer_PositionUpdated;
        if (TextureGLPreview != null) TextureGLPreview.GpuErrorOccurred -= _textureGlGpuErrorHandler;
        MeshPreview.PropertyChanged -= OnMeshPreviewViewModelPropertyChanged;
        PreviewSession.ShaderPreview.PropertyChanged -= OnMaterialShaderPreviewChanged;
        if (GLPreviewControl != null)
        {
            UnwireScene3DPickingHooks();
            UnwireScene3DShaderGlHooks();
            GLPreviewControl.ReadPreviewGenerationCallback = null;
            GLPreviewControl.IsMeshPreviewSurfaceActiveCallback = null;
            GLPreviewControl.GpuErrorOccurred -= _glGpuErrorHandler;
            GLPreviewControl.AnimationFrameChanged -= _glAnimationFrameChangedHandler;
            GLPreviewControl.AnimationPlaybackStateChanged -= _glAnimationPlaybackStateChangedHandler;
            GLPreviewControl.MaterialShaderCameraChanged -= _glMaterialShaderCameraChangedHandler;
            GLPreviewControl.MeshGeometryLoaded -= OnMeshPreviewGeometryLoaded;
            GLPreviewControl.DisplayOptionsChanged -= OnGlPreviewDisplayOptionsChanged;
            GLPreviewControl.LoadMeshPreviewGeometryCache = null;
            GLPreviewControl.SaveMeshPreviewGeometryCache = null;
            GLPreviewControl.GetNativeMeshSurface = null;
            GLPreviewControl.DetachSceneFlyTimer();
            GLPreviewControl.DetachSceneShaderTimers();
        }
        StopAndDetachLive2DPreviewTimer();
        StopAndDetachParticlePreviewTimer();
        StopAndDetachScene3DAnimationTimer();
        StopAndDetachScene3DShaderTimer();
        if (_2dAnimTimer != null) { _2dAnimTimer.Stop(); _2dAnimTimer.Tick -= On2DAnimTimerTick; _2dAnimTimer = null; }
        if (_audioTimer != null) { _audioTimer.Stop(); _audioTimer.Tick -= AudioTimer_Tick; _audioTimer = null; }
        if (_ffmpegVideoTimer != null) { _ffmpegVideoTimer.Stop(); _ffmpegVideoTimer.Tick -= FfmpegVideoTimer_Tick; _ffmpegVideoTimer = null; }
        if (avatarPreviewSettingsSaveTimer != null) { avatarPreviewSettingsSaveTimer.Stop(); avatarPreviewSettingsSaveTimer.Tick -= AvatarPreviewSettingsSaveTimer_Tick; avatarPreviewSettingsSaveTimer = null; }
        AssetListDataGrid.SelectionChanged -= OnAssetListInspectorSelectionChanged;
        if (_uiVirtualizationState.ProjectSessionPropertyChangedHandler != null)
        {
            ViewModel.ProjectSession.PropertyChanged -= _uiVirtualizationState.ProjectSessionPropertyChangedHandler;
            _uiVirtualizationState.ProjectSessionPropertyChangedHandler = null;
        }
    }
    void IResourceLifetimeTeardownHost.DisposeMediaAndAudioServices()
    {
        _mediaPreview.Dispose();
        if (_audioVideoPreviewCoordinator != null)
        {
            AudioReset(recreateAudioPlayer: false);
            VideoReset(clearTempCache: true);
            _audioPlaybackService?.Dispose();
            _audioPlaybackService = null;
            _pcmWavePreviewPlayer?.Dispose();
            _pcmWavePreviewPlayer = null;
            Interlocked.Exchange(ref _audioVideoPreviewCoordinator, null)?.Dispose();
        }
    }
    void IResourceLifetimeTeardownHost.ClearUiCollectionsAndSessionState()
    {
        ResetPreviewRelationCaches();
        sceneTreeNodes.Clear();
        sceneTreeNodes.TrimExcess();
        treeSearchResults.Clear();
        treeSearchResults.TrimExcess();
        SceneTreeView.ItemsSource = null;
        AssetListDataGrid.ItemsSource = null;
        AssetClassesDataGrid.ItemsSource = null;
        assetContextItem = null;
        assetContextCellText = string.Empty;
        _currentlySelectedUniqueID = null;
        currentScanResult = null;
        _lastLoadedPaths = null;
        _lastDetectedBarriers.Clear();
        _lastEncryptedFileCount = 0;
        _lastReadableAssetFileCount = 0;
        resolvedSourcePathCache.Clear();
        lazySourcePathBySerializedFile.Clear();
        lazySourceFileSearchCache.Clear();
    }
    void IResourceLifetimeTeardownHost.RestoreStaticHooks()
    {
        assetsManager.InstanceLogger = null;
        assetsManager.InstanceProgress = null;
        assetsManager.InstanceShouldYieldForUserInteraction = null;
        assetsManager.InstanceMemoryPressureCallback = null;
        assetsManager.InstanceDisableMemoryPressureCheck = null;
        assetsManager.InstanceCacheDirectory = null;
        if (!ActiveSessionRegistry.HasOtherActiveSessions(_projectSessionScope))
        {
            if (ReferenceEquals(Logger.Default, logger)) Logger.Default = new DummyLogger();
            if (ReferenceEquals(Progress.Default, _progressReporter)) Progress.Default = new Progress<int>();
            if (ReferenceEquals(AssetsManager.ShouldYieldForUserInteraction, _shouldYieldForUserInteractionDelegate)) AssetsManager.ShouldYieldForUserInteraction = null;
            if (ReferenceEquals(AssetsManager.MemoryPressureCallback, _memoryPressureCallback)) AssetsManager.MemoryPressureCallback = null;
        }
    }
    void IResourceLifetimeTeardownHost.ClearAuxiliaryStaticCaches() => Volatile.Write(ref _spriteDependenciesLoadedFor, null);
    void IResourceLifetimeTeardownHost.DisposeAuxiliaryRuntimes()
    {
        logger.Dispose();
        DisposeScriptDecompilerService();
        DisposePluginRuntime();
        _applicationLifecycleCoordinator?.Dispose();
    }
    void IResourceLifetimeTeardownHost.DetachDataContext() => DataContext = null;

    string ITabSuspensionTarget.ActiveTabId => ViewModel.WorkspaceTabs.ActiveTabId;
    bool ITabSuspensionTarget.Is3DAnimPlaying => GLPreviewControl?.IsPlaying == true;
    bool ITabSuspensionTarget.Is2DAnimPlaying => _is2dAnimationPreviewActive && !_2dAnimPaused;
    bool ITabSuspensionTarget.IsScene3DAnimPlaying => _scene3DAnimationPlayback != null && _scene3DAnimationClock.IsPlaying;
    bool ITabSuspensionTarget.IsLive2DPlaying => ViewModel.Live2DPreview.IsActive && ViewModel.Live2DPreview.IsPlaying && (_live2DPreviewTimer?.IsEnabled == true);
    bool ITabSuspensionTarget.IsParticlePlaying => ViewModel.ParticleSystemPreview.IsActive && ViewModel.ParticleSystemPreview.IsPlaying;
    bool ITabSuspensionTarget.IsAudioPlaying => _audioPlaybackService is { HasActiveBackend: true, IsPlaying: true };
    bool ITabSuspensionTarget.IsVideoPlaying => FfmpegVideoPlayer?.IsPlaying == true;
    bool ITabSuspensionTarget.IsShaderPreviewActive => PreviewSession.ShaderPreview.IsActive;

    void ITabSuspensionTarget.CancelPendingPreviewAndLoads()
    {
        if (PreviewSession.IsLoading || IsVideoPreparationInFlight()) _lastPreviewedAssetUniqueId = null;
        CancelPendingPreview();
    }

    void ITabSuspensionTarget.SuspendScene3DShaderAndRendering()
    {
        StopScene3DShaderFrameLoop();
        _sceneRenderingCoordinator?.SuspendForHiddenTab();
        if (SceneGpuPreviewHost != null) SceneGpuPreviewHost.IsVisible = false;
        if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
    }

    void ITabSuspensionTarget.SuspendScene3DStreaming() => _scene3DCoordinator?.SuspendForHiddenTab();

    void ITabSuspensionTarget.SuspendMeshPreview() => GLPreviewControl?.SuspendForHiddenTab();

    void ITabSuspensionTarget.Suspend2DAnimation()
    {
        _2dAnimWasPlayingBeforeTabSwitch = _is2dAnimationPreviewActive && !_2dAnimPaused;
        if (_2dAnimWasPlayingBeforeTabSwitch) _2dAnimClock.Pause();
        _2dAnimTimer?.Stop();
    }

    void ITabSuspensionTarget.SuspendScene3DAnimation()
    {
        _scene3DAnimWasPlayingBeforeTabSwitch = _scene3DAnimationPlayback != null && _scene3DAnimationClock.IsPlaying;
        if (_scene3DAnimWasPlayingBeforeTabSwitch) _scene3DAnimationClock.Pause();
        _scene3DAnimationTimer?.Stop();
    }

    void ITabSuspensionTarget.SuspendLive2D()
    {
        _live2DWasPlayingBeforeTabSwitch = ViewModel.Live2DPreview.IsActive && ViewModel.Live2DPreview.IsPlaying;
        _live2DPreviewTimer?.Stop();
    }

    void ITabSuspensionTarget.SuspendParticleSystem() => SuspendUiAndParticlePreviewForHiddenTab();

    void ITabSuspensionTarget.SuspendAudioAndVideo()
    {
        try
        {
            CancelVideoPreviewLoad();
            if (FfmpegVideoPlayer?.IsPlaying == true)
            {
                ClearVideoAutoPlaySession();
                FfmpegVideoPlayer.Pause();
                if (MediaPlayback.IsVideoActive) MediaPlayback.SetPaused();
            }
            _ffmpegVideoTimer?.Stop();
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to suspend video preview on tab switch: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }

        try
        {
            var audioService = _audioPlaybackService;
            if (audioService != null && audioService.HasActiveBackend && audioService.IsPlaying)
            {
                audioService.Pause();
                if (MediaPlayback.IsAudioActive) MediaPlayback.SetPaused();
            }
            _audioTimer?.Stop();
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to suspend audio preview on tab switch: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    void ITabSuspensionTarget.SuspendMaterialShaderPreview() => PreviewSession.ShaderPreview.SetSuspended(true, cancelInFlight: true);

    void ITabSuspensionTarget.SuspendGalleryThumbnailDecodes() => _assetSelectionCoordinator?.SuspendGalleryDecodes();

    void ITabSuspensionTarget.ResumeMeshPreview(bool resume3DAnimation)
    {
        if (ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading)
        {
            bool loading = ViewModel.Scene3DPreview.IsLoading || _deferScene3DShaderViewStartDuringSceneLoad;
            if (!loading) GLPreviewControl?.ResumeAfterHiddenTab();
            else GLPreviewControl?.ClearHiddenTabSuspensionForIncomingLoad();
            return;
        }

        if (_previewLifecycle.CanResumeCurrentPreviewAsset(_currentlySelectedUniqueID))
        {
            GLPreviewControl?.ResumeAfterHiddenTab(resume3DAnimation);
            if (SceneGpuPreviewHost != null && GLPreviewControl?.NativeMeshPresentationActive == true)
            {
                SceneGpuPreviewHost.IsVisible = true;
            }
            return;
        }

        GLPreviewControl?.ClearHiddenTabSuspensionForIncomingLoad();
    }

    void ITabSuspensionTarget.ResumeScene3DShaderAndRendering()
    {
        if (!ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading || _deferScene3DShaderViewStartDuringSceneLoad)
        {
            return;
        }

        _sceneRenderingCoordinator?.ResumeAfterHiddenTab();
        if (_scene3DShaderWorker != null)
        {
            EnsureScene3DShaderFrameLoopRunning();
            TickScene3DShaderView();
        }
    }

    void ITabSuspensionTarget.ResumeScene3DStreaming() => _scene3DCoordinator?.ResumeAfterHiddenTab();

    void ITabSuspensionTarget.Resume2DAnimation()
    {
        if (_is2dAnimationPreviewActive && !_2dAnimPaused)
        {
            _2dAnimWasPlayingBeforeTabSwitch = false;
            _2dAnimClock.Resume();
            _2dAnimTimer?.Start();
        }
    }

    void ITabSuspensionTarget.ResumeScene3DAnimation()
    {
        if (_scene3DAnimationPlayback != null)
        {
            _scene3DAnimWasPlayingBeforeTabSwitch = false;
            ApplyScene3DAnimationTime(_scene3DAnimationClock.Play(), render: false);
        }
    }

    void ITabSuspensionTarget.ResumeLive2D(bool restartTimer)
    {
        if (!ViewModel.Live2DPreview.IsActive)
        {
            return;
        }

        _live2DWasPlayingBeforeTabSwitch = false;
        _live2DLastTickUtc = DateTime.UtcNow;
        if (restartTimer && ViewModel.Live2DPreview.IsPlaying)
        {
            _live2DPreviewTimer?.Start();
        }
        else
        {
            _live2DPreviewTimer?.Stop();
        }

        RenderLive2DPreviewFrame();
    }

    void ITabSuspensionTarget.ResumeParticleSystem(bool restartLoop)
    {
        if (!IsUiOrParticlePreviewActive)
        {
            return;
        }

        if (ViewModel.UiCanvasPreview.IsActive)
        {
            RenderUiCanvasPreviewFrame();
        }

        if (ViewModel.ParticleSystemPreview.IsActive)
        {
            if (restartLoop)
            {
                ViewModel.ParticleSystemPreview.IsPlaying = true;
                StartParticleAnimationLoop();
            }
            else
            {
                StopParticleAnimationLoop();
            }

            RenderParticlePreviewFrame();
        }
    }

    void ITabSuspensionTarget.ResumeAudio(bool resumePlayback)
    {
        if (resumePlayback && _audioPlaybackService is { HasActiveBackend: true } && MediaPlayback.IsAudioActive)
        {
            if (MediaPlayback.IsPaused)
            {
                ExecuteAudioPause();
            }
            else
            {
                _ = ExecuteAudioPlayAsync();
            }
        }
    }

    void ITabSuspensionTarget.ResumeVideo(bool resumePlayback)
    {
        if (resumePlayback && FfmpegVideoPlayer is { HasMediaLoaded: true } && MediaPlayback.IsVideoActive && !FfmpegVideoPlayer.IsPlaying)
        {
            _ = ExecuteVideoPlayPauseAsync();
        }
    }

    void ITabSuspensionTarget.ResumeMaterialShaderPreview()
    {
        if (PreviewSession.ActiveRightTab == RightPanelTab.Preview)
        {
            PreviewSession.ShaderPreview.SetSuspended(false);
        }
    }

    void ITabSuspensionTarget.RequestCleanSurfaceRedraw()
    {
        if (PreviewSession.ActiveRightTab == RightPanelTab.Preview)
        {
            PreviewSession.ShaderPreview.SetSuspended(false);
        }
        _assetSelectionCoordinator?.ResumeGalleryDecodes();
        TextureGLPreview?.RequestNextFrameRendering();
        GLPreviewControl?.RequestOpenGlFrameIfNeeded();
        if (ViewModel.UiCanvasPreview.IsActive)
        {
            UiCanvasPreviewCanvas?.InvalidateVisual();
        }
        if (ViewModel.ParticleSystemPreview.IsActive)
        {
            ParticlePreviewCanvas?.InvalidateVisual();
        }
    }

    int ITabSuspensionTarget.GetActiveTimerCount()
    {
        var count = 0;
        if (_audioTimer?.IsEnabled == true) count++;
        if (_ffmpegVideoTimer?.IsEnabled == true) count++;
        if (_2dAnimTimer?.IsEnabled == true) count++;
        if (_live2DPreviewTimer?.IsEnabled == true) count++;
        if (_scene3DAnimationTimer?.IsEnabled == true) count++;
        if (_scene3DShaderTimer?.IsEnabled == true) count++;
        if (_particlePreviewTimer?.IsEnabled == true) count++;
        if (GLPreviewControl?.CaptureQuiescenceMetrics().IsAnimTimerRunning == true) count++;
        return count;
    }

    int ITabSuspensionTarget.GetActiveRafLoopCount()
    {
        var count = 0;
        if (_sceneRenderingCoordinator?.State.CaptureQuiescenceMetrics().IsRafActive == true) count++;
        if (_uiAndParticlePreviewCoordinator?.IsParticleAnimationLoopActive == true) count++;
        if (GLPreviewControl?.CaptureQuiescenceMetrics().IsSceneFlyActive == true) count++;
        return count;
    }

    int ITabSuspensionTarget.GetActivePrepWaveCount()
    {
        var count = 0;
        if (_sceneRenderingCoordinator != null)
        {
            var m = _sceneRenderingCoordinator.State.CaptureQuiescenceMetrics();
            if (m.IsPrepRunning) count++;
            if (m.IsEnvironmentLoading) count++;
        }
        if (GLPreviewControl?.CaptureQuiescenceMetrics().IsColliderBuildRunning == true) count++;
        return count;
    }

    int ITabSuspensionTarget.GetActiveStreamCount() =>
        _scene3DCoordinator?.IsStreamingActive == true ? 1 : 0;

    int ITabSuspensionTarget.GetPendingNativeMeshRenderCount() =>
        GLPreviewControl?.CaptureQuiescenceMetrics().IsNativeMeshRenderPending == true ? 1 : 0;

    int ITabSuspensionTarget.GetActiveMediaPlayerCount()
    {
        var count = 0;
        if (_audioPlaybackService is { HasActiveBackend: true, IsPlaying: true }) count++;
        if (FfmpegVideoPlayer?.IsPlaying == true) count++;
        return count;
    }

    int ITabSuspensionTarget.GetActiveBackgroundDecodeCount() =>
        _assetSelectionCoordinator?.ActiveBackgroundDecodeCount ?? 0;
}
