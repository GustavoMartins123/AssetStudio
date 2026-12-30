using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Scripting;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class MainWindowCommandHandlers
    {
        public Func<Task>? LoadFileAsync { get; set; }
        public Func<Task>? LoadFolderAsync { get; set; }
        public Func<Task>? LoadFolderEagerAsync { get; set; }
        public Func<Task>? ExtractFileAsync { get; set; }
        public Func<Task>? ExtractBundleAsync { get; set; }
        public Func<Task>? ExtractFolderAsync { get; set; }
        public Func<Task>? OpenProjectManagerAsync { get; set; }

        public Func<Task>? SetProjectRootAsync { get; set; }
        public Func<Task>? OpenDecryptionSettingsAsync { get; set; }
        public Func<Task>? ShowExportOptionsAsync { get; set; }
        public Func<Task>? ClearProjectCacheAsync { get; set; }
        public Func<Task>? CheckForUpdatesAsync { get; set; }
        public Func<Task>? ShowAboutDialogAsync { get; set; }

        public Func<Task>? ExportAllObjectsSplitAsync { get; set; }
        public Func<Task>? ExportSelectedObjectsSplitAsync { get; set; }
        public Func<Task>? ExportSelectedObjectsSplitWithAnimationClipAsync { get; set; }
        public Func<Task>? ExportSelectedObjectsMergeAsync { get; set; }
        public Func<Task>? ExportSelectedObjectsMergeWithAnimationClipAsync { get; set; }
        public Func<Task>? ExportSceneGlbAsync { get; set; }
        public Func<Task>? ExportSelectedSubtreeGlbAsync { get; set; }
        public Func<Task>? ExportSceneToUnityProjectAsync { get; set; }
        public Func<Task>? ExportSceneToUnityPackageAsync { get; set; }
        public Func<Task>? ExportObjectAsync { get; set; }
        public Func<Task>? ExportSelectedPrefabToUnityProjectAsync { get; set; }
        public Func<Task>? ExportSelectedPrefabToUnityPackageAsync { get; set; }

        public Func<Task>? OpenBuildDiffDialogAsync { get; set; }
        public Func<Task>? OpenGlobalSearchDialogAsync { get; set; }
        public Func<Task>? QuerySelectedAssetGraphUsageAsync { get; set; }
        public Func<Task>? OpenAnimatorGraphDialogAsync { get; set; }
        public Func<Task>? ExportSelectedAnimationClipMetadataAsync { get; set; }
        public Func<Task>? ExportCurrentTextureMipChainAsync { get; set; }
        public Func<Task>? ExportCurrentTextureHdrExrAsync { get; set; }
        public Func<Task>? ExportCurrentTextureHdrTiffAsync { get; set; }
        public Func<Task>? ExportSelectedSpriteAtlasMetadataAsync { get; set; }
        public Func<Task>? ExportLive2DModelsAsync { get; set; }
        public Func<Task>? OpenFullScene3DPreviewAsync { get; set; }
        public Func<Task>? OpenLive2DInteractivePreviewAsync { get; set; }
        public Func<Task>? EditSelectedTextAssetCopyAsync { get; set; }
        public Func<Task>? EditSelectedTexture2DCopyAsync { get; set; }
        public Func<Task>? EditSelectedMonoBehaviourCopyAsync { get; set; }
        public Func<Task>? EditSelectedMeshCopyAsync { get; set; }
        public Func<Task>? EditSelectedMaterialCopyAsync { get; set; }
        public Func<Task>? EditSelectedAudioClipCopyAsync { get; set; }
        public Func<Task>? EditSelectedAnimationClipCopyAsync { get; set; }
        public Func<Task>? LoadExternalTypeTreeSchemaAsync { get; set; }
        public Func<Task>? CreateModPatchPackageAsync { get; set; }
        public Func<Task>? ApplyModPatchPackageAsync { get; set; }
        public Func<Task>? RestoreModPatchPackageAsync { get; set; }
        public Func<Task>? OpenModdingHubAsync { get; set; }
        public Func<Task>? OpenExternalMiddlewareAsync { get; set; }
        public Func<Task>? OpenPluginManagerAsync { get; set; }
        public Func<Task>? RunPluginAnalyzerOnSelectedAssetAsync { get; set; }
        public Func<Task>? OpenCommandPaletteAsync { get; set; }
        public Action? ToggleSelectedAssetBookmark { get; set; }
        public Action? SaveCurrentAssetFilter { get; set; }
        public Action? OpenSelectedAssetInNewTab { get; set; }
        public Action? OpenNewWorkspaceTab { get; set; }
        public Action? DuplicateActiveWorkspaceTab { get; set; }
        public Func<Task>? OpenStructuredInspectorAsync { get; set; }
        public Func<Task>? OpenStructuredEditWorkbenchAsync { get; set; }
        public Func<Task>? ExportSanitizedDiagnosticReportAsync { get; set; }
        public Func<Task>? OpenPerformanceDiagnosticsAsync { get; set; }

        public Func<Task>? ExportAllAssetsAsync { get; set; }
        public Func<Task>? ExportSelectedAssetsAsync { get; set; }
        public Func<Task>? ExportFilteredAssetsAsync { get; set; }
        public Func<Task>? ExportModelGroupFbxAsync { get; set; }
        public Func<Task>? ExportAnimatorWithSelectedAnimationClipAsync { get; set; }
        public Func<Task>? ExportAllAssetsRawAsync { get; set; }
        public Func<Task>? ExportSelectedAssetsRawAsync { get; set; }
        public Func<Task>? ExportFilteredAssetsRawAsync { get; set; }
        public Func<Task>? ExportAllAssetsDumpAsync { get; set; }
        public Func<Task>? ExportSelectedAssetsDumpAsync { get; set; }
        public Func<Task>? ExportFilteredAssetsDumpAsync { get; set; }
        public Func<Task>? ExportAllAssetsXmlAsync { get; set; }
        public Func<Task>? ExportSelectedAssetsXmlAsync { get; set; }
        public Func<Task>? ExportFilteredAssetsXmlAsync { get; set; }
        public Func<Task>? ExportErrorLogAsync { get; set; }

        public Action? FilterTypeAll { get; set; }
        public Action<ClassIDType>? ToggleFilterType { get; set; }
        public Func<Task>? ExportClassStructuresAsync { get; set; }

        public Action? PauseIndexing { get; set; }
        public Action? ResumeIndexing { get; set; }
        public Action? StopIndexing { get; set; }

        public Action? ClearClassFilter { get; set; }
        public Func<Task>? CopyAssetCellTextAsync { get; set; }
        public Func<Task>? CopyAssetPathAsync { get; set; }
        public Action? GoToSceneHierarchy { get; set; }
        public Func<Task>? ShowOriginalFileAsync { get; set; }
        public Action? ShowClassInstances { get; set; }

        public Action<TextAssetDisplayMode>? SetTextAssetDisplayMode { get; set; }
        public Action? ToggleAnimationPlayPause { get; set; }
        public Action? StopAnimation { get; set; }
        public Action? RestartAnimation { get; set; }
        public Action? StepPreviousAnimationFrame { get; set; }
        public Action? StepNextAnimationFrame { get; set; }
        public Action? ResetBlendShapes { get; set; }
        public Action? ResetMeshView { get; set; }
        public Action? RotateMeshLeft { get; set; }
        public Action? RotateMeshRight { get; set; }
        public Action? RotateMeshUp { get; set; }
        public Action? RotateMeshDown { get; set; }
        public Action? ResetMeshMaterialColor { get; set; }
        public Func<Task>? ExportPreviewModelAsync { get; set; }
        public Func<Task>? BatchExportPreviewAnimationsAsync { get; set; }
        public Func<AssetReferenceItem?, Task>? NavigateToReferencedAssetAsync { get; set; }
        public Func<Task>? ExportLinkedAssetsAsync { get; set; }
        public Func<Task>? CopyMonoBehaviourJsonAsync { get; set; }
        public Func<AssetReferenceItem?, Task>? NavigateToPPtrAsync { get; set; }
        public Func<AssetReferenceItem?, Task>? NavigateToInspectorTargetAsync { get; set; }
        public Func<Task>? NavigateBackAsync { get; set; }
        public Func<Task>? NavigateForwardAsync { get; set; }

        public Func<Task>? ViewSelectedScriptAsync { get; set; }
        public Func<Task>? CopyScriptCodeAsync { get; set; }
        public Func<Task>? SaveScriptCodeAsync { get; set; }
        public Func<Task>? ExportGhidraScriptAsync { get; set; }
        public Func<Task>? SelectScriptsFolderAsync { get; set; }
        public Func<Task>? ExportCSharpProjectAsync { get; set; }
        public Func<Task>? AuditIl2CppMetadataAsync { get; set; }
        public Func<AssemblyTypeEntry?, Task>? SelectAssemblyExplorerTypeAsync { get; set; }
        public Func<ScriptUsageItem?, Task>? NavigateToScriptUsageAsync { get; set; }

        public Func<Task>? VideoPlayPauseAsync { get; set; }
        public Func<Task>? VideoStopAsync { get; set; }
        public Func<Task>? VideoExportAsync { get; set; }
        public Func<Task>? AudioPlayPauseAsync { get; set; }
        public Func<Task>? AudioPlayAsync { get; set; }
        public Action? AudioPause { get; set; }
        public Action? AudioStop { get; set; }

        public Action<int>? WireframeModeChanged { get; set; }
        public Action<int>? ShadeModeChanged { get; set; }
        public Action<int>? NormalModeChanged { get; set; }
        public Action<bool>? ShowSkeletonChanged { get; set; }
        public Action<PreviewChannelMask>? TextureChannelToggled { get; set; }

        public void Clear()
        {
            LoadFileAsync = null;
            LoadFolderAsync = null;
            LoadFolderEagerAsync = null;
            ExtractFileAsync = null;
            ExtractBundleAsync = null;
            ExtractFolderAsync = null;
            OpenProjectManagerAsync = null;

            SetProjectRootAsync = null;
            OpenDecryptionSettingsAsync = null;
            ShowExportOptionsAsync = null;
            ClearProjectCacheAsync = null;
            CheckForUpdatesAsync = null;
            ShowAboutDialogAsync = null;

            ExportAllObjectsSplitAsync = null;
            ExportSelectedObjectsSplitAsync = null;
            ExportSelectedObjectsSplitWithAnimationClipAsync = null;
            ExportSelectedObjectsMergeAsync = null;
            ExportSelectedObjectsMergeWithAnimationClipAsync = null;
            ExportSceneGlbAsync = null;
            ExportSelectedSubtreeGlbAsync = null;
            ExportSceneToUnityProjectAsync = null;
            ExportSceneToUnityPackageAsync = null;
            ExportObjectAsync = null;
            ExportSelectedPrefabToUnityProjectAsync = null;
            ExportSelectedPrefabToUnityPackageAsync = null;

            OpenBuildDiffDialogAsync = null;
            OpenGlobalSearchDialogAsync = null;
            QuerySelectedAssetGraphUsageAsync = null;
            OpenAnimatorGraphDialogAsync = null;
            ExportSelectedAnimationClipMetadataAsync = null;
            ExportCurrentTextureMipChainAsync = null;
            ExportCurrentTextureHdrExrAsync = null;
            ExportCurrentTextureHdrTiffAsync = null;
            ExportSelectedSpriteAtlasMetadataAsync = null;
            ExportLive2DModelsAsync = null;
            OpenFullScene3DPreviewAsync = null;
            OpenLive2DInteractivePreviewAsync = null;
            EditSelectedTextAssetCopyAsync = null;
            EditSelectedTexture2DCopyAsync = null;
            EditSelectedMonoBehaviourCopyAsync = null;
            EditSelectedMeshCopyAsync = null;
            EditSelectedMaterialCopyAsync = null;
            EditSelectedAudioClipCopyAsync = null;
            EditSelectedAnimationClipCopyAsync = null;
            LoadExternalTypeTreeSchemaAsync = null;
            CreateModPatchPackageAsync = null;
            ApplyModPatchPackageAsync = null;
            RestoreModPatchPackageAsync = null;
            OpenModdingHubAsync = null;
            OpenExternalMiddlewareAsync = null;
            OpenPluginManagerAsync = null;
            RunPluginAnalyzerOnSelectedAssetAsync = null;
            OpenCommandPaletteAsync = null;
            ToggleSelectedAssetBookmark = null;
            SaveCurrentAssetFilter = null;
            OpenSelectedAssetInNewTab = null;
            OpenNewWorkspaceTab = null;
            DuplicateActiveWorkspaceTab = null;
            OpenStructuredInspectorAsync = null;
            OpenStructuredEditWorkbenchAsync = null;
            ExportSanitizedDiagnosticReportAsync = null;
            OpenPerformanceDiagnosticsAsync = null;

            ExportAllAssetsAsync = null;
            ExportSelectedAssetsAsync = null;
            ExportFilteredAssetsAsync = null;
            ExportModelGroupFbxAsync = null;
            ExportAnimatorWithSelectedAnimationClipAsync = null;
            ExportAllAssetsRawAsync = null;
            ExportSelectedAssetsRawAsync = null;
            ExportFilteredAssetsRawAsync = null;
            ExportAllAssetsDumpAsync = null;
            ExportSelectedAssetsDumpAsync = null;
            ExportFilteredAssetsDumpAsync = null;
            ExportAllAssetsXmlAsync = null;
            ExportSelectedAssetsXmlAsync = null;
            ExportFilteredAssetsXmlAsync = null;
            ExportErrorLogAsync = null;

            FilterTypeAll = null;
            ToggleFilterType = null;
            ExportClassStructuresAsync = null;

            PauseIndexing = null;
            ResumeIndexing = null;
            StopIndexing = null;

            ClearClassFilter = null;
            CopyAssetCellTextAsync = null;
            CopyAssetPathAsync = null;
            GoToSceneHierarchy = null;
            ShowOriginalFileAsync = null;
            ShowClassInstances = null;

            SetTextAssetDisplayMode = null;
            ToggleAnimationPlayPause = null;
            StopAnimation = null;
            RestartAnimation = null;
            StepPreviousAnimationFrame = null;
            StepNextAnimationFrame = null;
            ResetBlendShapes = null;
            ResetMeshView = null;
            RotateMeshLeft = null;
            RotateMeshRight = null;
            RotateMeshUp = null;
            RotateMeshDown = null;
            ResetMeshMaterialColor = null;
            ExportPreviewModelAsync = null;
            BatchExportPreviewAnimationsAsync = null;
            ExportLinkedAssetsAsync = null;
            NavigateToReferencedAssetAsync = null;
            CopyMonoBehaviourJsonAsync = null;
            NavigateToPPtrAsync = null;
            NavigateToInspectorTargetAsync = null;
            NavigateBackAsync = null;
            NavigateForwardAsync = null;

            ViewSelectedScriptAsync = null;
            CopyScriptCodeAsync = null;
            SaveScriptCodeAsync = null;
            ExportGhidraScriptAsync = null;
            SelectScriptsFolderAsync = null;
            ExportCSharpProjectAsync = null;
            AuditIl2CppMetadataAsync = null;
            SelectAssemblyExplorerTypeAsync = null;
            NavigateToScriptUsageAsync = null;

            VideoPlayPauseAsync = null;
            VideoStopAsync = null;
            VideoExportAsync = null;
            AudioPlayPauseAsync = null;
            AudioPlayAsync = null;
            AudioPause = null;
            AudioStop = null;

            WireframeModeChanged = null;
            ShadeModeChanged = null;
            NormalModeChanged = null;
            ShowSkeletonChanged = null;
            TextureChannelToggled = null;
        }
    }

    public class MainWindowViewModel : ViewModelBase, IDisposable
    {
        private readonly AssetLoadingService _loadingService;
        private readonly IDialogService _dialogService;
        private readonly bool _ownsLoadingService;
        private readonly bool _ownsAssetList;
        private readonly bool _ownsSceneHierarchy;
        private readonly bool _ownsUpdateState;
        private readonly bool _ownsTaskCenterService;
        private TaskCenterTaskHandle? _activeIndexingTaskHandle;
        private readonly object _exportTaskHandlesLock = new();
        private readonly Dictionary<long, TaskCenterTaskHandle> _exportTaskHandlesByGeneration = new();
        private string? _lastIndexingTaskId;
        private string? _lastExportTaskId;
        private bool _isApplyingWorkspaceLayout;
        private bool _isSyncingWorkspaceTab;
        private bool _isSyncingCulture;
        private bool _disposed;
        private string _statusText = "Ready";
        private double _loadingProgress;
        private bool _isIndexingActive;
        private bool _isPauseEnabled;
        private bool _isResumeEnabled;
        private bool _isStopEnabled;
        private bool _isReturningToProjectManager;

        public MainWindowViewModel(Action<Action>? dispatchToUi)
            : this(loadingService: null, dispatchToUi: dispatchToUi)
        {
        }

        public MainWindowViewModel(
            AssetLoadingService? loadingService = null,
            AssetListViewModel? assetList = null,
            IndexingProgressViewModel? indexingProgress = null,
            PreviewSessionViewModel? previewSession = null,
            MeshPreviewViewModel? meshPreview = null,
            ExportViewModel? export = null,
            SceneHierarchyViewModel? sceneHierarchy = null,
            ProjectSessionViewModel? projectSession = null,
            MediaPlaybackViewModel? mediaPlayback = null,
            WindowOptionsViewModel? options = null,
            IDialogService? dialogService = null,
            Action<Action>? dispatchToUi = null,
            AppUpdateViewModel? updateState = null,
            UnexpectedErrorViewModel? unexpectedErrors = null,
            LocalizationService? localizationService = null,
            WorkspaceProductivityStore? productivityStore = null,
            TaskCenterService? taskCenterService = null,
            SessionRecoveryService? sessionRecoveryService = null,
            KeyboardShortcutRegistry? keyboardShortcuts = null,
            WorkspaceTabsViewModel? workspaceTabs = null)
            : this(
                loadingService: loadingService,
                assetList: assetList,
                indexingProgress: indexingProgress,
                previewSession: previewSession,
                meshPreview: meshPreview,
                export: export,
                sceneHierarchy: sceneHierarchy,
                projectSession: projectSession,
                mediaPlayback: mediaPlayback,
                options: options,
                dialogService: dialogService,
                dispatchToUi: dispatchToUi,
                updateState: updateState,
                unexpectedErrors: unexpectedErrors,
                localizationService: localizationService,
                productivityStore: productivityStore,
                taskCenterService: taskCenterService,
                sessionRecoveryService: sessionRecoveryService,
                keyboardShortcuts: keyboardShortcuts,
                workspaceTabs: workspaceTabs,
                workspaceLayout: null,
                sessionRecovery: null,
                editHistory: null,
                scene3DPreview: null,
                live2DPreview: null,
                uiCanvasPreview: null,
                particleSystemPreview: null,
                unreadableFiles: null)
        {
        }

        internal MainWindowViewModel(
            AssetLoadingService? loadingService,
            AssetListViewModel? assetList,
            IndexingProgressViewModel? indexingProgress,
            PreviewSessionViewModel? previewSession,
            MeshPreviewViewModel? meshPreview,
            ExportViewModel? export,
            SceneHierarchyViewModel? sceneHierarchy,
            ProjectSessionViewModel? projectSession,
            MediaPlaybackViewModel? mediaPlayback,
            WindowOptionsViewModel? options,
            IDialogService? dialogService,
            Action<Action>? dispatchToUi,
            AppUpdateViewModel? updateState,
            UnexpectedErrorViewModel? unexpectedErrors,
            LocalizationService? localizationService,
            WorkspaceProductivityStore? productivityStore,
            TaskCenterService? taskCenterService,
            SessionRecoveryService? sessionRecoveryService,
            KeyboardShortcutRegistry? keyboardShortcuts,
            WorkspaceTabsViewModel? workspaceTabs,
            WorkspaceLayoutViewModel? workspaceLayout,
            SessionRecoveryViewModel? sessionRecovery,
            EditHistoryViewModel? editHistory,
            Scene3DPreviewViewModel? scene3DPreview,
            Live2DPreviewViewModel? live2DPreview,
            UiCanvasPreviewViewModel? uiCanvasPreview,
            ParticleSystemPreviewViewModel? particleSystemPreview,
            UnreadableFilesViewModel? unreadableFiles)
        {
            var effectiveDispatch = dispatchToUi ?? (static action => action());
            _ownsLoadingService = loadingService == null;
            _ownsAssetList = assetList == null;
            _ownsSceneHierarchy = sceneHierarchy == null;
            _loadingService = loadingService ?? new AssetLoadingService();
            _dialogService = dialogService ?? MainWindowPresentationFormatters.HeadlessNoOpDialogService.Instance;
            _ownsUpdateState = updateState == null;
            _ownsTaskCenterService = taskCenterService == null;

            AssetList = assetList ?? new AssetListViewModel(effectiveDispatch);
            IndexingProgress = indexingProgress ?? new IndexingProgressViewModel();
            PreviewSession = previewSession ?? new PreviewSessionViewModel(effectiveDispatch);
            MeshPreview = meshPreview ?? new MeshPreviewViewModel(effectiveDispatch);
            Scene3DPreview = scene3DPreview ?? new Scene3DPreviewViewModel();
            EditHistory = editHistory ?? new EditHistoryViewModel();
            Live2DPreview = live2DPreview ?? new Live2DPreviewViewModel();
            UiCanvasPreview = uiCanvasPreview ?? new UiCanvasPreviewViewModel();
            ParticleSystemPreview = particleSystemPreview ?? new ParticleSystemPreviewViewModel();
            Export = export ?? new ExportViewModel(effectiveDispatch);
            SceneHierarchy = sceneHierarchy ?? new SceneHierarchyViewModel(effectiveDispatch);
            ProjectSession = projectSession ?? new ProjectSessionViewModel(effectiveDispatch);
            Scene3DPreview.ActiveSourceChanged += ProjectSession.SetActiveSceneSource;
            MediaPlayback = mediaPlayback ?? new MediaPlaybackViewModel(effectiveDispatch);
            Options = options ?? new WindowOptionsViewModel();
            UpdateState = updateState ?? new AppUpdateViewModel();
            UnexpectedErrors = unexpectedErrors ?? new UnexpectedErrorViewModel(UnexpectedErrorEnvironment.Current(), Array.Empty<string>());
            UnreadableFiles = unreadableFiles ?? new UnreadableFilesViewModel();
            CommandHandlers = new MainWindowCommandHandlers();

            var effectiveProductivityStore = productivityStore ?? workspaceLayout?.Store ?? new WorkspaceProductivityStore();
            LocalizationService = localizationService ?? new LocalizationService(Options.PreferredCulture);
            Graphics = new GraphicsSettingsViewModel(LocalizationService);
            PreviewSession.ShaderInspection.Configure(_dialogService, LocalizationService);
            Scene3DPreview.AttachEffectsLocalization(LocalizationService);
            KeyboardShortcuts = keyboardShortcuts ?? new KeyboardShortcutRegistry();
            Localization = new LocalizationViewModel(LocalizationService, KeyboardShortcuts);
            WorkspaceLayout = workspaceLayout ?? new WorkspaceLayoutViewModel(effectiveProductivityStore, LocalizationService);
            WorkspaceTabs = workspaceTabs ?? new WorkspaceTabsViewModel(effectiveProductivityStore, LocalizationService);
            TaskCenterService = taskCenterService ?? new TaskCenterService();
            TaskCenter = new TaskCenterViewModel(TaskCenterService, LocalizationService, effectiveDispatch);
            TaskCenter.CopyToClipboardAsync = text => _dialogService.CopyTextToClipboardAsync(text);
            SessionRecoveryService = sessionRecoveryService ?? sessionRecovery?.Service ?? new SessionRecoveryService();
            SessionRecovery = sessionRecovery ?? new SessionRecoveryViewModel(SessionRecoveryService, LocalizationService);

            PreviewSession.IsPreviewEnabled = Options.EnablePreview;
            PreviewSession.IsDisplayInfoEnabled = Options.DisplayInfo;

            IndexingProgress.PropertyChanged += OnIndexingProgressPropertyChanged;
            IndexingProgress.SnapshotApplied += OnIndexingProgressSnapshotApplied;
            PreviewSession.PropertyChanged += OnPreviewSessionPropertyChanged;
            MeshPreview.PropertyChanged += OnMeshPreviewPropertyChanged;
            Export.PropertyChanged += OnExportPropertyChanged;
            Export.SnapshotApplied += OnExportSnapshotApplied;
            Options.EnablePreviewChanged += OnOptionsEnablePreviewChanged;
            Options.DisplayInfoChanged += OnOptionsDisplayInfoChanged;
            Options.SpecifyUnityVersionChanged += OnOptionsSpecifyUnityVersionChanged;
            Options.PreferredCultureChanged += OnOptionsPreferredCultureChanged;
            Localization.CulturePreferenceChanged += OnLocalizationCulturePreferenceChanged;
            WorkspaceLayout.LayoutApplied += OnWorkspaceLayoutApplied;
            WorkspaceTabs.BeforeActiveTabDeactivating += OnBeforeWorkspaceTabDeactivating;
            WorkspaceTabs.ActiveTabChanged += OnWorkspaceTabsActiveTabChanged;
            WorkspaceTabs.PropertyChanged += OnWorkspaceTabsPropertyChanged;
            TaskCenter.PanelOpenChanged += OnTaskCenterPanelOpenChanged;

            LoadFileCommand = new AsyncRelayCommand(ExecuteLoadFileAsync, onException: HandleCommandException);
            LoadFolderCommand = new AsyncRelayCommand(ExecuteLoadFolderAsync, onException: HandleCommandException);
            LoadFolderEagerCommand = new AsyncRelayCommand(ExecuteLoadFolderEagerAsync, onException: HandleCommandException);
            ExtractFileCommand = new AsyncRelayCommand(ExecuteExtractFileAsync, onException: HandleCommandException);
            ExtractBundleCommand = new AsyncRelayCommand(
                () => (CommandHandlers.ExtractBundleAsync ?? throw new InvalidOperationException("Export handler is unavailable."))(),
                canExecute: () => !_disposed, onException: HandleCommandException);
            ExtractFolderCommand = new AsyncRelayCommand(ExecuteExtractFolderAsync, onException: HandleCommandException);
            OpenProjectManagerCommand = new AsyncRelayCommand(
                ExecuteOpenProjectManagerAsync,
                canExecute: () => CanOpenProjectManager,
                onException: HandleCommandException);

            SetProjectRootCommand = new AsyncRelayCommand(ExecuteSetProjectRootAsync, onException: HandleCommandException);
            OpenDecryptionSettingsCommand = new AsyncRelayCommand(ExecuteOpenDecryptionSettingsAsync, onException: HandleCommandException);
            ShowExportOptionsCommand = new AsyncRelayCommand(ExecuteShowExportOptionsAsync, onException: HandleCommandException);
            ClearProjectCacheCommand = new AsyncRelayCommand(ExecuteClearProjectCacheAsync, onException: HandleCommandException);
            CheckForUpdatesCommand = new AsyncRelayCommand(ExecuteCheckForUpdatesAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            ShowAboutDialogCommand = new AsyncRelayCommand(ExecuteShowAboutDialogAsync, canExecute: () => !_disposed, onException: HandleCommandException);

            ExportAllObjectsSplitCommand = new AsyncRelayCommand(ExecuteExportAllObjectsSplitAsync, onException: HandleCommandException);
            ExportSelectedObjectsSplitCommand = new AsyncRelayCommand(ExecuteExportSelectedObjectsSplitAsync, onException: HandleCommandException);
            ExportSelectedObjectsSplitWithAnimationClipCommand = new AsyncRelayCommand(ExecuteExportSelectedObjectsSplitWithAnimationClipAsync, onException: HandleCommandException);
            ExportSelectedObjectsMergeCommand = new AsyncRelayCommand(ExecuteExportSelectedObjectsMergeAsync, onException: HandleCommandException);
            ExportSelectedObjectsMergeWithAnimationClipCommand = new AsyncRelayCommand(ExecuteExportSelectedObjectsMergeWithAnimationClipAsync, onException: HandleCommandException);
            ExportSceneGlbCommand = new AsyncRelayCommand(ExecuteExportSceneGlbAsync, onException: HandleCommandException);
            ExportSelectedSubtreeGlbCommand = new AsyncRelayCommand(ExecuteExportSelectedSubtreeGlbAsync, onException: HandleCommandException);
            ExportSceneToUnityProjectCommand = new AsyncRelayCommand(ExecuteExportSceneToUnityProjectAsync, onException: HandleCommandException);
            ExportSceneToUnityPackageCommand = new AsyncRelayCommand(ExecuteExportSceneToUnityPackageAsync, onException: HandleCommandException);
            ExportObjectCommand = new AsyncRelayCommand(
                () => (CommandHandlers.ExportObjectAsync ?? throw new InvalidOperationException("Export handler is unavailable."))(),
                canExecute: () => !_disposed, onException: HandleCommandException);
            ExportSelectedPrefabToUnityProjectCommand = new AsyncRelayCommand(ExecuteExportSelectedPrefabToUnityProjectAsync, onException: HandleCommandException);
            ExportSelectedPrefabToUnityPackageCommand = new AsyncRelayCommand(ExecuteExportSelectedPrefabToUnityPackageAsync, onException: HandleCommandException);

            OpenBuildDiffDialogCommand = new AsyncRelayCommand(ExecuteOpenBuildDiffDialogAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            OpenGlobalSearchDialogCommand = new AsyncRelayCommand(ExecuteOpenGlobalSearchDialogAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            QuerySelectedAssetGraphUsageCommand = new AsyncRelayCommand(ExecuteQuerySelectedAssetGraphUsageAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            OpenAnimatorGraphDialogCommand = new AsyncRelayCommand(ExecuteOpenAnimatorGraphDialogAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            ExportSelectedAnimationClipMetadataCommand = new AsyncRelayCommand(ExecuteExportSelectedAnimationClipMetadataAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            ExportCurrentTextureMipChainCommand = new AsyncRelayCommand(ExecuteExportCurrentTextureMipChainAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            ExportCurrentTextureHdrExrCommand = new AsyncRelayCommand(ExecuteExportCurrentTextureHdrExrAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            ExportCurrentTextureHdrTiffCommand = new AsyncRelayCommand(ExecuteExportCurrentTextureHdrTiffAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            ExportSelectedSpriteAtlasMetadataCommand = new AsyncRelayCommand(ExecuteExportSelectedSpriteAtlasMetadataAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            ExportLive2DModelsCommand = new AsyncRelayCommand(ExecuteExportLive2DModelsAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            OpenFullScene3DPreviewCommand = new AsyncRelayCommand(ExecuteOpenFullScene3DPreviewAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            OpenLive2DInteractivePreviewCommand = new AsyncRelayCommand(ExecuteOpenLive2DInteractivePreviewAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            EditSelectedTextAssetCopyCommand = new AsyncRelayCommand(ExecuteEditSelectedTextAssetCopyAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            EditSelectedTexture2DCopyCommand = new AsyncRelayCommand(ExecuteEditSelectedTexture2DCopyAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            EditSelectedMonoBehaviourCopyCommand = new AsyncRelayCommand(ExecuteEditSelectedMonoBehaviourCopyAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            EditSelectedMeshCopyCommand = new AsyncRelayCommand(ExecuteEditSelectedMeshCopyAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            EditSelectedMaterialCopyCommand = new AsyncRelayCommand(ExecuteEditSelectedMaterialCopyAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            EditSelectedAudioClipCopyCommand = new AsyncRelayCommand(ExecuteEditSelectedAudioClipCopyAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            EditSelectedAnimationClipCopyCommand = new AsyncRelayCommand(ExecuteEditSelectedAnimationClipCopyAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            LoadExternalTypeTreeSchemaCommand = new AsyncRelayCommand(ExecuteLoadExternalTypeTreeSchemaAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            CreateModPatchPackageCommand = new AsyncRelayCommand(ExecuteCreateModPatchPackageAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            ApplyModPatchPackageCommand = new AsyncRelayCommand(ExecuteApplyModPatchPackageAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            RestoreModPatchPackageCommand = new AsyncRelayCommand(ExecuteRestoreModPatchPackageAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            OpenModdingHubCommand = new AsyncRelayCommand(ExecuteOpenModdingHubAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            OpenExternalMiddlewareCommand = new AsyncRelayCommand(ExecuteOpenExternalMiddlewareAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            OpenPluginManagerCommand = new AsyncRelayCommand(ExecuteOpenPluginManagerAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            RunPluginAnalyzerOnSelectedAssetCommand = new AsyncRelayCommand(ExecuteRunPluginAnalyzerOnSelectedAssetAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            OpenCommandPaletteCommand = new AsyncRelayCommand(ExecuteOpenCommandPaletteAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            ToggleSelectedAssetBookmarkCommand = new RelayCommand(ExecuteToggleSelectedAssetBookmark, canExecute: () => !_disposed);
            SaveCurrentAssetFilterCommand = new RelayCommand(ExecuteSaveCurrentAssetFilter, canExecute: () => !_disposed);
            OpenStructuredInspectorCommand = new AsyncRelayCommand(ExecuteOpenStructuredInspectorAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            OpenStructuredEditWorkbenchCommand = new AsyncRelayCommand(ExecuteOpenStructuredEditWorkbenchAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            ExportSanitizedDiagnosticReportCommand = new AsyncRelayCommand(ExecuteExportSanitizedDiagnosticReportAsync, canExecute: () => !_disposed, onException: HandleCommandException);
            OpenPerformanceDiagnosticsCommand = new AsyncRelayCommand(ExecuteOpenPerformanceDiagnosticsAsync, canExecute: () => !_disposed, onException: HandleCommandException);

            ExportAllAssetsCommand = new AsyncRelayCommand(ExecuteExportAllAssetsAsync, onException: HandleCommandException);
            ExportSelectedAssetsCommand = new AsyncRelayCommand(ExecuteExportSelectedAssetsAsync, onException: HandleCommandException);
            ExportFilteredAssetsCommand = new AsyncRelayCommand(ExecuteExportFilteredAssetsAsync, onException: HandleCommandException);
            ExportModelGroupFbxCommand = new AsyncRelayCommand(ExecuteExportModelGroupFbxAsync, onException: HandleCommandException);
            ExportAnimatorWithSelectedAnimationClipCommand = new AsyncRelayCommand(ExecuteExportAnimatorWithSelectedAnimationClipAsync, onException: HandleCommandException);
            ExportAllAssetsRawCommand = new AsyncRelayCommand(ExecuteExportAllAssetsRawAsync, onException: HandleCommandException);
            ExportSelectedAssetsRawCommand = new AsyncRelayCommand(ExecuteExportSelectedAssetsRawAsync, onException: HandleCommandException);
            ExportFilteredAssetsRawCommand = new AsyncRelayCommand(ExecuteExportFilteredAssetsRawAsync, onException: HandleCommandException);
            ExportAllAssetsDumpCommand = new AsyncRelayCommand(ExecuteExportAllAssetsDumpAsync, onException: HandleCommandException);
            ExportSelectedAssetsDumpCommand = new AsyncRelayCommand(ExecuteExportSelectedAssetsDumpAsync, onException: HandleCommandException);
            ExportFilteredAssetsDumpCommand = new AsyncRelayCommand(ExecuteExportFilteredAssetsDumpAsync, onException: HandleCommandException);
            ExportAllAssetsXmlCommand = new AsyncRelayCommand(ExecuteExportAllAssetsXmlAsync, onException: HandleCommandException);
            ExportSelectedAssetsXmlCommand = new AsyncRelayCommand(ExecuteExportSelectedAssetsXmlAsync, onException: HandleCommandException);
            ExportFilteredAssetsXmlCommand = new AsyncRelayCommand(ExecuteExportFilteredAssetsXmlAsync, onException: HandleCommandException);
            ExportErrorLogCommand = new AsyncRelayCommand(ExecuteExportErrorLogAsync, onException: HandleCommandException);

            FilterTypeAllCommand = new RelayCommand(ExecuteFilterTypeAll);
            ToggleFilterTypeCommand = new RelayCommand<ClassIDType>(ExecuteToggleFilterType);
            ExportClassStructuresCommand = new AsyncRelayCommand(ExecuteExportClassStructuresAsync, onException: HandleCommandException);

            PauseIndexingCommand = new RelayCommand(ExecutePauseIndexing, () => IsPauseEnabled);
            ResumeIndexingCommand = new RelayCommand(ExecuteResumeIndexing, () => IsResumeEnabled);
            StopIndexingCommand = new RelayCommand(ExecuteStopIndexing, () => IsStopEnabled);
            CopyStatusTextCommand = new AsyncRelayCommand(
                ExecuteCopyStatusTextAsync,
                canExecute: () => !_disposed && StatusText.Length != 0,
                onException: HandleCommandException);

            ClearClassFilterCommand = new RelayCommand(ExecuteClearClassFilter);
            SetAssetListViewModeCommand = new RelayCommand<string>(ExecuteSetAssetListViewMode);
            SetGalleryTileSizeCommand = new RelayCommand<string>(ExecuteSetGalleryTileSize);
            CopyAssetCellTextCommand = new AsyncRelayCommand(ExecuteCopyAssetCellTextAsync, onException: HandleCommandException);
            CopyAssetPathCommand = new AsyncRelayCommand(ExecuteCopyAssetPathAsync, onException: HandleCommandException);
            GoToSceneHierarchyCommand = new RelayCommand(ExecuteGoToSceneHierarchy);
            ShowOriginalFileCommand = new AsyncRelayCommand(ExecuteShowOriginalFileAsync, onException: HandleCommandException);
            ShowClassInstancesCommand = new RelayCommand(ExecuteShowClassInstances);

            ShowTextAssetCardsCommand = new RelayCommand(() => ExecuteSetTextAssetDisplayMode(TextAssetDisplayMode.Cards));
            ShowTextAssetDetailsCommand = new RelayCommand(() => ExecuteSetTextAssetDisplayMode(TextAssetDisplayMode.Text));
            ShowTextAssetInfoCommand = new RelayCommand(() => ExecuteSetTextAssetDisplayMode(TextAssetDisplayMode.Info));
            TogglePreviewInfoCommand = new RelayCommand(() => PreviewSession.ToggleInfoExpanded());
            ToggleAnimationPlayPauseCommand = new RelayCommand(ExecuteToggleAnimationPlayPause);
            StopAnimationCommand = new RelayCommand(ExecuteStopAnimation);
            RestartAnimationCommand = new RelayCommand(ExecuteRestartAnimation);
            StepPreviousAnimationFrameCommand = new RelayCommand(ExecuteStepPreviousAnimationFrame);
            StepNextAnimationFrameCommand = new RelayCommand(ExecuteStepNextAnimationFrame);
            ToggleBlendShapesExpandedCommand = new RelayCommand(() => MeshPreview.ToggleBlendShapesExpanded());
            ResetBlendShapesCommand = new RelayCommand(ExecuteResetBlendShapes);
            ToggleMeshControlsCommand = new RelayCommand(() => MeshPreview.ToggleControlsExpanded());
            ResetMeshViewCommand = new RelayCommand(ExecuteResetMeshView);
            RotateMeshLeftCommand = new RelayCommand(ExecuteRotateMeshLeft);
            RotateMeshRightCommand = new RelayCommand(ExecuteRotateMeshRight);
            RotateMeshUpCommand = new RelayCommand(ExecuteRotateMeshUp);
            RotateMeshDownCommand = new RelayCommand(ExecuteRotateMeshDown);
            ResetMeshMaterialColorCommand = new RelayCommand(ExecuteResetMeshMaterialColor);
            ExportPreviewModelCommand = new AsyncRelayCommand(
                ExecuteExportPreviewModelAsync,
                canExecute: () => CanStartPreviewModelExport,
                onException: HandleCommandException);
            BatchExportPreviewAnimationsCommand = new AsyncRelayCommand(
                ExecuteBatchExportPreviewAnimationsAsync,
                canExecute: () => CanStartPreviewModelExport,
                onException: HandleCommandException);
            NavigateToReferencedAssetCommand = new AsyncRelayCommand<AssetReferenceItem>(
                ExecuteNavigateToReferencedAssetAsync,
                canExecute: item => !_disposed && item?.IsNavigable == true,
                onException: HandleCommandException);
            NavigateToSelectedReferenceCommand = new AsyncRelayCommand(
                () => ExecuteNavigateToReferencedAssetAsync(PreviewSession.SelectedReferenceItem),
                canExecute: () => CanNavigateToSelectedReference,
                onException: HandleCommandException);
            SetReferencesTypeFilterCommand = new RelayCommand<string>(ExecuteSetReferencesTypeFilter);
            ToggleVisualReferencesExpandedCommand = new RelayCommand(() => PreviewSession.ToggleVisualReferencesExpanded());
            ExportLinkedAssetsCommand = new AsyncRelayCommand(
                ExecuteExportLinkedAssetsAsync,
                canExecute: () => !_disposed && PreviewSession.HasExportableLinkedAssets,
                onException: HandleCommandException);

            ToggleMonoBehaviourViewModeCommand = new RelayCommand(() => PreviewSession.ToggleMonoBehaviourViewMode());
            ShowMonoBehaviourTreeCommand = new RelayCommand(() => PreviewSession.SetMonoBehaviourViewMode(jsonMode: false));
            ShowMonoBehaviourJsonCommand = new RelayCommand(() => PreviewSession.SetMonoBehaviourViewMode(jsonMode: true));
            ExpandAllMonoBehaviourCommand = new RelayCommand(() => PreviewSession.ExpandAllMonoBehaviourNodes());
            CollapseAllMonoBehaviourCommand = new RelayCommand(() => PreviewSession.CollapseAllMonoBehaviourNodes());
            CopyMonoBehaviourJsonCommand = new AsyncRelayCommand(ExecuteCopyMonoBehaviourJsonAsync,
                () => !string.IsNullOrEmpty(PreviewSession.MonoBehaviourFullJsonText) || PreviewSession.HasDeferredMonoBehaviourJson,
                onException: HandleCommandException);
            NavigateToPPtrCommand = new AsyncRelayCommand<AssetReferenceItem>(
                ExecuteNavigateToPPtrAsync,
                canExecute: item => !_disposed && item?.IsNavigable == true,
                onException: HandleCommandException);
            NavigateToInspectorTargetCommand = new AsyncRelayCommand<AssetReferenceItem>(
                ExecuteNavigateToInspectorTargetAsync,
                canExecute: item => !_disposed && item?.IsNavigable == true,
                onException: HandleCommandException);
            NavigateBackCommand = new AsyncRelayCommand(
                ExecuteNavigateBackAsync,
                canExecute: () => CanNavigateBack,
                onException: HandleCommandException);
            NavigateForwardCommand = new AsyncRelayCommand(
                ExecuteNavigateForwardAsync,
                canExecute: () => CanNavigateForward,
                onException: HandleCommandException);

            ViewSelectedScriptCommand = new AsyncRelayCommand(
                ExecuteViewSelectedScriptAsync,
                canExecute: () => !_disposed,
                onException: HandleCommandException);
            CopyScriptCodeCommand = new AsyncRelayCommand(
                ExecuteCopyScriptCodeAsync,
                canExecute: () => CanCopyOrSaveScript,
                onException: HandleCommandException);
            SaveScriptCodeCommand = new AsyncRelayCommand(
                ExecuteSaveScriptCodeAsync,
                canExecute: () => CanCopyOrSaveScript,
                onException: HandleCommandException);
            ExportGhidraScriptCommand = new AsyncRelayCommand(
                ExecuteExportGhidraScriptAsync,
                canExecute: () => !_disposed,
                onException: HandleCommandException);
            SelectScriptsFolderCommand = new AsyncRelayCommand(
                ExecuteSelectScriptsFolderAsync,
                canExecute: () => !_disposed,
                onException: HandleCommandException);
            ExportCSharpProjectCommand = new AsyncRelayCommand(
                ExecuteExportCSharpProjectAsync,
                canExecute: () => !_disposed,
                onException: HandleCommandException);
            AuditIl2CppMetadataCommand = new AsyncRelayCommand(
                ExecuteAuditIl2CppMetadataAsync,
                canExecute: () => !_disposed,
                onException: HandleCommandException);
            ToggleAssemblyExplorerCommand = new RelayCommand(
                ExecuteToggleAssemblyExplorer,
                canExecute: () => !_disposed);
            SelectAssemblyExplorerTypeCommand = new AsyncRelayCommand<AssemblyTypeEntry>(
                ExecuteSelectAssemblyExplorerTypeAsync,
                canExecute: entry => !_disposed && entry != null,
                onException: HandleCommandException);
            NavigateToScriptUsageCommand = new AsyncRelayCommand<ScriptUsageItem>(
                ExecuteNavigateToScriptUsageAsync,
                canExecute: usage => !_disposed && usage?.IsNavigable == true,
                onException: HandleCommandException);

            VideoPlayPauseCommand = new AsyncRelayCommand(ExecuteVideoPlayPauseAsync, onException: HandleCommandException);
            VideoStopCommand = new AsyncRelayCommand(ExecuteVideoStopAsync, onException: HandleCommandException);
            VideoExportCommand = new AsyncRelayCommand(ExecuteVideoExportAsync, onException: HandleCommandException);
            AudioPlayPauseCommand = new AsyncRelayCommand(ExecuteAudioPlayPauseAsync, onException: HandleCommandException);
            AudioPlayCommand = new AsyncRelayCommand(ExecuteAudioPlayAsync, onException: HandleCommandException);
            AudioPauseCommand = new RelayCommand(ExecuteAudioPause);
            AudioStopCommand = new RelayCommand(ExecuteAudioStop);

            CycleWireframeModeCommand = new RelayCommand(ExecuteCycleWireframeMode);
            ToggleShadeModeCommand = new RelayCommand(ExecuteToggleShadeMode);
            ToggleNormalModeCommand = new RelayCommand(ExecuteToggleNormalMode);
            ToggleShowSkeletonCommand = new RelayCommand(ExecuteToggleShowSkeleton);
            ToggleTextureChannelCommand = new RelayCommand<PreviewChannelMask>(ExecuteToggleTextureChannel);

            ToggleTaskCenterCommand = new RelayCommand(() => TaskCenter.TogglePanelCommand.Execute(), () => !_disposed);
            SwitchWorkspaceActivityCommand = new RelayCommand<WorkspaceActivityKind>(ExecuteSwitchWorkspaceActivity, _ => !_disposed);
            ResetWorkspaceLayoutCommand = new RelayCommand(ExecuteResetWorkspaceLayout, () => !_disposed);
            CancelActiveTaskCommand = new RelayCommand(() => TaskCenter.CancelAllActiveCommand.Execute(), () => !_disposed && TaskCenter.CancelAllActiveCommand.CanExecute());
            ResetKeyboardShortcutsCommand = new RelayCommand(ExecuteResetKeyboardShortcuts, () => !_disposed);

            OpenNewWorkspaceTabCommand = new RelayCommand(ExecuteOpenNewWorkspaceTab, () => !_disposed);
            DuplicateActiveWorkspaceTabCommand = new RelayCommand(ExecuteDuplicateActiveWorkspaceTab, () => !_disposed && WorkspaceTabs.DuplicateActiveTabCommand.CanExecute());
            OpenSelectedAssetInNewTabCommand = new RelayCommand(ExecuteOpenSelectedAssetInNewTab, () => !_disposed);
            CloseActiveWorkspaceTabCommand = new RelayCommand(ExecuteCloseActiveWorkspaceTab, () => !_disposed && WorkspaceTabs.CanCloseActiveTab);
            CloseOtherWorkspaceTabsCommand = new RelayCommand(ExecuteCloseOtherWorkspaceTabs, () => !_disposed && WorkspaceTabs.CanCloseOtherTabs);
            CloseWorkspaceTabsToRightCommand = new RelayCommand(ExecuteCloseWorkspaceTabsToRight, () => !_disposed && WorkspaceTabs.CanCloseTabsToRight);
            TogglePinActiveWorkspaceTabCommand = new RelayCommand(ExecuteTogglePinActiveWorkspaceTab, () => !_disposed && WorkspaceTabs.ActiveTab != null);
            ActivateNextWorkspaceTabCommand = new RelayCommand(ExecuteActivateNextWorkspaceTab, () => !_disposed && WorkspaceTabs.CanCycleTabs);
            ActivatePreviousWorkspaceTabCommand = new RelayCommand(ExecuteActivatePreviousWorkspaceTab, () => !_disposed && WorkspaceTabs.CanCycleTabs);
            ReopenLastClosedWorkspaceTabCommand = new RelayCommand(ExecuteReopenLastClosedWorkspaceTab, () => !_disposed && WorkspaceTabs.CanReopenClosedTab);
        }

        public AssetLoadingService LoadingService => _loadingService;

        public IDialogService DialogService => _dialogService;

        public MainWindowCommandHandlers CommandHandlers { get; }

        public AssetListViewModel AssetList { get; }

        public IndexingProgressViewModel IndexingProgress { get; }

        public PreviewSessionViewModel PreviewSession { get; }

        public MeshPreviewViewModel MeshPreview { get; }

        public Scene3DPreviewViewModel Scene3DPreview { get; }

        public EditHistoryViewModel EditHistory { get; }

        public Live2DPreviewViewModel Live2DPreview { get; }

        public UiCanvasPreviewViewModel UiCanvasPreview { get; }

        public ParticleSystemPreviewViewModel ParticleSystemPreview { get; }

        public ExportViewModel Export { get; }

        public SceneHierarchyViewModel SceneHierarchy { get; }

        public ProjectSessionViewModel ProjectSession { get; }

        public MediaPlaybackViewModel MediaPlayback { get; }

        public WindowOptionsViewModel Options { get; }

        public AppUpdateViewModel UpdateState { get; }

        public UnexpectedErrorViewModel UnexpectedErrors { get; }

        public UnreadableFilesViewModel UnreadableFiles { get; }

        public LocalizationService LocalizationService { get; }

        public LocalizationViewModel Localization { get; }
        public GraphicsSettingsViewModel Graphics { get; }

        public WorkspaceLayoutViewModel WorkspaceLayout { get; }

        public WorkspaceTabsViewModel WorkspaceTabs { get; }

        public TaskCenterService TaskCenterService { get; }

        public TaskCenterViewModel TaskCenter { get; }

        public SessionRecoveryService SessionRecoveryService { get; }

        public SessionRecoveryViewModel SessionRecovery { get; }

        public KeyboardShortcutRegistry KeyboardShortcuts { get; }

        public AsyncRelayCommand LoadFileCommand { get; }
        public AsyncRelayCommand LoadFolderCommand { get; }
        public AsyncRelayCommand LoadFolderEagerCommand { get; }
        public AsyncRelayCommand ExtractFileCommand { get; }
        public AsyncRelayCommand ExtractBundleCommand { get; }
        public AsyncRelayCommand ExtractFolderCommand { get; }
        public AsyncRelayCommand OpenProjectManagerCommand { get; }

        public AsyncRelayCommand SetProjectRootCommand { get; }
        public AsyncRelayCommand OpenDecryptionSettingsCommand { get; }
        public AsyncRelayCommand ShowExportOptionsCommand { get; }
        public AsyncRelayCommand ClearProjectCacheCommand { get; }
        public AsyncRelayCommand CheckForUpdatesCommand { get; }
        public AsyncRelayCommand ShowAboutDialogCommand { get; }

        public AsyncRelayCommand ExportAllObjectsSplitCommand { get; }
        public AsyncRelayCommand ExportSelectedObjectsSplitCommand { get; }
        public AsyncRelayCommand ExportSelectedObjectsSplitWithAnimationClipCommand { get; }
        public AsyncRelayCommand ExportSelectedObjectsMergeCommand { get; }
        public AsyncRelayCommand ExportSelectedObjectsMergeWithAnimationClipCommand { get; }
        public AsyncRelayCommand ExportSceneGlbCommand { get; }
        public AsyncRelayCommand ExportSelectedSubtreeGlbCommand { get; }
        public AsyncRelayCommand ExportSceneToUnityProjectCommand { get; }
        public AsyncRelayCommand ExportSceneToUnityPackageCommand { get; }
        public AsyncRelayCommand ExportObjectCommand { get; }
        public AsyncRelayCommand ExportSelectedPrefabToUnityProjectCommand { get; }
        public AsyncRelayCommand ExportSelectedPrefabToUnityPackageCommand { get; }

        public AsyncRelayCommand OpenBuildDiffDialogCommand { get; }
        public AsyncRelayCommand OpenGlobalSearchDialogCommand { get; }
        public AsyncRelayCommand QuerySelectedAssetGraphUsageCommand { get; }
        public AsyncRelayCommand OpenAnimatorGraphDialogCommand { get; }
        public AsyncRelayCommand ExportSelectedAnimationClipMetadataCommand { get; }
        public AsyncRelayCommand ExportCurrentTextureMipChainCommand { get; }
        public AsyncRelayCommand ExportCurrentTextureHdrExrCommand { get; }
        public AsyncRelayCommand ExportCurrentTextureHdrTiffCommand { get; }
        public AsyncRelayCommand ExportSelectedSpriteAtlasMetadataCommand { get; }
        public AsyncRelayCommand ExportLive2DModelsCommand { get; }
        public AsyncRelayCommand OpenFullScene3DPreviewCommand { get; }
        public AsyncRelayCommand OpenLive2DInteractivePreviewCommand { get; }
        public AsyncRelayCommand EditSelectedTextAssetCopyCommand { get; }
        public AsyncRelayCommand EditSelectedTexture2DCopyCommand { get; }
        public AsyncRelayCommand EditSelectedMonoBehaviourCopyCommand { get; }
        public AsyncRelayCommand EditSelectedMeshCopyCommand { get; }
        public AsyncRelayCommand EditSelectedMaterialCopyCommand { get; }
        public AsyncRelayCommand EditSelectedAudioClipCopyCommand { get; }
        public AsyncRelayCommand EditSelectedAnimationClipCopyCommand { get; }
        public AsyncRelayCommand LoadExternalTypeTreeSchemaCommand { get; }
        public AsyncRelayCommand CreateModPatchPackageCommand { get; }
        public AsyncRelayCommand ApplyModPatchPackageCommand { get; }
        public AsyncRelayCommand RestoreModPatchPackageCommand { get; }
        public AsyncRelayCommand OpenModdingHubCommand { get; }
        public AsyncRelayCommand OpenExternalMiddlewareCommand { get; }
        public AsyncRelayCommand OpenPluginManagerCommand { get; }
        public AsyncRelayCommand RunPluginAnalyzerOnSelectedAssetCommand { get; }
        public AsyncRelayCommand OpenCommandPaletteCommand { get; }
        public RelayCommand ToggleSelectedAssetBookmarkCommand { get; }
        public RelayCommand SaveCurrentAssetFilterCommand { get; }
        public AsyncRelayCommand OpenStructuredInspectorCommand { get; }
        public AsyncRelayCommand OpenStructuredEditWorkbenchCommand { get; }
        public AsyncRelayCommand ExportSanitizedDiagnosticReportCommand { get; }
        public AsyncRelayCommand OpenPerformanceDiagnosticsCommand { get; }

        public AsyncRelayCommand ExportAllAssetsCommand { get; }
        public AsyncRelayCommand ExportSelectedAssetsCommand { get; }
        public AsyncRelayCommand ExportFilteredAssetsCommand { get; }
        public AsyncRelayCommand ExportModelGroupFbxCommand { get; }
        public AsyncRelayCommand ExportAnimatorWithSelectedAnimationClipCommand { get; }
        public AsyncRelayCommand ExportAllAssetsRawCommand { get; }
        public AsyncRelayCommand ExportSelectedAssetsRawCommand { get; }
        public AsyncRelayCommand ExportFilteredAssetsRawCommand { get; }
        public AsyncRelayCommand ExportAllAssetsDumpCommand { get; }
        public AsyncRelayCommand ExportSelectedAssetsDumpCommand { get; }
        public AsyncRelayCommand ExportFilteredAssetsDumpCommand { get; }
        public AsyncRelayCommand ExportAllAssetsXmlCommand { get; }
        public AsyncRelayCommand ExportSelectedAssetsXmlCommand { get; }
        public AsyncRelayCommand ExportFilteredAssetsXmlCommand { get; }
        public AsyncRelayCommand ExportErrorLogCommand { get; }

        public RelayCommand FilterTypeAllCommand { get; }
        public RelayCommand<ClassIDType> ToggleFilterTypeCommand { get; }
        public AsyncRelayCommand ExportClassStructuresCommand { get; }

        public RelayCommand PauseIndexingCommand { get; }
        public RelayCommand ResumeIndexingCommand { get; }
        public RelayCommand StopIndexingCommand { get; }
        public AsyncRelayCommand CopyStatusTextCommand { get; }

        public RelayCommand ClearClassFilterCommand { get; }
        public RelayCommand<string> SetAssetListViewModeCommand { get; }
        public RelayCommand<string> SetGalleryTileSizeCommand { get; }
        public AsyncRelayCommand CopyAssetCellTextCommand { get; }
        public AsyncRelayCommand CopyAssetPathCommand { get; }
        public RelayCommand GoToSceneHierarchyCommand { get; }
        public AsyncRelayCommand ShowOriginalFileCommand { get; }
        public RelayCommand ShowClassInstancesCommand { get; }

        public RelayCommand ShowTextAssetCardsCommand { get; }
        public RelayCommand ShowTextAssetDetailsCommand { get; }
        public RelayCommand ShowTextAssetInfoCommand { get; }
        public RelayCommand TogglePreviewInfoCommand { get; }
        public RelayCommand ToggleAnimationPlayPauseCommand { get; }
        public RelayCommand StopAnimationCommand { get; }
        public RelayCommand RestartAnimationCommand { get; }
        public RelayCommand StepPreviousAnimationFrameCommand { get; }
        public RelayCommand StepNextAnimationFrameCommand { get; }
        public RelayCommand ToggleBlendShapesExpandedCommand { get; }
        public RelayCommand ResetBlendShapesCommand { get; }
        public RelayCommand ToggleMeshControlsCommand { get; }
        public RelayCommand ResetMeshViewCommand { get; }
        public RelayCommand RotateMeshLeftCommand { get; }
        public RelayCommand RotateMeshRightCommand { get; }
        public RelayCommand RotateMeshUpCommand { get; }
        public RelayCommand RotateMeshDownCommand { get; }
        public RelayCommand ResetMeshMaterialColorCommand { get; }
        public AsyncRelayCommand ExportPreviewModelCommand { get; }
        public AsyncRelayCommand BatchExportPreviewAnimationsCommand { get; }
        public AsyncRelayCommand<AssetReferenceItem> NavigateToReferencedAssetCommand { get; }
        public AsyncRelayCommand NavigateToSelectedReferenceCommand { get; }
        public RelayCommand<string> SetReferencesTypeFilterCommand { get; }
        public RelayCommand ToggleVisualReferencesExpandedCommand { get; }
        public AsyncRelayCommand ExportLinkedAssetsCommand { get; }

        public RelayCommand ToggleMonoBehaviourViewModeCommand { get; }
        public RelayCommand ShowMonoBehaviourTreeCommand { get; }
        public RelayCommand ShowMonoBehaviourJsonCommand { get; }
        public RelayCommand ExpandAllMonoBehaviourCommand { get; }
        public RelayCommand CollapseAllMonoBehaviourCommand { get; }
        public AsyncRelayCommand CopyMonoBehaviourJsonCommand { get; }
        public AsyncRelayCommand<AssetReferenceItem> NavigateToPPtrCommand { get; }
        public AsyncRelayCommand<AssetReferenceItem> NavigateToInspectorTargetCommand { get; }
        public AsyncRelayCommand NavigateBackCommand { get; }
        public AsyncRelayCommand NavigateForwardCommand { get; }

        public AsyncRelayCommand ViewSelectedScriptCommand { get; }
        public AsyncRelayCommand CopyScriptCodeCommand { get; }
        public AsyncRelayCommand SaveScriptCodeCommand { get; }
        public AsyncRelayCommand ExportGhidraScriptCommand { get; }
        public AsyncRelayCommand SelectScriptsFolderCommand { get; }
        public AsyncRelayCommand ExportCSharpProjectCommand { get; }
        public AsyncRelayCommand AuditIl2CppMetadataCommand { get; }
        public RelayCommand ToggleAssemblyExplorerCommand { get; }
        public AsyncRelayCommand<AssemblyTypeEntry> SelectAssemblyExplorerTypeCommand { get; }
        public AsyncRelayCommand<ScriptUsageItem> NavigateToScriptUsageCommand { get; }

        public AsyncRelayCommand VideoPlayPauseCommand { get; }
        public AsyncRelayCommand VideoStopCommand { get; }
        public AsyncRelayCommand VideoExportCommand { get; }
        public AsyncRelayCommand AudioPlayPauseCommand { get; }
        public AsyncRelayCommand AudioPlayCommand { get; }
        public RelayCommand AudioPauseCommand { get; }
        public RelayCommand AudioStopCommand { get; }

        public RelayCommand CycleWireframeModeCommand { get; }
        public RelayCommand ToggleShadeModeCommand { get; }
        public RelayCommand ToggleNormalModeCommand { get; }
        public RelayCommand ToggleShowSkeletonCommand { get; }
        public RelayCommand<PreviewChannelMask> ToggleTextureChannelCommand { get; }

        public RelayCommand ToggleTaskCenterCommand { get; }
        public RelayCommand<WorkspaceActivityKind> SwitchWorkspaceActivityCommand { get; }
        public RelayCommand ResetWorkspaceLayoutCommand { get; }
        public RelayCommand CancelActiveTaskCommand { get; }
        public RelayCommand ResetKeyboardShortcutsCommand { get; }

        public RelayCommand OpenNewWorkspaceTabCommand { get; }
        public RelayCommand DuplicateActiveWorkspaceTabCommand { get; }
        public RelayCommand OpenSelectedAssetInNewTabCommand { get; }
        public RelayCommand CloseActiveWorkspaceTabCommand { get; }
        public RelayCommand CloseOtherWorkspaceTabsCommand { get; }
        public RelayCommand CloseWorkspaceTabsToRightCommand { get; }
        public RelayCommand TogglePinActiveWorkspaceTabCommand { get; }
        public RelayCommand ActivateNextWorkspaceTabCommand { get; }
        public RelayCommand ActivatePreviousWorkspaceTabCommand { get; }
        public RelayCommand ReopenLastClosedWorkspaceTabCommand { get; }

        public string StatusText
        {
            get => _statusText;
            set
            {
                bool wasEmpty = _statusText.Length == 0;
                if (SetProperty(ref _statusText, value ?? string.Empty) && wasEmpty != (_statusText.Length == 0))
                    CopyStatusTextCommand.NotifyCanExecuteChanged();
            }
        }

        public double LoadingProgress
        {
            get => _loadingProgress;
            set => SetProperty(ref _loadingProgress, value);
        }

        public bool IsIndexingActive
        {
            get => _isIndexingActive;
            set => SetProperty(ref _isIndexingActive, value);
        }

        public bool IsPauseEnabled
        {
            get => _isPauseEnabled;
            set
            {
                if (SetProperty(ref _isPauseEnabled, value))
                {
                    PauseIndexingCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool IsResumeEnabled
        {
            get => _isResumeEnabled;
            set
            {
                if (SetProperty(ref _isResumeEnabled, value))
                {
                    ResumeIndexingCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool IsStopEnabled
        {
            get => _isStopEnabled;
            set
            {
                if (SetProperty(ref _isStopEnabled, value))
                {
                    StopIndexingCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string SpecifyUnityVersion
        {
            get => Options.SpecifyUnityVersion;
            set => Options.SpecifyUnityVersion = value ?? string.Empty;
        }

        public event Action<string?>? ReturnToProjectManagerRequested;

        public bool IsReturningToProjectManager
        {
            get => _isReturningToProjectManager;
            private set
            {
                if (SetProperty(ref _isReturningToProjectManager, value))
                {
                    OnPropertyChanged(nameof(CanOpenProjectManager));
                    OpenProjectManagerCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool CanOpenProjectManager => !_disposed && !_isReturningToProjectManager;

        public bool CanExportPreviewModel =>
            !_disposed && PreviewModelExportHelper.CanExportSurfaceKind(
                PreviewSession.ActiveKind,
                MeshPreview.IsGeometryControlsVisible);

        public bool CanStartPreviewModelExport =>
            CanExportPreviewModel && !Export.IsExporting;

        public bool CanNavigateToSelectedReference =>
            !_disposed && PreviewSession.SelectedReferenceItem?.IsNavigable == true;

        public bool CanNavigateBack =>
            !_disposed && (PreviewSession.CanNavigateBack || WorkspaceTabs.ActiveTab?.CanNavigateBack == true);

        public bool CanNavigateForward =>
            !_disposed && (PreviewSession.CanNavigateForward || WorkspaceTabs.ActiveTab?.CanNavigateForward == true);

        public bool CanCopyOrSaveScript =>
            !_disposed && PreviewSession.CanSaveOrCopyScript;

        private void OnPreviewSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(PreviewSessionViewModel.MonoBehaviourFullJsonText):
                case nameof(PreviewSessionViewModel.HasDeferredMonoBehaviourJson):
                    CopyMonoBehaviourJsonCommand.NotifyCanExecuteChanged();
                    break;
                case nameof(PreviewSessionViewModel.ActiveKind):
                    OnPropertyChanged(nameof(CanExportPreviewModel));
                    OnPropertyChanged(nameof(CanStartPreviewModelExport));
                    ExportPreviewModelCommand.NotifyCanExecuteChanged();
                    BatchExportPreviewAnimationsCommand.NotifyCanExecuteChanged();
                    break;
                case nameof(PreviewSessionViewModel.SelectedReferenceItem):
                    OnPropertyChanged(nameof(CanNavigateToSelectedReference));
                    NavigateToSelectedReferenceCommand.NotifyCanExecuteChanged();
                    break;
                case nameof(PreviewSessionViewModel.HasExportableLinkedAssets):
                    ExportLinkedAssetsCommand.NotifyCanExecuteChanged();
                    break;
                case nameof(PreviewSessionViewModel.CanNavigateBack):
                    OnPropertyChanged(nameof(CanNavigateBack));
                    NavigateBackCommand.NotifyCanExecuteChanged();
                    break;
                case nameof(PreviewSessionViewModel.CanNavigateForward):
                    OnPropertyChanged(nameof(CanNavigateForward));
                    NavigateForwardCommand.NotifyCanExecuteChanged();
                    break;
                case nameof(PreviewSessionViewModel.CanSaveOrCopyScript):
                    OnPropertyChanged(nameof(CanCopyOrSaveScript));
                    CopyScriptCodeCommand.NotifyCanExecuteChanged();
                    SaveScriptCodeCommand.NotifyCanExecuteChanged();
                    break;
            }
        }

        private void OnMeshPreviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MeshPreviewViewModel.IsGeometryControlsVisible))
            {
                OnPropertyChanged(nameof(CanExportPreviewModel));
                OnPropertyChanged(nameof(CanStartPreviewModelExport));
                ExportPreviewModelCommand.NotifyCanExecuteChanged();
                BatchExportPreviewAnimationsCommand.NotifyCanExecuteChanged();
            }
        }

        private void OnExportPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            var suppressTaskCenterSync = Export.IsApplyingSnapshot;
            switch (e.PropertyName)
            {
                case nameof(ExportViewModel.IsExporting):
                    OnPropertyChanged(nameof(CanStartPreviewModelExport));
                    ExportPreviewModelCommand.NotifyCanExecuteChanged();
                    BatchExportPreviewAnimationsCommand.NotifyCanExecuteChanged();
                    if (Export.IsExporting)
                    {
                        LoadingProgress = Export.ProgressPercent;
                    }
                    if (!suppressTaskCenterSync)
                    {
                        SyncExportToTaskCenter();
                    }
                    break;
                case nameof(ExportViewModel.ProgressPercent):
                    if (Export.IsExporting || Export.Status == ExportOperationStatus.Completed)
                    {
                        LoadingProgress = Export.ProgressPercent;
                    }
                    if (!suppressTaskCenterSync)
                    {
                        SyncExportToTaskCenter();
                    }
                    break;
                case nameof(ExportViewModel.Status):
                case nameof(ExportViewModel.IsBusy):
                case nameof(ExportViewModel.CurrentItemName):
                case nameof(ExportViewModel.StatusText):
                case nameof(ExportViewModel.FailedCount):
                case nameof(ExportViewModel.LastErrorLogPath):
                    if (!suppressTaskCenterSync)
                    {
                        SyncExportToTaskCenter();
                    }
                    break;
            }
        }

        private void OnExportSnapshotApplied()
        {
            if (Export.IsExporting || Export.Status == ExportOperationStatus.Completed)
            {
                LoadingProgress = Export.ProgressPercent;
            }

            SyncExportToTaskCenter();
        }

        private void OnIndexingProgressPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            var suppressTaskCenterSync = IndexingProgress.IsApplyingSnapshot;
            switch (e.PropertyName)
            {
                case nameof(IndexingProgressViewModel.CanPause):
                    IsPauseEnabled = IndexingProgress.CanPause;
                    break;
                case nameof(IndexingProgressViewModel.CanResume):
                    IsResumeEnabled = IndexingProgress.CanResume;
                    break;
                case nameof(IndexingProgressViewModel.CanCancel):
                    IsStopEnabled = IndexingProgress.CanCancel;
                    if (!suppressTaskCenterSync)
                    {
                        SyncIndexingProgressToTaskCenter();
                    }
                    break;
                case nameof(IndexingProgressViewModel.Status):
                case nameof(IndexingProgressViewModel.IsActive):
                case nameof(IndexingProgressViewModel.ProgressPercent):
                case nameof(IndexingProgressViewModel.PrimaryStatusText):
                case nameof(IndexingProgressViewModel.DetailStatusText):
                case nameof(IndexingProgressViewModel.CurrentFileName):
                    if (!suppressTaskCenterSync)
                    {
                        SyncIndexingProgressToTaskCenter();
                    }
                    break;
            }
        }

        private void OnIndexingProgressSnapshotApplied()
        {
            SyncIndexingProgressToTaskCenter();
        }

        private void SyncIndexingProgressToTaskCenter()
        {
            if (_disposed)
            {
                return;
            }

            if (IndexingProgress.IsActive)
            {
                var title = IndexingProgressViewModel.BuildIndexingProgressTitle(IndexingProgress.RawStatus, IndexingProgress.Status);
                var detail = MainWindowPresentationFormatters.ResolveIndexingTaskDetail(IndexingProgress);

                if (_activeIndexingTaskHandle == null)
                {
                    _activeIndexingTaskHandle = TaskCenterService.BeginTrackedTask(
                        TaskCenterCategory.Indexing,
                        title,
                        detail,
                        canCancel: IndexingProgress.CanCancel,
                        onCancelRequested: ExecuteStopIndexing,
                        startImmediately: true);
                    _lastIndexingTaskId = _activeIndexingTaskHandle.TaskId;
                }

                if (IndexingProgress.Status == IndexingStatus.Cancelling)
                {
                    _activeIndexingTaskHandle.MarkCancelling(detail);
                }
                else
                {
                    double? progress = IndexingProgress.IsIndeterminate ? null : IndexingProgress.ProgressPercent;
                    _activeIndexingTaskHandle.ReportProgress(progress, detail, title);
                }

                CancelActiveTaskCommand.NotifyCanExecuteChanged();
                return;
            }

            if (_activeIndexingTaskHandle == null)
            {
                if (!string.IsNullOrEmpty(_lastIndexingTaskId) && IndexingProgress.Status == IndexingStatus.Failed)
                {
                    var updatedReason = !string.IsNullOrWhiteSpace(IndexingProgress.DetailStatusText)
                        ? IndexingProgress.DetailStatusText
                        : IndexingProgress.PrimaryStatusText;
                    TaskCenterService.UpdateTerminalTaskDetails(_lastIndexingTaskId, detail: updatedReason, errorSummary: updatedReason);
                }

                return;
            }

            var handle = _activeIndexingTaskHandle;
            _lastIndexingTaskId = handle.TaskId;
            _activeIndexingTaskHandle = null;

            switch (IndexingProgress.Status)
            {
                case IndexingStatus.Completed:
                    handle.Complete(IndexingProgress.DetailStatusText);
                    break;
                case IndexingStatus.Cancelled:
                    handle.MarkCancelled(IndexingProgress.DetailStatusText);
                    break;
                case IndexingStatus.Failed:
                    handle.Fail(MainWindowPresentationFormatters.ResolveIndexingFailureReason(IndexingProgress));
                    break;
                default:
                    handle.MarkCancelled();
                    break;
            }

            CancelActiveTaskCommand.NotifyCanExecuteChanged();
        }

        private void SyncExportToTaskCenter()
        {
            if (_disposed)
            {
                return;
            }

            var currentGen = Export.ActiveOperationGeneration;
            if (currentGen == 0)
            {
                currentGen = Export.OperationGeneration;
            }

            if (Export.IsGenerationTaskCenterHandledExternally(currentGen))
            {
                return;
            }

            if (Export.Status == ExportOperationStatus.Running)
            {
                var (title, detail) = MainWindowPresentationFormatters.ResolveExportTaskPresentation(Export);

                TaskCenterTaskHandle? activeHandle;
                lock (_exportTaskHandlesLock)
                {
                    _exportTaskHandlesByGeneration.TryGetValue(currentGen, out activeHandle);
                }

                if (activeHandle == null)
                {
                    SupersedeStaleExportTaskHandles(currentGen);
                    var createdHandle = TaskCenterService.BeginOperation(new OperationDescriptor
                    {
                        Category = TaskCenterCategory.Export,
                        Title = title,
                        Detail = detail,
                        OperationKind = "export.ui",
                        RequestGeneration = currentGen,
                        CompletionStrategy = OperationCompletionStrategy.LatestWinsSupersede,
                        CanCancel = true,
                        StartImmediately = true,
                        OnCancelRequested = () => Export.RequestCancel()
                    });

                    var discardCreated = false;
                    lock (_exportTaskHandlesLock)
                    {
                        if (_disposed)
                        {
                            discardCreated = true;
                        }
                        else if (_exportTaskHandlesByGeneration.TryGetValue(currentGen, out var existingHandle))
                        {
                            activeHandle = existingHandle;
                            discardCreated = true;
                        }
                        else
                        {
                            activeHandle = createdHandle;
                            _exportTaskHandlesByGeneration[currentGen] = createdHandle;
                            _lastExportTaskId = createdHandle.TaskId;
                        }
                    }

                    if (discardCreated)
                    {
                        try
                        {
                            createdHandle.MarkCancelled("Superseded by a concurrent export handle.");
                        }
                        finally
                        {
                            createdHandle.Dispose();
                        }
                    }
                }

                if (activeHandle == null)
                {
                    return;
                }

                double? progress = Export.TotalCount > 0 || Export.ProgressPercent > 0
                    ? Export.ProgressPercent
                    : null;
                activeHandle.ReportProgress(progress, detail, title);
                CancelActiveTaskCommand.NotifyCanExecuteChanged();
                return;
            }

            if (Export.Status == ExportOperationStatus.Cancelling)
            {
                List<TaskCenterTaskHandle> cancellingHandles;
                lock (_exportTaskHandlesLock)
                {
                    cancellingHandles = new List<TaskCenterTaskHandle>();
                    if (_exportTaskHandlesByGeneration.TryGetValue(currentGen, out var cancellingHandle))
                    {
                        cancellingHandles.Add(cancellingHandle);
                    }
                    else
                    {
                        foreach (var kvp in _exportTaskHandlesByGeneration)
                        {
                            cancellingHandles.Add(kvp.Value);
                        }
                    }
                }

                for (var i = 0; i < cancellingHandles.Count; i++)
                {
                    cancellingHandles[i].MarkCancelling(Export.StatusText);
                }

                CancelActiveTaskCommand.NotifyCanExecuteChanged();
                return;
            }

            TaskCenterTaskHandle? handle;
            string? lastExportTaskId;
            lock (_exportTaskHandlesLock)
            {
                _exportTaskHandlesByGeneration.Remove(currentGen, out handle);
                if (handle != null)
                {
                    _lastExportTaskId = handle.TaskId;
                }

                lastExportTaskId = _lastExportTaskId;
            }

            if (handle == null)
            {
                if (!string.IsNullOrEmpty(lastExportTaskId))
                {
                    if (Export.Status == ExportOperationStatus.Failed)
                    {
                        TaskCenterService.UpdateTerminalTaskDetails(
                            lastExportTaskId,
                            detail: Export.StatusText,
                            errorSummary: Export.StatusText,
                            diagnosticDetail: Export.LastErrorLogPath);
                    }
                    else if (Export.Status is ExportOperationStatus.Completed or ExportOperationStatus.Cancelled)
                    {
                        TaskCenterService.UpdateTerminalTaskDetails(
                            lastExportTaskId,
                            detail: Export.StatusText,
                            diagnosticDetail: Export.LastErrorLogPath);
                    }
                }

                return;
            }

            try
            {
                switch (Export.Status)
                {
                    case ExportOperationStatus.Completed:
                        handle.Complete(Export.StatusText);
                        break;
                    case ExportOperationStatus.Cancelled:
                        handle.MarkCancelled(Export.StatusText);
                        break;
                    case ExportOperationStatus.Failed:
                        handle.Fail(
                            string.IsNullOrWhiteSpace(Export.StatusText) ? "Export failed." : Export.StatusText,
                            Export.LastErrorLogPath);
                        break;
                    default:
                        handle.MarkCancelled();
                        break;
                }
            }
            finally
            {
                handle.Dispose();
            }

            CancelActiveTaskCommand.NotifyCanExecuteChanged();
        }

        private void SupersedeStaleExportTaskHandles(long activeGeneration)
        {
            List<TaskCenterTaskHandle>? staleHandles = null;
            lock (_exportTaskHandlesLock)
            {
                if (_exportTaskHandlesByGeneration.Count == 0)
                {
                    return;
                }

                List<long>? staleKeys = null;
                foreach (var kvp in _exportTaskHandlesByGeneration)
                {
                    if (kvp.Key != activeGeneration)
                    {
                        staleKeys ??= new List<long>();
                        staleKeys.Add(kvp.Key);
                    }
                }

                if (staleKeys == null)
                {
                    return;
                }

                staleHandles = new List<TaskCenterTaskHandle>(staleKeys.Count);
                for (var i = 0; i < staleKeys.Count; i++)
                {
                    if (_exportTaskHandlesByGeneration.Remove(staleKeys[i], out var staleHandle))
                    {
                        staleHandles.Add(staleHandle);
                    }
                }
            }

            for (var i = 0; i < staleHandles.Count; i++)
            {
                var staleHandle = staleHandles[i];
                try
                {
                    staleHandle.MarkSuperseded("Superseded by a newer export operation.");
                }
                finally
                {
                    staleHandle.Dispose();
                }
            }
        }

        private void OnOptionsPreferredCultureChanged(string culture)
        {
            if (_isSyncingCulture || _disposed)
            {
                return;
            }

            _isSyncingCulture = true;
            try
            {
                Localization.CurrentCultureName = culture;
            }
            finally
            {
                _isSyncingCulture = false;
            }
        }

        private void OnLocalizationCulturePreferenceChanged(string culture)
        {
            if (_isSyncingCulture || _disposed)
            {
                return;
            }

            _isSyncingCulture = true;
            try
            {
                Options.PreferredCulture = culture;
                StatusText = Localization.FormatString("Language.SwitchedStatus", culture);
            }
            finally
            {
                _isSyncingCulture = false;
            }
        }

        private void OnWorkspaceLayoutApplied(WorkspaceLayoutPreset preset)
        {
            if (_disposed || _isApplyingWorkspaceLayout)
            {
                return;
            }

            _isApplyingWorkspaceLayout = true;
            try
            {
                PreviewSession.ActiveRightTab = MainWindowPresentationFormatters.ToRightPanelTab(preset.RightTab);
                PreviewSession.IsInfoExpanded = preset.ShowPreviewInfoBar;
                if (PreviewSession.IsAssemblyExplorerVisible != preset.ShowAssemblyExplorer)
                {
                    PreviewSession.ToggleAssemblyExplorer();
                }

                TaskCenter.IsPanelOpen = preset.ShowTaskCenterPanel;
                Options.DisplayAll = preset.DisplayAll;
                Options.DisplayInfo = preset.DisplayInfo;
                Options.EnablePreview = preset.EnablePreview;
            }
            finally
            {
                _isApplyingWorkspaceLayout = false;
            }
        }

        private void OnTaskCenterPanelOpenChanged(bool isOpen)
        {
            if (_disposed || _isApplyingWorkspaceLayout)
            {
                return;
            }

            WorkspaceLayout.SyncFromExternalViewState(showTaskCenterPanel: isOpen, persist: true);
        }

        private void ExecuteSwitchWorkspaceActivity(WorkspaceActivityKind activity)
        {
            if (_disposed)
            {
                return;
            }

            WorkspaceLayout.SwitchActivity(activity);
            StatusText = Localization.FormatString("Workspace.SwitchedStatus", WorkspaceLayout.ActiveActivityDisplayName);
        }

        private void ExecuteResetWorkspaceLayout()
        {
            if (_disposed)
            {
                return;
            }

            WorkspaceLayout.ResetCurrentLayoutToDefault();
            StatusText = Localization.FormatString("Workspace.ResetStatus", WorkspaceLayout.ActiveActivityDisplayName);
        }

        private void ExecuteResetKeyboardShortcuts()
        {
            if (_disposed)
            {
                return;
            }

            KeyboardShortcuts.ResetToDefaults();
            StatusText = Localization.GetString("Shortcuts.ResetStatus");
        }

        public void SyncWorkspaceTabsToSessionRecovery()
        {
            if (_disposed)
            {
                return;
            }

            var tabsSnapshot = WorkspaceTabs.ExportTabContexts();
            var activeTabId = WorkspaceTabs.ActiveTabId;
            SessionRecoveryService.UpdateCheckpoint(state =>
                WorkspaceTabPersistenceService.ApplyToSessionRecoveryState(state, tabsSnapshot, activeTabId));
        }

        public void ScheduleSyncWorkspaceTabsToSessionRecovery()
        {
            if (_disposed)
            {
                return;
            }

            var tabsSnapshot = WorkspaceTabs.ExportTabContexts();
            var activeTabId = WorkspaceTabs.ActiveTabId;
            SessionRecoveryService.ScheduleCheckpoint(state =>
                WorkspaceTabPersistenceService.ApplyToSessionRecoveryState(state, tabsSnapshot, activeTabId));
        }

        public bool RestoreWorkspaceTabsFromRecoveryState(SessionRecoveryState? state, bool persist = true)
        {
            if (_disposed)
            {
                return false;
            }

            var extracted = WorkspaceTabPersistenceService.ExtractFromSessionRecoveryState(state);
            if (extracted == null)
            {
                return false;
            }

            return WorkspaceTabs.RestoreFromContexts(
                extracted.Value.Tabs,
                extracted.Value.ActiveTabId,
                persist: persist,
                raiseActivatedEvent: true);
        }

        public void SyncPreviewSessionNavigationFromActiveTab()
        {
            SyncPreviewSessionNavigationFromTab(WorkspaceTabs.ActiveTab);
        }

        private void ExecuteOpenNewWorkspaceTab()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.OpenNewWorkspaceTab != null)
            {
                CommandHandlers.OpenNewWorkspaceTab();
                return;
            }

            var tab = WorkspaceTabs.OpenNewTab();
            StatusText = Localization.FormatString("WorkspaceTabs.OpenedStatus", tab.DisplayTitle);
        }

        private void ExecuteDuplicateActiveWorkspaceTab()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.DuplicateActiveWorkspaceTab != null)
            {
                CommandHandlers.DuplicateActiveWorkspaceTab();
                return;
            }

            var duplicated = WorkspaceTabs.DuplicateActiveTab();
            if (duplicated != null)
            {
                StatusText = Localization.FormatString("WorkspaceTabs.OpenedStatus", duplicated.DisplayTitle);
            }
        }

        private void ExecuteOpenSelectedAssetInNewTab()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.OpenSelectedAssetInNewTab != null)
            {
                CommandHandlers.OpenSelectedAssetInNewTab();
                return;
            }

            if (WorkspaceLayout.SelectedLeftTab == WorkspaceLeftTab.SceneHierarchy
                && SceneHierarchy.SelectedNode is { IsPlaceholder: false } selectedNode)
            {
                var sceneContext = MainWindowPresentationFormatters.BuildSceneHierarchyTabContext(
                    selectedNode,
                    SceneHierarchy.ActiveMode,
                    AssetList.SearchText);
                var openedSceneTab = WorkspaceTabs.OpenNewTab(sceneContext);
                StatusText = Localization.FormatString("WorkspaceTabs.OpenedStatus", openedSceneTab.DisplayTitle);
                return;
            }

            var selected = AssetList.PrimarySelectedItem;
            if (selected == null)
            {
                ExecuteOpenNewWorkspaceTab();
                return;
            }

            var context = MainWindowPresentationFormatters.BuildAssetTabContext(
                selected,
                PreviewSession.ActiveRightTab,
                WorkspaceLayout.SelectedLeftTab,
                AssetList.SearchText);

            var tab = WorkspaceTabs.OpenNewTab(context);
            StatusText = Localization.FormatString("WorkspaceTabs.OpenedStatus", tab.DisplayTitle);
        }

        private void ExecuteCloseActiveWorkspaceTab()
        {
            if (_disposed)
            {
                return;
            }

            var active = WorkspaceTabs.ActiveTab;
            if (active == null)
            {
                return;
            }

            if (active.IsPinned)
            {
                StatusText = Localization.GetString("WorkspaceTabs.TabPinnedCannotClose");
                return;
            }

            var closedTitle = active.DisplayTitle;
            if (WorkspaceTabs.CloseActiveTab())
            {
                StatusText = Localization.FormatString("WorkspaceTabs.ClosedStatus", closedTitle);
            }
        }

        private void ExecuteCloseOtherWorkspaceTabs()
        {
            if (_disposed)
            {
                return;
            }

            WorkspaceTabs.CloseOtherTabs();
        }

        private void ExecuteCloseWorkspaceTabsToRight()
        {
            if (_disposed)
            {
                return;
            }

            WorkspaceTabs.CloseTabsToRight();
        }

        private void ExecuteTogglePinActiveWorkspaceTab()
        {
            if (_disposed)
            {
                return;
            }

            WorkspaceTabs.TogglePinActiveTab();
        }

        private void ExecuteActivateNextWorkspaceTab()
        {
            if (_disposed)
            {
                return;
            }

            WorkspaceTabs.ActivateNextTab();
        }

        private void ExecuteActivatePreviousWorkspaceTab()
        {
            if (_disposed)
            {
                return;
            }

            WorkspaceTabs.ActivatePreviousTab();
        }

        private void ExecuteReopenLastClosedWorkspaceTab()
        {
            if (_disposed)
            {
                return;
            }

            var reopened = WorkspaceTabs.ReopenLastClosedTab();
            if (reopened != null)
            {
                StatusText = Localization.FormatString("WorkspaceTabs.ReopenedStatus", reopened.DisplayTitle);
            }
        }

        public void CaptureScene3DViewSettingsToState(WorkspaceTabScene3DState target)
            => MainWindowPresentationFormatters.CaptureScene3DViewSettings(Scene3DPreview, target);

        public void ApplyScene3DViewSettingsFromState(WorkspaceTabScene3DState state, bool includeWalkMode = true)
            => MainWindowPresentationFormatters.ApplyScene3DViewSettings(Scene3DPreview, state, includeWalkMode);

        private void OnBeforeWorkspaceTabDeactivating(WorkspaceTabItemViewModel outgoing)
        {
            if (_disposed || _isSyncingWorkspaceTab)
            {
                return;
            }

            // Snapshot only lightweight context values; never retain decoded bitmaps, meshes, or GPU handles.
            outgoing.ActiveRightTab = ToWorkspaceRightTab(PreviewSession.ActiveRightTab);
            outgoing.ActiveLeftTab = WorkspaceLayout.SelectedLeftTab;
            outgoing.SearchQuery = AssetList.SearchText ?? string.Empty;

            if (outgoing.HasScene3D && Scene3DPreview.IsSceneModeActive && outgoing.Scene3DState != null)
            {
                var updated = outgoing.Scene3DState.Clone();
                CaptureScene3DViewSettingsToState(updated);
                outgoing.Scene3DState = updated;
            }
        }

        private void OnWorkspaceTabsActiveTabChanged(WorkspaceTabSwitchEventArgs e)
        {
            if (_disposed || e.CurrentTab == null)
            {
                return;
            }

            _isSyncingWorkspaceTab = true;
            try
            {
                PreviewSession.ActiveRightTab = ToRightPanelTab(e.CurrentTab.ActiveRightTab);
                AssetList.SearchText = e.CurrentTab.SearchQuery;
                WorkspaceLayout.SyncFromExternalViewState(
                    leftTab: e.CurrentTab.ActiveLeftTab,
                    rightTab: e.CurrentTab.ActiveRightTab,
                    persist: false);
                SyncPreviewSessionNavigationFromTab(e.CurrentTab);
            }
            finally
            {
                _isSyncingWorkspaceTab = false;
            }

            NotifyWorkspaceTabCommandStates();
        }

        private void OnWorkspaceTabsPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_disposed)
            {
                return;
            }

            NotifyWorkspaceTabCommandStates();
        }

        private void NotifyWorkspaceTabCommandStates()
        {
            OnPropertyChanged(nameof(CanNavigateBack));
            OnPropertyChanged(nameof(CanNavigateForward));
            NavigateBackCommand.NotifyCanExecuteChanged();
            NavigateForwardCommand.NotifyCanExecuteChanged();
            OpenNewWorkspaceTabCommand.NotifyCanExecuteChanged();
            DuplicateActiveWorkspaceTabCommand.NotifyCanExecuteChanged();
            OpenSelectedAssetInNewTabCommand.NotifyCanExecuteChanged();
            CloseActiveWorkspaceTabCommand.NotifyCanExecuteChanged();
            CloseOtherWorkspaceTabsCommand.NotifyCanExecuteChanged();
            CloseWorkspaceTabsToRightCommand.NotifyCanExecuteChanged();
            TogglePinActiveWorkspaceTabCommand.NotifyCanExecuteChanged();
            ActivateNextWorkspaceTabCommand.NotifyCanExecuteChanged();
            ActivatePreviousWorkspaceTabCommand.NotifyCanExecuteChanged();
            ReopenLastClosedWorkspaceTabCommand.NotifyCanExecuteChanged();
        }

        private void SyncPreviewSessionNavigationFromTab(WorkspaceTabItemViewModel? tab)
            => MainWindowPresentationFormatters.SyncPreviewNavigationFromTab(PreviewSession, tab);

        internal static AssetNavigationEntry? ToAssetNavigationEntry(WorkspaceTabHistoryEntry? entry)
            => MainWindowPresentationFormatters.ToAssetNavigationEntry(entry);

        internal static WorkspaceRightTab ToWorkspaceRightTab(RightPanelTab tab)
            => MainWindowPresentationFormatters.ToWorkspaceRightTab(tab);

        internal static RightPanelTab ToRightPanelTab(WorkspaceRightTab tab)
            => MainWindowPresentationFormatters.ToRightPanelTab(tab);

        private void OnOptionsEnablePreviewChanged(bool enabled)
        {
            PreviewSession.IsPreviewEnabled = enabled;
        }

        private void OnOptionsDisplayInfoChanged(bool enabled)
        {
            PreviewSession.IsDisplayInfoEnabled = enabled;
        }

        private void OnOptionsSpecifyUnityVersionChanged(string _)
        {
            OnPropertyChanged(nameof(SpecifyUnityVersion));
        }

        private void HandleCommandException(Exception ex)
        {
            StatusText = $"Error: {ex.Message}";
        }

        private async Task ExecuteLoadFileAsync()
        {
            if (CommandHandlers.LoadFileAsync != null)
            {
                await CommandHandlers.LoadFileAsync();
                return;
            }

            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest("Select Game File", allowMultiple: true));
            if (files.Count > 0)
            {
                StatusText = $"Selected {files.Count} file(s) to load.";
            }
        }

        private async Task ExecuteLoadFolderAsync()
        {
            if (CommandHandlers.LoadFolderAsync != null)
            {
                await CommandHandlers.LoadFolderAsync();
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select Game Folder"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                ProjectSession.SetLoadedProject(folder, isLazyMode: true);
                StatusText = $"Indexing folder: {folder}";
            }
        }

        private async Task ExecuteLoadFolderEagerAsync()
        {
            if (CommandHandlers.LoadFolderEagerAsync != null)
            {
                await CommandHandlers.LoadFolderEagerAsync();
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select Game Folder (Full / Scene Hierarchy)"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                ProjectSession.SetLoadedProject(folder, isLazyMode: false);
                StatusText = $"Loading folder: {folder}";
            }
        }

        private async Task ExecuteExtractFileAsync()
        {
            if (CommandHandlers.ExtractFileAsync != null)
            {
                await CommandHandlers.ExtractFileAsync();
                return;
            }

            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest("Select bundle or web file", allowMultiple: true));
            if (files.Count == 0)
            {
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select the save folder"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                StatusText = $"Ready to extract {files.Count} file(s) to {folder}.";
            }
        }

        private async Task ExecuteExtractFolderAsync()
        {
            if (CommandHandlers.ExtractFolderAsync != null)
            {
                await CommandHandlers.ExtractFolderAsync();
                return;
            }

            var sourceFolder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select folder to extract"));
            if (string.IsNullOrWhiteSpace(sourceFolder))
            {
                return;
            }

            var saveFolder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select the save folder"));
            if (!string.IsNullOrWhiteSpace(saveFolder))
            {
                StatusText = $"Ready to extract {sourceFolder} to {saveFolder}.";
            }
        }

        private async Task ExecuteOpenProjectManagerAsync()
        {
            if (!CanOpenProjectManager)
            {
                return;
            }

            var previousProjectId = ProjectSession.SelectedProjectRecord?.Id;
            var previousProjectPath = ProjectSession.ProjectFolderPath;

            IsReturningToProjectManager = true;
            ProjectSession.BeginClosingProject();
            try
            {
                if (CommandHandlers.OpenProjectManagerAsync != null)
                {
                    StatusText = "Returning to Projects...";
                    await CommandHandlers.OpenProjectManagerAsync();
                    return;
                }

                var result = await _dialogService.ShowProjectManagerAsync(previousProjectPath);
                if (result != null)
                {
                    if (!string.IsNullOrWhiteSpace(result.ProjectPath))
                    {
                        ProjectSession.SetLoadedProject(result.ProjectPath, displayName: result.ProjectName, isLazyMode: true);
                    }
                    else if (result.OpenedWithoutProject)
                    {
                        ResetSession();
                    }
                }
                else
                {
                    ReturnToProjectManagerRequested?.Invoke(previousProjectId);
                }
            }
            finally
            {
                if (!_disposed)
                {
                    ProjectSession.CancelClosingProject();
                    IsReturningToProjectManager = false;
                }
            }
        }

        private async Task ExecuteSetProjectRootAsync()
        {
            if (CommandHandlers.SetProjectRootAsync != null)
            {
                await CommandHandlers.SetProjectRootAsync();
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select project root"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                ProjectSession.SetLoadedProject(folder, isLazyMode: ProjectSession.IsLazyMode);
                StatusText = $"Project root set to: {folder}";
            }
        }

        private async Task ExecuteOpenDecryptionSettingsAsync()
        {
            if (CommandHandlers.OpenDecryptionSettingsAsync != null)
            {
                await CommandHandlers.OpenDecryptionSettingsAsync();
                return;
            }

            var ctx = MainWindowPresentationFormatters.BuildDecryptionDialogContext(ProjectSession);
            var result = await _dialogService.ShowDecryptionKeyDialogAsync(ctx);
            if (result?.Action == DecryptionDialogAction.ApplyAndReanalyze)
            {
                StatusText = "Decryption settings updated.";
            }
        }

        private async Task ExecuteShowExportOptionsAsync()
        {
            if (CommandHandlers.ShowExportOptionsAsync != null)
            {
                await CommandHandlers.ShowExportOptionsAsync();
                return;
            }

            var settings = new AppSettings();
            Options.ApplyToSettings(settings);
            if (await _dialogService.ShowExportOptionsAsync(settings))
            {
                StatusText = "Export options updated.";
            }
        }

        private async Task ExecuteClearProjectCacheAsync()
        {
            if (CommandHandlers.ClearProjectCacheAsync != null)
            {
                await CommandHandlers.ClearProjectCacheAsync();
                return;
            }

            if (string.IsNullOrWhiteSpace(ProjectSession.ProjectFolderPath))
            {
                await _dialogService.ShowMessageAsync("Clear project cache", "No loaded project folder was found to clear.");
                return;
            }

            StatusText = $"Cleared project cache for: {ProjectSession.ProjectFolderPath}";
        }

        private Task ExecuteExportAllObjectsSplitAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportAllObjectsSplitAsync, "Exporting all objects (split)...");

        private Task ExecuteExportSelectedObjectsSplitAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportSelectedObjectsSplitAsync, "Exporting selected objects (split)...");

        private Task ExecuteExportSelectedObjectsSplitWithAnimationClipAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportSelectedObjectsSplitWithAnimationClipAsync, "Exporting selected objects (split) + AnimationClips...");

        private Task ExecuteExportSelectedObjectsMergeAsync() =>
            InvokeExportHandlerOrSavePickAsync(CommandHandlers.ExportSelectedObjectsMergeAsync, "Save merged model", "merged.glb");

        private Task ExecuteExportSelectedObjectsMergeWithAnimationClipAsync() =>
            InvokeExportHandlerOrSavePickAsync(CommandHandlers.ExportSelectedObjectsMergeWithAnimationClipAsync, "Save merged model", "merged.glb");

        private Task ExecuteExportSceneGlbAsync() =>
            InvokeExportHandlerOrSavePickAsync(CommandHandlers.ExportSceneGlbAsync, "Export Scene to .glb (Instanced)", "scene.glb");

        private Task ExecuteExportSelectedSubtreeGlbAsync() =>
            InvokeExportHandlerOrSavePickAsync(CommandHandlers.ExportSelectedSubtreeGlbAsync, "Export Subtree to .glb (Instanced)", "subtree.glb");

        private Task ExecuteExportSceneToUnityProjectAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportSceneToUnityProjectAsync, "Exporting scene to Unity project...");

        private Task ExecuteExportSceneToUnityPackageAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportSceneToUnityPackageAsync, "Exporting scene to .unitypackage...");

        private Task ExecuteExportSelectedPrefabToUnityProjectAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportSelectedPrefabToUnityProjectAsync, "Exporting selected prefab to Unity project...");

        private Task ExecuteExportSelectedPrefabToUnityPackageAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportSelectedPrefabToUnityPackageAsync, "Exporting selected prefab to .unitypackage...");

        private Task ExecuteOpenBuildDiffDialogAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.OpenBuildDiffDialogAsync, "Ready to compare builds.");

        private Task ExecuteOpenGlobalSearchDialogAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.OpenGlobalSearchDialogAsync, "Ready for global project search.");

        private Task ExecuteQuerySelectedAssetGraphUsageAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.QuerySelectedAssetGraphUsageAsync, "Ready to query semantic asset usage graph.");

        private Task ExecuteOpenAnimatorGraphDialogAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.OpenAnimatorGraphDialogAsync, "Ready to open interactive Animator Graph.");

        private Task ExecuteExportSelectedAnimationClipMetadataAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.ExportSelectedAnimationClipMetadataAsync, "Ready to export AnimationClip metadata JSON.");

        private Task ExecuteExportCurrentTextureMipChainAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.ExportCurrentTextureMipChainAsync, "Ready to export Texture2D mipmap chain.");

        private Task ExecuteExportCurrentTextureHdrExrAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.ExportCurrentTextureHdrExrAsync, "Ready to export HDR OpenEXR texture.");

        private Task ExecuteExportCurrentTextureHdrTiffAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.ExportCurrentTextureHdrTiffAsync, "Ready to export HDR Float32 TIFF texture.");

        private Task ExecuteExportSelectedSpriteAtlasMetadataAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.ExportSelectedSpriteAtlasMetadataAsync, "Ready to export SpriteAtlas batch and JSON manifest.");

        private Task ExecuteExportLive2DModelsAsync() =>
            InvokeHandlerOrFolderPickStatusAsync(CommandHandlers.ExportLive2DModelsAsync, "Select Live2D Export Folder", "Ready to export Live2D models to: ");

        private Task ExecuteEditSelectedTextAssetCopyAsync() =>
            InvokeHandlerOrFilePickStatusAsync(CommandHandlers.EditSelectedTextAssetCopyAsync, "Select Replacement TextAsset File", "Ready to create verified edited TextAsset copy using: ");

        private Task ExecuteEditSelectedTexture2DCopyAsync() =>
            InvokeHandlerOrFilePickStatusAsync(CommandHandlers.EditSelectedTexture2DCopyAsync, "Select Replacement Texture2D Image", "Ready to create verified edited Texture2D copy using: ");

        private Task ExecuteEditSelectedMonoBehaviourCopyAsync() =>
            InvokeHandlerOrFilePickStatusAsync(CommandHandlers.EditSelectedMonoBehaviourCopyAsync, "Select MonoBehaviour Field Patch File", "Ready to create verified edited MonoBehaviour copy using: ");

        private Task ExecuteEditSelectedMeshCopyAsync() =>
            InvokeHandlerOrFilePickStatusAsync(CommandHandlers.EditSelectedMeshCopyAsync, "Select Replacement GLB/glTF Mesh", "Ready to reimport edited GLB/glTF mesh using: ");

        private Task ExecuteEditSelectedMaterialCopyAsync() =>
            InvokeHandlerOrFilePickStatusAsync(CommandHandlers.EditSelectedMaterialCopyAsync, "Select Material Patch JSON", "Ready to create verified edited Material copy using: ");

        private Task ExecuteEditSelectedAudioClipCopyAsync() =>
            InvokeHandlerOrFilePickStatusAsync(CommandHandlers.EditSelectedAudioClipCopyAsync, "Select Replacement Audio (.wav / .fsb)", "Ready to replace AudioClip copy using: ");

        private Task ExecuteEditSelectedAnimationClipCopyAsync() =>
            InvokeHandlerOrFilePickStatusAsync(CommandHandlers.EditSelectedAnimationClipCopyAsync, "Select Replacement AnimationClip (.anim)", "Ready to replace AnimationClip copy using: ");

        private Task ExecuteLoadExternalTypeTreeSchemaAsync() =>
            InvokeHandlerOrFilePickStatusAsync(CommandHandlers.LoadExternalTypeTreeSchemaAsync, "Select External TypeTree Schema (.tpk / .json)", "Ready to load external TypeTree schema: ");

        private Task ExecuteCreateModPatchPackageAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.CreateModPatchPackageAsync, "Ready to create non-destructive mod patch package.");

        private Task ExecuteApplyModPatchPackageAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.ApplyModPatchPackageAsync, "Ready to apply mod patch package.");

        private Task ExecuteRestoreModPatchPackageAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.RestoreModPatchPackageAsync, "Ready to restore mod patch backup.");

        private Task ExecuteOpenModdingHubAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.OpenModdingHubAsync, "Ready to open Modding Hub & History.");

        private Task ExecuteOpenExternalMiddlewareAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.OpenExternalMiddlewareAsync, "Ready to open External Middleware Browser.");

        private Task ExecuteOpenPluginManagerAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.OpenPluginManagerAsync, "Ready to open Plugin & Extension Manager.");

        private Task ExecuteRunPluginAnalyzerOnSelectedAssetAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.RunPluginAnalyzerOnSelectedAssetAsync, "Ready to run plugin analyzers on selected asset.");

        private Task ExecuteOpenCommandPaletteAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.OpenCommandPaletteAsync, "Ready to open Command Palette.");

        private void ExecuteToggleSelectedAssetBookmark() =>
            InvokeHandlerOrStatus(CommandHandlers.ToggleSelectedAssetBookmark, "Ready to toggle bookmark on selected asset.");

        private void ExecuteSaveCurrentAssetFilter() =>
            InvokeHandlerOrStatus(CommandHandlers.SaveCurrentAssetFilter, "Ready to save current asset filter.");

        private Task ExecuteOpenStructuredInspectorAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.OpenStructuredInspectorAsync, "Ready to open Structured Object & Component Inspector.");

        private Task ExecuteOpenStructuredEditWorkbenchAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.OpenStructuredEditWorkbenchAsync, "Ready to open Structured Edit & Transaction Workbench.");

        private Task ExecuteExportSanitizedDiagnosticReportAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.ExportSanitizedDiagnosticReportAsync, "Ready to export sanitized diagnostic report.");

        private Task ExecuteOpenPerformanceDiagnosticsAsync()
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            if (CommandHandlers.OpenPerformanceDiagnosticsAsync != null)
            {
                return InvokeHandlerOrStatusAsync(
                    CommandHandlers.OpenPerformanceDiagnosticsAsync,
                    LocalizationService.GetString("PerfDiag.ReadyStatus"));
            }

            return _dialogService.OpenPerformanceDiagnosticsAsync(LocalizationService, TaskCenterService);
        }

        private Task ExecuteOpenFullScene3DPreviewAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.OpenFullScene3DPreviewAsync, "Ready to open Full-Scene 3D Preview (Free Camera + Frustum Culling).");

        private Task ExecuteOpenLive2DInteractivePreviewAsync() =>
            InvokeHandlerOrStatusAsync(CommandHandlers.OpenLive2DInteractivePreviewAsync, "Ready to open Interactive Live2D Preview.");

        private async Task InvokeHandlerOrStatusAsync(Func<Task>? handler, string readyStatus)
        {
            if (_disposed)
            {
                return;
            }

            if (handler != null)
            {
                await handler();
                return;
            }

            StatusText = readyStatus;
        }

        private void InvokeHandlerOrStatus(Action? handler, string readyStatus)
        {
            if (_disposed)
            {
                return;
            }

            if (handler != null)
            {
                handler();
                return;
            }

            StatusText = readyStatus;
        }

        private async Task InvokeHandlerOrFilePickStatusAsync(Func<Task>? handler, string title, string statusPrefix)
        {
            if (_disposed)
            {
                return;
            }

            if (handler != null)
            {
                await handler();
                return;
            }

            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest(title));
            if (files.Count > 0)
            {
                StatusText = statusPrefix + files[0];
            }
        }

        private async Task InvokeHandlerOrFolderPickStatusAsync(Func<Task>? handler, string title, string statusPrefix)
        {
            if (_disposed)
            {
                return;
            }

            if (handler != null)
            {
                await handler();
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest(title));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                StatusText = statusPrefix + folder;
            }
        }

        private Task ExecuteExportAllAssetsAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportAllAssetsAsync, "Exporting all assets...");

        private Task ExecuteExportSelectedAssetsAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportSelectedAssetsAsync, "Exporting selected assets...");

        private Task ExecuteExportFilteredAssetsAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportFilteredAssetsAsync, "Exporting filtered assets...");

        private Task ExecuteExportModelGroupFbxAsync() =>
            InvokeExportHandlerOrSavePickAsync(CommandHandlers.ExportModelGroupFbxAsync, "Export Model Group", "model.glb");

        private Task ExecuteExportAnimatorWithSelectedAnimationClipAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportAnimatorWithSelectedAnimationClipAsync, "Exporting Animator + AnimationClips...");

        private Task ExecuteExportAllAssetsRawAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportAllAssetsRawAsync, "Exporting all raw assets...");

        private Task ExecuteExportSelectedAssetsRawAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportSelectedAssetsRawAsync, "Exporting selected raw assets...");

        private Task ExecuteExportFilteredAssetsRawAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportFilteredAssetsRawAsync, "Exporting filtered raw assets...");

        private Task ExecuteExportAllAssetsDumpAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportAllAssetsDumpAsync, "Exporting all asset dumps...");

        private Task ExecuteExportSelectedAssetsDumpAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportSelectedAssetsDumpAsync, "Exporting selected asset dumps...");

        private Task ExecuteExportFilteredAssetsDumpAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportFilteredAssetsDumpAsync, "Exporting filtered asset dumps...");

        private Task ExecuteExportAllAssetsXmlAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportAllAssetsXmlAsync, "Exporting all assets to XML...");

        private Task ExecuteExportSelectedAssetsXmlAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportSelectedAssetsXmlAsync, "Exporting selected assets to XML...");

        private Task ExecuteExportFilteredAssetsXmlAsync() =>
            InvokeExportHandlerOrFolderPickAsync(CommandHandlers.ExportFilteredAssetsXmlAsync, "Exporting filtered assets to XML...");

        private async Task ExecuteExportErrorLogAsync()
        {
            if (CommandHandlers.ExportErrorLogAsync != null)
            {
                await CommandHandlers.ExportErrorLogAsync();
                return;
            }

            var path = await _dialogService.PickSaveFileAsync(new SaveFilePickerRequest("Save error log", "error.log", "log"));
            if (!string.IsNullOrWhiteSpace(path))
            {
                StatusText = $"Exported error log to: {path}";
            }
        }

        private async Task ExecuteExportClassStructuresAsync()
        {
            if (CommandHandlers.ExportClassStructuresAsync != null)
            {
                await CommandHandlers.ExportClassStructuresAsync();
                return;
            }

            if (AssetList.AllAssetClasses.Count == 0)
            {
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select folder to export class structures"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                StatusText = $"Exported class structures to: {folder}";
            }
        }

        private async Task InvokeExportHandlerOrFolderPickAsync(Func<Task>? handler, string statusWhenPicked)
        {
            if (handler != null)
            {
                await handler();
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select the save folder"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                StatusText = statusWhenPicked;
            }
        }

        private async Task InvokeExportHandlerOrSavePickAsync(Func<Task>? handler, string title, string suggestedFileName)
        {
            if (handler != null)
            {
                await handler();
                return;
            }

            var path = await _dialogService.PickSaveFileAsync(new SaveFilePickerRequest(title, suggestedFileName, "fbx"));
            if (!string.IsNullOrWhiteSpace(path))
            {
                StatusText = $"Selected export target: {path}";
            }
        }

        private void ExecuteFilterTypeAll()
        {
            if (CommandHandlers.FilterTypeAll != null)
            {
                CommandHandlers.FilterTypeAll();
                return;
            }

            AssetList.SelectAllClassTypes();
        }

        private void ExecuteToggleFilterType(ClassIDType type)
        {
            if (CommandHandlers.ToggleFilterType != null)
            {
                CommandHandlers.ToggleFilterType(type);
                return;
            }

            AssetList.ToggleClassType(type);
        }

        private void ExecutePauseIndexing()
        {
            _loadingService.PauseIndexing();
            if (IndexingProgress.CanPause)
            {
                IndexingProgress.Pause();
            }
            IsPauseEnabled = false;
            IsResumeEnabled = true;
            StatusText = "Indexing paused.";
            CommandHandlers.PauseIndexing?.Invoke();
        }

        private void ExecuteResumeIndexing()
        {
            _loadingService.ResumeIndexing();
            if (IndexingProgress.CanResume)
            {
                IndexingProgress.Resume();
            }
            IsPauseEnabled = true;
            IsResumeEnabled = false;
            StatusText = "Resuming indexing...";
            CommandHandlers.ResumeIndexing?.Invoke();
        }

        private void ExecuteStopIndexing()
        {
            _loadingService.StopIndexing();
            if (IndexingProgress.CanCancel)
            {
                IndexingProgress.BeginCancelling();
            }
            IsIndexingActive = false;
            IsPauseEnabled = false;
            IsResumeEnabled = false;
            IsStopEnabled = false;
            StatusText = "Stopping/cancelling indexing...";
            CommandHandlers.StopIndexing?.Invoke();
        }

        private void ExecuteSetAssetListViewMode(string? modeKey)
            => AssetList.SetViewMode(MainWindowPresentationFormatters.ParseAssetListViewMode(modeKey));

        private void ExecuteSetGalleryTileSize(string? sizeKey)
            => AssetList.SetGalleryTileSize(MainWindowPresentationFormatters.ParseGalleryTileSize(sizeKey));

        private void ExecuteClearClassFilter()
        {
            if (CommandHandlers.ClearClassFilter != null)
            {
                CommandHandlers.ClearClassFilter();
                return;
            }

            AssetList.ClearClassFilterOverride();
        }

        private async Task ExecuteCopyStatusTextAsync()
        {
            try
            {
                if (await _dialogService.CopyTextToClipboardAsync(StatusText))
                    return;
            }
            catch (Exception ex)
            {
                await _dialogService.ShowErrorAsync(Localization.A11yStatusBar, ex.Message);
                return;
            }

            await _dialogService.ShowErrorAsync(Localization.A11yStatusBar, Localization.GetString("PerfDiag.StatusCopyUnavailable"));
        }

        private async Task ExecuteCopyAssetCellTextAsync()
        {
            if (CommandHandlers.CopyAssetCellTextAsync != null)
            {
                await CommandHandlers.CopyAssetCellTextAsync();
                return;
            }

            var text = AssetList.PrimarySelectedItem?.Name ?? string.Empty;
            if (await _dialogService.CopyTextToClipboardAsync(text))
            {
                StatusText = "Copied asset cell text.";
            }
        }

        private async Task ExecuteCopyAssetPathAsync()
        {
            if (CommandHandlers.CopyAssetPathAsync != null)
            {
                await CommandHandlers.CopyAssetPathAsync();
                return;
            }

            var text = AssetSelectionCoordinator.FormatAssetPathsForClipboard(
                contextItem: null,
                selectedItems: AssetList.SelectedItems,
                fallbackSelectedItem: AssetList.PrimarySelectedItem,
                resolveLazyHandleSourcePath: null,
                out int pathCount);

            if (pathCount == 0 || string.IsNullOrWhiteSpace(text))
            {
                StatusText = "Asset path is unavailable.";
                return;
            }

            if (await _dialogService.CopyTextToClipboardAsync(text))
            {
                StatusText = pathCount == 1
                    ? $"Copied asset path: {text}"
                    : $"Copied {pathCount} asset paths.";
            }
        }

        private void ExecuteGoToSceneHierarchy()
        {
            if (CommandHandlers.GoToSceneHierarchy != null)
            {
                CommandHandlers.GoToSceneHierarchy();
                return;
            }

            if (!SceneHierarchy.TryNavigateToAssetNode(AssetList.PrimarySelectedItem))
            {
                StatusText = SceneHierarchy.SearchStatusText;
            }
        }

        private async Task ExecuteShowOriginalFileAsync()
        {
            if (CommandHandlers.ShowOriginalFileAsync != null)
            {
                await CommandHandlers.ShowOriginalFileAsync();
                return;
            }

            var path = AssetList.PrimarySelectedItem?.SourceFile?.originalPath
                ?? AssetList.PrimarySelectedItem?.Handle?.OriginalPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                await _dialogService.RevealFileInExplorerAsync(path);
            }
        }

        private void ExecuteShowClassInstances()
        {
            CommandHandlers.ShowClassInstances?.Invoke();
        }

        private void ExecuteSetTextAssetDisplayMode(TextAssetDisplayMode mode)
        {
            if (CommandHandlers.SetTextAssetDisplayMode != null)
            {
                CommandHandlers.SetTextAssetDisplayMode(mode);
                return;
            }

            PreviewSession.SetDialogueDisplayMode(mode);
        }

        private void ExecuteToggleAnimationPlayPause()
        {
            if (CommandHandlers.ToggleAnimationPlayPause != null)
            {
                CommandHandlers.ToggleAnimationPlayPause();
                return;
            }

            MeshPreview.TogglePlayPause();
        }

        private void ExecuteStopAnimation()
        {
            if (CommandHandlers.StopAnimation != null)
            {
                CommandHandlers.StopAnimation();
                return;
            }

            if (MeshPreview.IsAnimationLoaded)
            {
                MeshPreview.Pause();
                MeshPreview.Seek(0.0);
            }
        }

        private void ExecuteRestartAnimation()
        {
            if (CommandHandlers.RestartAnimation != null)
            {
                CommandHandlers.RestartAnimation();
                return;
            }

            MeshPreview.Restart();
        }

        private void ExecuteStepPreviousAnimationFrame()
        {
            if (CommandHandlers.StepPreviousAnimationFrame != null)
            {
                CommandHandlers.StepPreviousAnimationFrame();
                return;
            }

            if (MeshPreview.TotalFrames > 0)
            {
                MeshPreview.Pause();
                var prev = MainWindowPresentationFormatters.ComputeSteppedAnimationFrame(
                    MeshPreview.CurrentFrame,
                    MeshPreview.TotalFrames,
                    delta: -1,
                    MeshPreview.IsLooping);
                MeshPreview.SeekFrame(prev, MeshPreview.TotalFrames);
            }
        }

        private void ExecuteStepNextAnimationFrame()
        {
            if (CommandHandlers.StepNextAnimationFrame != null)
            {
                CommandHandlers.StepNextAnimationFrame();
                return;
            }

            if (MeshPreview.TotalFrames > 0)
            {
                MeshPreview.Pause();
                var next = MainWindowPresentationFormatters.ComputeSteppedAnimationFrame(
                    MeshPreview.CurrentFrame,
                    MeshPreview.TotalFrames,
                    delta: 1,
                    MeshPreview.IsLooping);
                MeshPreview.SeekFrame(next, MeshPreview.TotalFrames);
            }
        }

        private void ExecuteResetBlendShapes()
        {
            if (CommandHandlers.ResetBlendShapes != null)
            {
                CommandHandlers.ResetBlendShapes();
                return;
            }

            MeshPreview.ResetAllBlendShapeValuesSilently(toDefaultWeights: false);
        }

        private void ExecuteResetMeshView()
        {
            MeshPreview.ViewPreset = MeshPreviewViewPreset.Auto;
            CommandHandlers.ResetMeshView?.Invoke();
        }

        private void ExecuteRotateMeshLeft() => CommandHandlers.RotateMeshLeft?.Invoke();

        private void ExecuteRotateMeshRight() => CommandHandlers.RotateMeshRight?.Invoke();

        private void ExecuteRotateMeshUp() => CommandHandlers.RotateMeshUp?.Invoke();

        private void ExecuteRotateMeshDown() => CommandHandlers.RotateMeshDown?.Invoke();

        private void ExecuteResetMeshMaterialColor()
        {
            if (CommandHandlers.ResetMeshMaterialColor != null)
            {
                CommandHandlers.ResetMeshMaterialColor();
                return;
            }

            var slot = MeshPreview.SelectedMaterialSlot;
            if (slot != null)
            {
                slot.CurrentColor = new global::OpenTK.Mathematics.Vector4(
                    slot.BaseColor.X,
                    slot.BaseColor.Y,
                    slot.BaseColor.Z,
                    slot.CurrentColor.W);
            }
        }

        private async Task ExecuteExportPreviewModelAsync()
        {
            if (CommandHandlers.ExportPreviewModelAsync != null)
            {
                await CommandHandlers.ExportPreviewModelAsync();
                return;
            }

            if (!CanExportPreviewModel)
            {
                return;
            }

            var suggestedFileName = MainWindowPresentationFormatters.BuildSuggestedModelExportFileName(MeshPreview, PreviewSession);
            var path = await _dialogService.PickSaveFileAsync(new SaveFilePickerRequest("Export Model", suggestedFileName, "glb"));
            if (!string.IsNullOrWhiteSpace(path))
            {
                StatusText = $"Selected export target: {path}";
            }
        }

        private async Task ExecuteBatchExportPreviewAnimationsAsync()
        {
            if (CommandHandlers.BatchExportPreviewAnimationsAsync != null)
            {
                await CommandHandlers.BatchExportPreviewAnimationsAsync();
                return;
            }

            if (!CanExportPreviewModel)
            {
                return;
            }

            var suggestedFileName = MainWindowPresentationFormatters.BuildSuggestedModelExportFileName(MeshPreview, PreviewSession);
            var path = await _dialogService.PickSaveFileAsync(new SaveFilePickerRequest("Batch Export Animations", suggestedFileName, "glb"));
            if (!string.IsNullOrWhiteSpace(path))
            {
                StatusText = $"Selected batch export target: {path}";
            }
        }

        private void ExecuteSetReferencesTypeFilter(string? filterKey)
            => PreviewSession.SetReferencesTypeFilter(MainWindowPresentationFormatters.ParseReferencesTypeFilter(filterKey));

        private async Task ExecuteExportLinkedAssetsAsync()
        {
            if (CommandHandlers.ExportLinkedAssetsAsync != null)
            {
                await CommandHandlers.ExportLinkedAssetsAsync();
            }
        }

        private async Task ExecuteNavigateToReferencedAssetAsync(AssetReferenceItem? target)
        {
            if (target == null || !target.IsNavigable || _disposed)
            {
                return;
            }

            if (CommandHandlers.NavigateToReferencedAssetAsync != null)
            {
                await CommandHandlers.NavigateToReferencedAssetAsync(target);
                return;
            }

            PreviewSession.RecordNavigation(AssetNavigationEntry.FromReferenceItem(target));
            PreviewSession.ActiveRightTab = RightPanelTab.Preview;
            StatusText = $"Navigating to {target.TypeName}: {target.Name}";
        }

        private async Task ExecuteCopyMonoBehaviourJsonAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.CopyMonoBehaviourJsonAsync != null)
            {
                await CommandHandlers.CopyMonoBehaviourJsonAsync();
                return;
            }

            var json = PreviewSession.MonoBehaviourFullJsonText;
            if (string.IsNullOrEmpty(json) && PreviewSession.HasDeferredMonoBehaviourJson)
            {
                var materialized = await PreviewSession.EnsureMonoBehaviourJsonMaterializedAsync();
                json = materialized.FullText;
            }

            if (!string.IsNullOrEmpty(json) && await _dialogService.CopyTextToClipboardAsync(json))
            {
                StatusText = "Copied MonoBehaviour JSON to clipboard.";
            }
        }

        private async Task ExecuteNavigateToPPtrAsync(AssetReferenceItem? target)
        {
            if (target == null || !target.IsNavigable || _disposed)
            {
                return;
            }

            if (CommandHandlers.NavigateToPPtrAsync != null)
            {
                await CommandHandlers.NavigateToPPtrAsync(target);
                return;
            }

            await ExecuteNavigateToReferencedAssetAsync(target);
        }

        private async Task ExecuteNavigateToInspectorTargetAsync(AssetReferenceItem? target)
        {
            if (target == null || !target.IsNavigable || _disposed)
            {
                return;
            }

            if (CommandHandlers.NavigateToInspectorTargetAsync != null)
            {
                await CommandHandlers.NavigateToInspectorTargetAsync(target);
                return;
            }

            await ExecuteNavigateToReferencedAssetAsync(target);
        }

        private async Task ExecuteNavigateBackAsync()
        {
            if (_disposed || !CanNavigateBack)
            {
                return;
            }

            if (CommandHandlers.NavigateBackAsync != null)
            {
                await CommandHandlers.NavigateBackAsync();
                return;
            }

            if (WorkspaceTabs.TryNavigateBackOnActiveTab(out var tabEntry) && tabEntry != null)
            {
                SyncPreviewSessionNavigationFromActiveTab();
                NotifyWorkspaceTabCommandStates();
                StatusText = $"Navigated back to {tabEntry.TypeName}: {tabEntry.Name}";
                return;
            }

            if (PreviewSession.TryNavigateBack(out var entry) && entry != null)
            {
                StatusText = $"Navigated back to {entry.TypeName}: {entry.Name}";
            }
        }

        private async Task ExecuteNavigateForwardAsync()
        {
            if (_disposed || !CanNavigateForward)
            {
                return;
            }

            if (CommandHandlers.NavigateForwardAsync != null)
            {
                await CommandHandlers.NavigateForwardAsync();
                return;
            }

            if (WorkspaceTabs.TryNavigateForwardOnActiveTab(out var tabEntry) && tabEntry != null)
            {
                SyncPreviewSessionNavigationFromActiveTab();
                NotifyWorkspaceTabCommandStates();
                StatusText = $"Navigated forward to {tabEntry.TypeName}: {tabEntry.Name}";
                return;
            }

            if (PreviewSession.TryNavigateForward(out var entry) && entry != null)
            {
                StatusText = $"Navigated forward to {entry.TypeName}: {entry.Name}";
            }
        }

        private async Task ExecuteViewSelectedScriptAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.ViewSelectedScriptAsync != null)
            {
                await CommandHandlers.ViewSelectedScriptAsync();
                return;
            }

            PreviewSession.ActiveRightTab = RightPanelTab.Script;
            StatusText = "Switched to Script tab.";
        }

        private async Task ExecuteCopyScriptCodeAsync()
        {
            if (_disposed || !CanCopyOrSaveScript)
            {
                return;
            }

            if (CommandHandlers.CopyScriptCodeAsync != null)
            {
                await CommandHandlers.CopyScriptCodeAsync();
                return;
            }

            var code = PreviewSession.ScriptFullSourceCode;
            if (!string.IsNullOrEmpty(code) && await _dialogService.CopyTextToClipboardAsync(code))
            {
                StatusText = "Copied C# source to clipboard.";
            }
        }

        private async Task ExecuteSaveScriptCodeAsync()
        {
            if (_disposed || !CanCopyOrSaveScript)
            {
                return;
            }

            if (CommandHandlers.SaveScriptCodeAsync != null)
            {
                await CommandHandlers.SaveScriptCodeAsync();
                return;
            }

            var suggestedFileName = MainWindowPresentationFormatters.BuildSuggestedScriptExportFileName(PreviewSession);
            var path = await _dialogService.PickSaveFileAsync(new SaveFilePickerRequest("Save C# Script", suggestedFileName, "cs"));
            if (!string.IsNullOrWhiteSpace(path))
            {
                StatusText = $"Selected script output: {path}";
            }
        }

        private Task ExecuteExportGhidraScriptAsync() =>
            InvokeHandlerOrFolderPickStatusAsync(CommandHandlers.ExportGhidraScriptAsync, "Select Ghidra Export Folder", "Ready to export Ghidra symbols to: ");

        private Task ExecuteSelectScriptsFolderAsync() =>
            InvokeHandlerOrFolderPickStatusAsync(CommandHandlers.SelectScriptsFolderAsync, "Select Managed or Il2CppDumper Folder", "Scripts folder set to: ");

        private Task ExecuteExportCSharpProjectAsync() =>
            InvokeHandlerOrFolderPickStatusAsync(CommandHandlers.ExportCSharpProjectAsync, "Select Output Folder for C# Script Project (.sln/.csproj)", "Ready to export C# script project to: ");

        private async Task ExecuteAuditIl2CppMetadataAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.AuditIl2CppMetadataAsync != null)
            {
                await CommandHandlers.AuditIl2CppMetadataAsync();
                return;
            }

            PreviewSession.ActiveRightTab = RightPanelTab.Script;
            StatusText = "Ready to audit IL2CPP metadata.";
        }

        private void ExecuteToggleAssemblyExplorer()
        {
            if (_disposed)
            {
                return;
            }

            PreviewSession.ToggleAssemblyExplorer();
        }

        private async Task ExecuteSelectAssemblyExplorerTypeAsync(AssemblyTypeEntry? entry)
        {
            if (_disposed || entry == null)
            {
                return;
            }

            if (CommandHandlers.SelectAssemblyExplorerTypeAsync != null)
            {
                await CommandHandlers.SelectAssemblyExplorerTypeAsync(entry);
                return;
            }

            PreviewSession.SelectedAssemblyType = entry;
            StatusText = $"Selected script type: {entry.FullName}";
        }

        private async Task ExecuteNavigateToScriptUsageAsync(ScriptUsageItem? usage)
        {
            if (_disposed || usage == null || !usage.IsNavigable)
            {
                return;
            }

            if (CommandHandlers.NavigateToScriptUsageAsync != null)
            {
                await CommandHandlers.NavigateToScriptUsageAsync(usage);
                return;
            }

            await ExecuteNavigateToReferencedAssetAsync(usage.ToAssetReferenceItem());
        }

        private async Task ExecuteVideoPlayPauseAsync()
        {
            if (CommandHandlers.VideoPlayPauseAsync != null)
            {
                await CommandHandlers.VideoPlayPauseAsync();
                return;
            }

            if (MediaPlayback.IsPlaying)
            {
                MediaPlayback.SetPaused();
            }
            else if (MediaPlayback.IsVideoActive)
            {
                MediaPlayback.SetPlaying();
            }
        }

        private async Task ExecuteVideoStopAsync()
        {
            if (CommandHandlers.VideoStopAsync != null)
            {
                await CommandHandlers.VideoStopAsync();
                return;
            }

            if (MediaPlayback.IsVideoActive)
            {
                MediaPlayback.SetStopped();
            }
        }

        private async Task ExecuteVideoExportAsync()
        {
            if (CommandHandlers.VideoExportAsync != null)
            {
                await CommandHandlers.VideoExportAsync();
                return;
            }

            if (!MediaPlayback.IsVideoActive)
            {
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select the save folder"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                StatusText = $"Ready to export video to: {folder}";
            }
        }

        private async Task ExecuteAudioPlayPauseAsync()
        {
            if (CommandHandlers.AudioPlayPauseAsync != null)
            {
                await CommandHandlers.AudioPlayPauseAsync();
                return;
            }

            if (MediaPlayback.IsPlaying)
            {
                MediaPlayback.SetPaused();
            }
            else if (MediaPlayback.IsAudioActive)
            {
                MediaPlayback.SetPlaying();
            }
        }

        private async Task ExecuteAudioPlayAsync()
        {
            if (CommandHandlers.AudioPlayAsync != null)
            {
                await CommandHandlers.AudioPlayAsync();
                return;
            }

            if (MediaPlayback.IsAudioActive)
            {
                MediaPlayback.SetPlaying();
            }
        }

        private void ExecuteAudioPause()
        {
            if (CommandHandlers.AudioPause != null)
            {
                CommandHandlers.AudioPause();
                return;
            }

            if (!MediaPlayback.IsAudioActive)
            {
                return;
            }

            if (MediaPlayback.IsPlaying)
            {
                MediaPlayback.SetPaused();
            }
            else if (MediaPlayback.IsPaused)
            {
                MediaPlayback.SetPlaying();
            }
        }

        private void ExecuteAudioStop()
        {
            if (CommandHandlers.AudioStop != null)
            {
                CommandHandlers.AudioStop();
                return;
            }

            if (MediaPlayback.IsAudioActive)
            {
                MediaPlayback.SetStopped();
            }
        }

        private void ExecuteCycleWireframeMode()
        {
            var mode = MeshPreview.ToggleWireframe();
            CommandHandlers.WireframeModeChanged?.Invoke(mode);
        }

        private void ExecuteToggleShadeMode()
        {
            var mode = MeshPreview.ToggleShadeMode();
            CommandHandlers.ShadeModeChanged?.Invoke(mode);
        }

        private void ExecuteToggleNormalMode()
        {
            MeshPreview.ToggleNormals();
            CommandHandlers.NormalModeChanged?.Invoke(MeshPreview.NormalMode);
        }

        private void ExecuteToggleShowSkeleton()
        {
            var visible = MeshPreview.ToggleShowSkeleton();
            CommandHandlers.ShowSkeletonChanged?.Invoke(visible);
        }

        private void ExecuteToggleTextureChannel(PreviewChannelMask channel)
        {
            PreviewSession.ToggleChannel(channel);
            CommandHandlers.TextureChannelToggled?.Invoke(channel);
        }

        public void ResetSession(bool keepSavedProjects = true)
        {
            _loadingService.StopIndexing();
            AssetList.Reset();
            IndexingProgress.Reset();
            PreviewSession.Reset();
            PreviewSession.IsPreviewEnabled = Options.EnablePreview;
            PreviewSession.IsDisplayInfoEnabled = Options.DisplayInfo;
            MeshPreview.Reset();
            Scene3DPreview.ClearScene(clearProjectCameras: true);
            Live2DPreview.IsActive = false;
            UiCanvasPreview.Clear();
            ParticleSystemPreview.Clear();
            Export.Reset();
            SceneHierarchy.Reset();
            ProjectSession.ResetSession(keepSavedProjects);
            MediaPlayback.Reset();
            WorkspaceTabs.ResetToSingleDefaultTab(persist: false, clearClosedHistory: true);
            StatusText = "Ready";
            LoadingProgress = 0;
            IsIndexingActive = false;
            IsPauseEnabled = false;
            IsResumeEnabled = false;
            IsStopEnabled = false;
            IsReturningToProjectManager = false;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            IndexingProgress.PropertyChanged -= OnIndexingProgressPropertyChanged;
            IndexingProgress.SnapshotApplied -= OnIndexingProgressSnapshotApplied;
            PreviewSession.PropertyChanged -= OnPreviewSessionPropertyChanged;
            MeshPreview.PropertyChanged -= OnMeshPreviewPropertyChanged;
            Export.PropertyChanged -= OnExportPropertyChanged;
            Export.SnapshotApplied -= OnExportSnapshotApplied;
            Options.EnablePreviewChanged -= OnOptionsEnablePreviewChanged;
            Options.DisplayInfoChanged -= OnOptionsDisplayInfoChanged;
            Options.SpecifyUnityVersionChanged -= OnOptionsSpecifyUnityVersionChanged;
            Options.PreferredCultureChanged -= OnOptionsPreferredCultureChanged;
            Graphics.Dispose();
            Localization.CulturePreferenceChanged -= OnLocalizationCulturePreferenceChanged;
            WorkspaceLayout.LayoutApplied -= OnWorkspaceLayoutApplied;
            WorkspaceTabs.BeforeActiveTabDeactivating -= OnBeforeWorkspaceTabDeactivating;
            WorkspaceTabs.ActiveTabChanged -= OnWorkspaceTabsActiveTabChanged;
            WorkspaceTabs.PropertyChanged -= OnWorkspaceTabsPropertyChanged;
            TaskCenter.PanelOpenChanged -= OnTaskCenterPanelOpenChanged;
            TaskCenter.CopyToClipboardAsync = null;
            TaskCenter.Dispose();
            var activeIndexingTaskHandle = _activeIndexingTaskHandle;
            _activeIndexingTaskHandle = null;
            if (activeIndexingTaskHandle != null)
            {
                try
                {
                    activeIndexingTaskHandle.MarkCancelled("Session closed.");
                }
                finally
                {
                    activeIndexingTaskHandle.Dispose();
                }
            }

            List<TaskCenterTaskHandle>? remainingHandles = null;
            lock (_exportTaskHandlesLock)
            {
                if (_exportTaskHandlesByGeneration.Count > 0)
                {
                    remainingHandles = new List<TaskCenterTaskHandle>(_exportTaskHandlesByGeneration.Values);
                    _exportTaskHandlesByGeneration.Clear();
                }

                _lastExportTaskId = null;
            }

            if (remainingHandles != null)
            {
                for (var i = 0; i < remainingHandles.Count; i++)
                {
                    try
                    {
                        remainingHandles[i].MarkCancelled("Session closed.");
                    }
                    finally
                    {
                        remainingHandles[i].Dispose();
                    }
                }
            }
            _lastIndexingTaskId = null;
            SessionRecovery.RestoreWorkspaceHandlerAsync = null;
            CommandHandlers.Clear();
            SessionRecoveryService.FlushPendingCheckpoint();
            _loadingService.StopIndexing();
            if (_ownsLoadingService)
            {
                _loadingService.Dispose();
            }
            PreviewSession.Dispose();
            Export.Dispose();
            SessionRecovery.Dispose();
            WorkspaceTabs.Dispose();
            WorkspaceLayout.Dispose();
            Scene3DPreview.ActiveSourceChanged -= ProjectSession.SetActiveSceneSource;
            Scene3DPreview.DetachEffectsLocalization();
            Localization.Dispose();
            if (_ownsTaskCenterService)
            {
                TaskCenterService.Dispose();
            }
            AssetList.Reset();
            if (_ownsAssetList)
            {
                AssetList.Dispose();
            }
            IndexingProgress.Reset();
            MeshPreview.Reset();
            Scene3DPreview.ClearScene(clearProjectCameras: true);
            Live2DPreview.Dispose();
            UiCanvasPreview.Dispose();
            ParticleSystemPreview.Dispose();
            SceneHierarchy.ClearHandlers();
            SceneHierarchy.Reset();
            if (_ownsSceneHierarchy)
            {
                SceneHierarchy.Dispose();
            }
            ProjectSession.ResetSession();
            MediaPlayback.Reset();
            if (_ownsUpdateState)
            {
                UpdateState.Dispose();
            }
            StatusText = "Ready";
            LoadingProgress = 0;
            IsIndexingActive = false;
            IsPauseEnabled = false;
            IsResumeEnabled = false;
            IsStopEnabled = false;
            _isReturningToProjectManager = false;
            OnPropertyChanged(nameof(IsReturningToProjectManager));
            OnPropertyChanged(nameof(CanOpenProjectManager));
            OnPropertyChanged(nameof(CanExportPreviewModel));
            OnPropertyChanged(nameof(CanStartPreviewModelExport));
            OnPropertyChanged(nameof(CanNavigateToSelectedReference));
            OnPropertyChanged(nameof(CanNavigateBack));
            OnPropertyChanged(nameof(CanNavigateForward));
            OnPropertyChanged(nameof(CanCopyOrSaveScript));
            OpenProjectManagerCommand.NotifyCanExecuteChanged();
            ExportPreviewModelCommand.NotifyCanExecuteChanged();
            BatchExportPreviewAnimationsCommand.NotifyCanExecuteChanged();
            NavigateToSelectedReferenceCommand.NotifyCanExecuteChanged();
            NavigateToReferencedAssetCommand.NotifyCanExecuteChanged();
            ExportLinkedAssetsCommand.NotifyCanExecuteChanged();
            NavigateToPPtrCommand.NotifyCanExecuteChanged();
            NavigateToInspectorTargetCommand.NotifyCanExecuteChanged();
            NavigateBackCommand.NotifyCanExecuteChanged();
            NavigateForwardCommand.NotifyCanExecuteChanged();
            ViewSelectedScriptCommand.NotifyCanExecuteChanged();
            CopyScriptCodeCommand.NotifyCanExecuteChanged();
            SaveScriptCodeCommand.NotifyCanExecuteChanged();
            ExportGhidraScriptCommand.NotifyCanExecuteChanged();
            SelectScriptsFolderCommand.NotifyCanExecuteChanged();
            ExportCSharpProjectCommand.NotifyCanExecuteChanged();
            AuditIl2CppMetadataCommand.NotifyCanExecuteChanged();
            ToggleAssemblyExplorerCommand.NotifyCanExecuteChanged();
            SelectAssemblyExplorerTypeCommand.NotifyCanExecuteChanged();
            NavigateToScriptUsageCommand.NotifyCanExecuteChanged();
            OpenBuildDiffDialogCommand.NotifyCanExecuteChanged();
            OpenGlobalSearchDialogCommand.NotifyCanExecuteChanged();
            QuerySelectedAssetGraphUsageCommand.NotifyCanExecuteChanged();
            OpenModdingHubCommand.NotifyCanExecuteChanged();
            OpenExternalMiddlewareCommand.NotifyCanExecuteChanged();
            OpenPluginManagerCommand.NotifyCanExecuteChanged();
            RunPluginAnalyzerOnSelectedAssetCommand.NotifyCanExecuteChanged();
            OpenCommandPaletteCommand.NotifyCanExecuteChanged();
            ToggleSelectedAssetBookmarkCommand.NotifyCanExecuteChanged();
            SaveCurrentAssetFilterCommand.NotifyCanExecuteChanged();
            OpenStructuredInspectorCommand.NotifyCanExecuteChanged();
            OpenStructuredEditWorkbenchCommand.NotifyCanExecuteChanged();
            ExportSanitizedDiagnosticReportCommand.NotifyCanExecuteChanged();
            OpenPerformanceDiagnosticsCommand.NotifyCanExecuteChanged();
            CheckForUpdatesCommand.NotifyCanExecuteChanged();
            ShowAboutDialogCommand.NotifyCanExecuteChanged();
            ToggleTaskCenterCommand.NotifyCanExecuteChanged();
            SwitchWorkspaceActivityCommand.NotifyCanExecuteChanged();
            ResetWorkspaceLayoutCommand.NotifyCanExecuteChanged();
            CancelActiveTaskCommand.NotifyCanExecuteChanged();
            ResetKeyboardShortcutsCommand.NotifyCanExecuteChanged();
            OpenNewWorkspaceTabCommand.NotifyCanExecuteChanged();
            DuplicateActiveWorkspaceTabCommand.NotifyCanExecuteChanged();
            OpenSelectedAssetInNewTabCommand.NotifyCanExecuteChanged();
            CloseActiveWorkspaceTabCommand.NotifyCanExecuteChanged();
            CloseOtherWorkspaceTabsCommand.NotifyCanExecuteChanged();
            CloseWorkspaceTabsToRightCommand.NotifyCanExecuteChanged();
            TogglePinActiveWorkspaceTabCommand.NotifyCanExecuteChanged();
            ActivateNextWorkspaceTabCommand.NotifyCanExecuteChanged();
            ActivatePreviousWorkspaceTabCommand.NotifyCanExecuteChanged();
            ReopenLastClosedWorkspaceTabCommand.NotifyCanExecuteChanged();
        }

        private async Task ExecuteCheckForUpdatesAsync()
        {
            if (CommandHandlers.CheckForUpdatesAsync != null)
            {
                await CommandHandlers.CheckForUpdatesAsync().ConfigureAwait(false);
                return;
            }

            await UpdateState.OpenUpdateDialogCommand.ExecuteAsync().ConfigureAwait(false);
        }

        private async Task ExecuteShowAboutDialogAsync()
        {
            if (CommandHandlers.ShowAboutDialogAsync != null)
            {
                await CommandHandlers.ShowAboutDialogAsync().ConfigureAwait(false);
                return;
            }

            await _dialogService.ShowMessageAsync(
                "About AssetStudio",
                MainWindowPresentationFormatters.BuildAboutMessage()).ConfigureAwait(false);
        }
    }
}
