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
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow : Window, IProjectLoadingHost, IResourceLifetimeTeardownHost
{
    private readonly ApplicationCompositionRoot? _compositionRoot;
    private readonly bool _ownsCompositionRoot;
    private readonly ProjectSessionScope? _projectSessionScope;
    private readonly WorkspaceScope? _workspaceScope;
    private readonly RenderDeviceScope? _renderDeviceScope;
    private ApplicationLifecycleCoordinator? _applicationLifecycleCoordinator;
    private ProjectSessionCoordinator? _sessionLifecycleCoordinator;
    private ProjectLoadingCoordinator? _loadingCoordinator;
    private ResourceLifetimeCoordinator? _resourceLifetimeCoordinator;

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
    private const int TexturePreviewThumbnailAlgorithmVersion = 2;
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
    private WeakPreviewNullableListCache<Mesh, Material>? meshToMaterialsCache;
    private WeakPreviewValueCache<Mesh, List<string>>? meshAssociatedRenderersCache;
    private WeakPreviewValueCache<Mesh, HashSet<string>>? meshSourceTypesCache;
    private WeakPreviewObjectCache<Material, Texture2D>? materialMainTextureCache;
    private WeakPreviewObjectCache<Material, Material>? materialPreviewMaterialCache;
    private WeakPreviewTextureSlotsCache? materialTextureSlotsCache;
    private WeakPreviewValueCache<AssetStudio.Object, AssetItem>? objectToAssetItemCache;
    private WeakPreviewObjectCache<AnimationClip, Avatar>? animationClipAvatarCache;
    private WeakPreviewObjectCache<Avatar, Mesh>? avatarMeshCache;
    private WeakPreviewObjectListCache<Avatar, Mesh>? avatarMeshesCache;
    private WeakPreviewObjectCache<Mesh, Avatar>? meshAvatarCache;
    private WeakPreviewObjectListCache<Mesh, SkinnedMeshRenderer>? meshSkinnedRenderersCache;
    private WeakPreviewValueCache<AnimationClip, HashSet<uint>>? animationClipTransformBindingsCache;
    private readonly object previewCacheLock = new object();

    private void ResetPreviewRelationCaches()
    {
        lock (previewCacheLock)
        {
            meshToMaterialsCache = null;
            meshAssociatedRenderersCache = null;
            meshSourceTypesCache = null;
            materialMainTextureCache = null;
            materialPreviewMaterialCache = null;
            materialTextureSlotsCache = null;
            objectToAssetItemCache = null;
            animationClipAvatarCache = null;
            avatarMeshCache = null;
            avatarMeshesCache = null;
            meshAvatarCache = null;
            meshSkinnedRenderersCache = null;
            animationClipTransformBindingsCache = null;
        }
    }

    private readonly SQLiteProjectIndexCache _sqliteCache;
    private ProjectScanResult? currentScanResult;
    private bool isBuildingAssetStructures;
    private bool isBuildingLazyConnections;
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
    internal Task GpuPresentationShutdown { get; private set; } = Task.CompletedTask;
    private bool _waitingForGpuShutdown;
    private bool _scene3DCloseConfirmed;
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

    internal ApplicationCompositionRoot? CompositionRoot => _compositionRoot;
    internal ProjectSessionScope? ActiveProjectSessionScope => _projectSessionScope;
    internal WorkspaceScope? ActiveWorkspaceScope => _workspaceScope;
    internal RenderDeviceScope? ActiveRenderDeviceScope => _renderDeviceScope;

    private ProjectLoadingCoordinator GetLoadingCoordinator() => _loadingCoordinator ??= new ProjectLoadingCoordinator();
    private ResourceLifetimeCoordinator GetResourceLifetimeCoordinator() => _resourceLifetimeCoordinator ??= new ResourceLifetimeCoordinator(_compositionRoot?.UiDispatcher);
    private ProjectSessionCoordinator GetSessionLifecycleCoordinator() => _sessionLifecycleCoordinator ??= new ProjectSessionCoordinator(
        _compositionRoot?.Scope,
        _projectSessionScope,
        _workspaceScope,
        _projectSessionCoordinator ?? new ProjectSessionCoordinatorService(),
        _previewResolutionCoordinator ?? new PreviewResolutionCoordinatorService(),
        _compositionRoot?.UiDispatcher ?? AvaloniaUiDispatcher.Instance);

    internal OperationScope? BeginScopedOperation(
        TaskCenterCategory category,
        string title,
        string? detail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
        => _sessionLifecycleCoordinator?.BeginScopedOperation(category, title, detail, canCancel, externalCancellationToken);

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
        var renderDeviceScope = compositionRoot.CreateRenderDeviceScope("main-window");
        _renderDeviceScope = renderDeviceScope;

        var appLifecycle = new ApplicationLifecycleCoordinator(
            compositionRoot.Scope,
            renderDeviceScope,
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
                compositionRoot.CreateOperationScope(category, title, projectSessionScope, detail, canCancel, ct));
        _loadingCoordinator = new ProjectLoadingCoordinator();
        _resourceLifetimeCoordinator = new ResourceLifetimeCoordinator(compositionRoot.UiDispatcher);

        ViewModel = compositionRoot.CreateMainWindowViewModel(workspaceScope, projectSessionScope);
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
            Icon = new WindowIcon(new Bitmap(iconStream));
        }
        catch { }

        logger = new GUILogger(StatusStripUpdate, compositionRoot.Notifications);
        logger.ShowErrorMessage = ViewModel.Options.ShowErrorMessage;
        Logger.Default = logger;
        exportOptions.CopyFrom(appSettings.ExportOptions);
        _specifyUnityVersionLostFocusHandler = (_, _) => ApplyUnityVersionOption();
        SpecifyUnityVersionTextBox.LostFocus += _specifyUnityVersionLostFocusHandler;
        ApplyUnityVersionOption();
        WireViewModelCommandsAndOptions();
        WireUnreadableFiles();
        EnsureLocalDecryptionLoaded(projectContext?.Project.ProjectRoot);
        EnsurePluginRuntimeInitialized(EnsureExternalMiddlewareRegistry());
        assetsManager.ProjectRoot = appSettings.ProjectRoot;
        _shouldYieldForUserInteractionDelegate = ShouldPauseBackgroundWork;
        AssetsManager.ShouldYieldForUserInteraction = _shouldYieldForUserInteractionDelegate;
        assetsManager.ShouldKeepFileCallback = fileName => Services.Lifecycle.ProjectSessionCoordinator.ShouldKeepFile(
            fileName,
            preloaderLock,
            preloadedUniqueIds,
            () => _currentlySelectedUniqueID,
            _activePreviewDependencyFileNames);
        _progressReporter = new Progress<int>(SetProgressBarValue);
        Progress.Default = _progressReporter;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, Window_DragOver);
        AddHandler(DragDrop.DropEvent, Window_Drop);

        _memoryPressureCallback = (operation, loadPercent, limitPercent) =>
            GetResourceLifetimeCoordinator().HandleMemoryPressureCallback(
                () => IsWindowClosingOrClosed,
                ShowMemoryPressureWarningDialog,
                operation,
                loadPercent,
                limitPercent);
        AssetsManager.MemoryPressureCallback = _memoryPressureCallback;

        VideoProgressBar.AddHandler(global::Avalonia.Controls.Primitives.Thumb.DragStartedEvent, VideoProgressBar_DragStarted);
        VideoProgressBar.AddHandler(global::Avalonia.Controls.Primitives.Thumb.DragCompletedEvent, VideoProgressBar_DragCompleted);
        AnimationProgressBar?.AddHandler(global::Avalonia.Controls.Primitives.Thumb.DragStartedEvent, AnimationProgressBar_DragStarted);
        AnimationProgressBar?.AddHandler(global::Avalonia.Controls.Primitives.Thumb.DragCompletedEvent, AnimationProgressBar_DragCompleted);
        InitializeVideoPlayer();
        FfmpegVideoPlayer.MediaEnded += FfmpegVideoPlayer_MediaEnded;
        FfmpegVideoPlayer.PositionUpdated += FfmpegVideoPlayer_PositionUpdated;
        FfmpegVideoPlayer.IsVisible = true;

        try
        {
            _audioMediaPlayer = CreateAudioMediaPlayer();
            _audioTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _audioTimer.Tick += AudioTimer_Tick;
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Error, $"Failed to initialize FFmpeg audio player: {ex.Message}");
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
        if (GLPreviewControl != null)
        {
            GLPreviewControl.GpuErrorOccurred += _glGpuErrorHandler;
            GLPreviewControl.AnimationFrameChanged += _glAnimationFrameChangedHandler;
            GLPreviewControl.AnimationPlaybackStateChanged += _glAnimationPlaybackStateChangedHandler;
            GLPreviewControl.IsAnimationLooping = MeshPreview.IsLooping;
            GLPreviewControl.AnimationPlaybackSpeed = MeshPreview.PlaybackSpeed;
            GLPreviewControl.MaterialShaderCameraChanged += PreviewSession.ShaderPreview.UpdateCamera;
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
        handlers.PauseIndexing = () => BuildAssetStructures(incremental: true);

        handlers.ClearClassFilter = ExecuteClearClassFilter;
        handlers.CopyAssetCellTextAsync = CopyAssetCellTextCommandHandlerAsync;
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
    private bool PromptConfirmExternalCascade(int enqueuedSoFar, int currentFileExternalsCount) => _applicationLifecycleCoordinator?.PromptConfirmExternalCascade(ViewModel.DialogService, () => IsWindowClosingOrClosed || _isReturningToProjectManager, enqueuedSoFar, currentFileExternalsCount) ?? false;
    private Task LoadFolderCommandHandlerAsync() => GetLoadingCoordinator().LoadFolderAsync(this);
    private Task LoadFolderEagerCommandHandlerAsync() => GetLoadingCoordinator().LoadFolderEagerCommandAsync(this);
    private Task LoadFolderEagerAsync(string folderPath, bool promptForDecryptionKey = true, bool forceProjectAnalysisRefresh = false) => GetLoadingCoordinator().LoadFolderEagerAsync(this, folderPath, promptForDecryptionKey, forceProjectAnalysisRefresh);
    private void CancelProgressiveScan() => GetLoadingCoordinator().CancelProgressiveScan();
    private Task BeginProgressiveLoadAsync(string[] paths, string statusPrefix, bool promptForDecryptionKey = true, bool forceProjectAnalysisRefresh = false) => GetLoadingCoordinator().BeginProgressiveLoadAsync(this, paths, statusPrefix, promptForDecryptionKey, forceProjectAnalysisRefresh);
    private void LoadPathsProgressiveAsync(string[] paths, bool forceProjectAnalysisRefresh = false) => _ = GetLoadingCoordinator().LoadPathsProgressiveAsync(this, paths, forceProjectAnalysisRefresh);
    internal static List<string> ResolveColdIndexFiles(string folderPath, ProjectScanResult? scanResult, Action<string>? mergeSplitAssets = null, Func<string, string[]>? enumerateFiles = null) => ProjectLoadingCoordinator.ResolveColdIndexFiles(folderPath, scanResult, mergeSplitAssets, enumerateFiles);
    private int AppendNewLazyAssetsFromProjectIndex(int? maxHandlesToDrain = null) => GetLoadingCoordinator().AppendNewLazyAssetsFromProjectIndex(this, maxHandlesToDrain);
    private int AppendLazyArenaIndices(ReadOnlySpan<int> pendingIndices) => GetLoadingCoordinator().AppendLazyArenaIndices(this, pendingIndices);
    private static void UpdateLazyAssetItemHandle(AssetItem assetItem, AssetHandle handle) => ProjectLoadingCoordinator.UpdateLazyAssetItemHandle(assetItem, handle);
    private async void BuildAssetStructures(bool incremental = false) => await BuildAssetStructuresAsync(incremental);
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

        await GetLoadingCoordinator().LoadDroppedPathsAsync(this, paths);
    }

    private Task ReturnToProjectManagerCommandHandlerAsync()
        => _applicationLifecycleCoordinator?.ExecuteReturnToProjectManagerAsync(
            () => IsWindowClosingOrClosed,
            ConfirmLeaveScene3DSessionAsync,
            () => GetResourceLifetimeCoordinator().StopActiveBackgroundWorkForNavigationAsync(this),
            () => projectContext?.Project.Id ?? ViewModel.ProjectSession.SelectedProjectRecord?.Id,
            NavigateHostToProjectManager) ?? Task.CompletedTask;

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

        GetResourceLifetimeCoordinator().ExecuteUnifiedTeardown(this);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _applicationLifecycleCoordinator?.ScheduleStartupUpdateCheck();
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
        if (!_scene3DCloseConfirmed && _scene3DSessionEdits.HasPendingEdits && IsVisible)
        {
            e.Cancel = true;
            base.OnClosing(e);
            _ = ConfirmScene3DSessionBeforeClosingAsync();
            return;
        }

        TeardownProjectSession();
        if (!GpuPresentationShutdown.IsCompleted)
        {
            // Keep the dispatcher alive for the compositor's in-flight update.
            // Blocking here would prevent the producer from learning which
            // binary semaphore the compositor consumed.
            e.Cancel = true;
            if (!_waitingForGpuShutdown)
            {
                _waitingForGpuShutdown = true;
                _ = CloseAfterGpuPresentationAsync();
            }
        }
        base.OnClosing(e);
    }

    private async Task CloseAfterGpuPresentationAsync()
    {
        await GpuPresentationShutdown.ConfigureAwait(true);
        Dispatcher.UIThread.Post(Close);
    }

    private async Task ShutdownGpuPresentationAsync()
    {
        try
        {
            await Task.WhenAll(CloseSceneGpuPresentationAsync(),
                GLPreviewControl?.DisposeNativeMeshRendererAsync() ?? Task.CompletedTask).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Logger.Warning($"GPU presentation shutdown failed: {ex.Message}");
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
    object IProjectLoadingHost.PreviewCacheLock => previewCacheLock;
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
    void IProjectLoadingHost.ClearObjectToAssetItemCache() { lock (previewCacheLock) { objectToAssetItemCache = null; } }
    void IProjectLoadingHost.ClearPreviewSessionCachesAfterCacheClear()
    {
        lock (previewCacheLock)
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
    {
        lock (preloaderLock)
        {
            preloaderCts?.Cancel();
            preloaderCts?.Dispose();
            preloaderCts = null;
            preloadedUniqueIds.Clear();
        }
    }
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
    RenderDeviceScope? IResourceLifetimeTeardownHost.RenderDeviceScope => _renderDeviceScope;
    ApplicationCompositionRoot? IResourceLifetimeTeardownHost.OwnedCompositionRoot => _ownsCompositionRoot ? _compositionRoot : null;
    void IResourceLifetimeTeardownHost.CancelAdditionalTeardownWork()
    {
        listSearchDebounce?.Cancel();
        listSearchDebounce?.Dispose();
        listSearchDebounce = null;
        previewCandidateSelectionCts?.Cancel();
        previewCandidateSelectionCts?.Dispose();
        previewCandidateSelectionCts = null;
        _videoPreviewLoadCts?.Cancel();
        _videoPreviewLoadCts?.Dispose();
        _videoPreviewLoadCts = null;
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
        TeardownWorkspaceTabs();
        ClearPreview();
        GpuPresentationShutdown = ShutdownGpuPresentationAsync();
        ReleaseGlPreviewResources();
        TeardownWorkspaceUx();
        UnwireViewModelOptions();
        ViewModel.CommandHandlers.Clear();
        CloseAllDockedEditors(restoreLivePreview: false);
        DisposeAssetGallery();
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
            GLPreviewControl.GpuErrorOccurred -= _glGpuErrorHandler;
            GLPreviewControl.AnimationFrameChanged -= _glAnimationFrameChangedHandler;
            GLPreviewControl.AnimationPlaybackStateChanged -= _glAnimationPlaybackStateChangedHandler;
            GLPreviewControl.MaterialShaderCameraChanged -= PreviewSession.ShaderPreview.UpdateCamera;
            GLPreviewControl.MeshGeometryLoaded -= OnMeshPreviewGeometryLoaded;
            GLPreviewControl.DisplayOptionsChanged -= OnGlPreviewDisplayOptionsChanged;
            GLPreviewControl.LoadMeshPreviewGeometryCache = null;
            GLPreviewControl.SaveMeshPreviewGeometryCache = null;
            GLPreviewControl.GetNativeMeshSurface = null;
        }
        if (_audioTimer != null) { _audioTimer.Stop(); _audioTimer.Tick -= AudioTimer_Tick; _audioTimer = null; }
        if (_ffmpegVideoTimer != null) { _ffmpegVideoTimer.Stop(); _ffmpegVideoTimer.Tick -= FfmpegVideoTimer_Tick; _ffmpegVideoTimer = null; }
        if (avatarPreviewSettingsSaveTimer != null) { avatarPreviewSettingsSaveTimer.Stop(); avatarPreviewSettingsSaveTimer.Tick -= AvatarPreviewSettingsSaveTimer_Tick; avatarPreviewSettingsSaveTimer = null; }
        AssetListDataGrid.SelectionChanged -= OnAssetListInspectorSelectionChanged;
    }
    void IResourceLifetimeTeardownHost.DisposeMediaAndAudioServices()
    {
        _mediaPreview.Dispose();
        AudioReset(recreateAudioPlayer: false);
        VideoReset(clearTempCache: true);
        _audioPlaybackService?.Dispose();
        _audioPlaybackService = null;
        _pcmWavePreviewPlayer?.Dispose();
        _pcmWavePreviewPlayer = null;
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
        if (ReferenceEquals(Logger.Default, logger)) Logger.Default = new DummyLogger();
        if (ReferenceEquals(Progress.Default, _progressReporter)) Progress.Default = new Progress<int>();
        if (ReferenceEquals(AssetsManager.ShouldYieldForUserInteraction, _shouldYieldForUserInteractionDelegate)) AssetsManager.ShouldYieldForUserInteraction = null;
        if (ReferenceEquals(AssetsManager.MemoryPressureCallback, _memoryPressureCallback)) AssetsManager.MemoryPressureCallback = null;
    }
    void IResourceLifetimeTeardownHost.ClearAuxiliaryStaticCaches() => Volatile.Write(ref _spriteDependenciesLoadedFor, null);
    void IResourceLifetimeTeardownHost.DisposeAuxiliaryRuntimes()
    {
        DisposeScriptDecompilerService();
        DisposePluginRuntime();
        _applicationLifecycleCoordinator?.Dispose();
    }
    void IResourceLifetimeTeardownHost.DetachDataContext() => DataContext = null;
}
