using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Analysis;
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
        private readonly bool _ownsUpdateState;
        private readonly bool _ownsTaskCenterService;
        private TaskCenterTaskHandle? _activeIndexingTaskHandle;
        private TaskCenterTaskHandle? _activeExportTaskHandle;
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
        {
            var effectiveDispatch = dispatchToUi ?? (static action => action());
            _loadingService = loadingService ?? new AssetLoadingService();
            _dialogService = dialogService ?? NoOpDialogService.Instance;
            _ownsUpdateState = updateState == null;
            _ownsTaskCenterService = taskCenterService == null;

            AssetList = assetList ?? new AssetListViewModel(effectiveDispatch);
            IndexingProgress = indexingProgress ?? new IndexingProgressViewModel();
            PreviewSession = previewSession ?? new PreviewSessionViewModel(effectiveDispatch);
            MeshPreview = meshPreview ?? new MeshPreviewViewModel(effectiveDispatch);
            Scene3DPreview = new Scene3DPreviewViewModel();
            Live2DPreview = new Live2DPreviewViewModel();
            UiCanvasPreview = new UiCanvasPreviewViewModel();
            ParticleSystemPreview = new ParticleSystemPreviewViewModel();
            Export = export ?? new ExportViewModel(effectiveDispatch);
            SceneHierarchy = sceneHierarchy ?? new SceneHierarchyViewModel(effectiveDispatch);
            ProjectSession = projectSession ?? new ProjectSessionViewModel(effectiveDispatch);
            MediaPlayback = mediaPlayback ?? new MediaPlaybackViewModel(effectiveDispatch);
            Options = options ?? new WindowOptionsViewModel();
            UpdateState = updateState ?? new AppUpdateViewModel();
            UnexpectedErrors = unexpectedErrors ?? new UnexpectedErrorViewModel(UnexpectedErrorEnvironment.Current(), Array.Empty<string>());
            UnreadableFiles = new UnreadableFilesViewModel();
            CommandHandlers = new MainWindowCommandHandlers();

            var effectiveProductivityStore = productivityStore ?? WorkspaceProductivityStore.Shared;
            LocalizationService = localizationService ?? new LocalizationService(Options.PreferredCulture);
            KeyboardShortcuts = keyboardShortcuts ?? new KeyboardShortcutRegistry();
            Localization = new LocalizationViewModel(LocalizationService, KeyboardShortcuts);
            WorkspaceLayout = new WorkspaceLayoutViewModel(effectiveProductivityStore, LocalizationService);
            WorkspaceTabs = workspaceTabs ?? new WorkspaceTabsViewModel(effectiveProductivityStore, LocalizationService);
            TaskCenterService = taskCenterService ?? new TaskCenterService();
            TaskCenter = new TaskCenterViewModel(TaskCenterService, LocalizationService, effectiveDispatch);
            TaskCenter.CopyToClipboardAsync = text => _dialogService.CopyTextToClipboardAsync(text);
            SessionRecoveryService = sessionRecoveryService ?? SessionRecoveryService.Shared;
            SessionRecovery = new SessionRecoveryViewModel(SessionRecoveryService, LocalizationService);

            PreviewSession.IsPreviewEnabled = Options.EnablePreview;
            PreviewSession.IsDisplayInfoEnabled = Options.DisplayInfo;

            IndexingProgress.PropertyChanged += OnIndexingProgressPropertyChanged;
            PreviewSession.PropertyChanged += OnPreviewSessionPropertyChanged;
            MeshPreview.PropertyChanged += OnMeshPreviewPropertyChanged;
            Export.PropertyChanged += OnExportPropertyChanged;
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

            ClearClassFilterCommand = new RelayCommand(ExecuteClearClassFilter);
            SetAssetListViewModeCommand = new RelayCommand<string>(ExecuteSetAssetListViewMode);
            SetGalleryTileSizeCommand = new RelayCommand<string>(ExecuteSetGalleryTileSize);
            CopyAssetCellTextCommand = new AsyncRelayCommand(ExecuteCopyAssetCellTextAsync, onException: HandleCommandException);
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
                () => !string.IsNullOrEmpty(PreviewSession.MonoBehaviourFullJsonText), onException: HandleCommandException);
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

        public EditHistoryViewModel EditHistory { get; } = new();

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

        public RelayCommand ClearClassFilterCommand { get; }
        public RelayCommand<string> SetAssetListViewModeCommand { get; }
        public RelayCommand<string> SetGalleryTileSizeCommand { get; }
        public AsyncRelayCommand CopyAssetCellTextCommand { get; }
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
            set => SetProperty(ref _statusText, value ?? string.Empty);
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
                    SyncExportToTaskCenter();
                    break;
                case nameof(ExportViewModel.ProgressPercent):
                    if (Export.IsExporting || Export.Status == ExportOperationStatus.Completed)
                    {
                        LoadingProgress = Export.ProgressPercent;
                    }
                    SyncExportToTaskCenter();
                    break;
                case nameof(ExportViewModel.Status):
                case nameof(ExportViewModel.IsBusy):
                case nameof(ExportViewModel.CurrentItemName):
                case nameof(ExportViewModel.StatusText):
                case nameof(ExportViewModel.FailedCount):
                case nameof(ExportViewModel.LastErrorLogPath):
                    SyncExportToTaskCenter();
                    break;
            }
        }

        private void OnIndexingProgressPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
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
                    SyncIndexingProgressToTaskCenter();
                    break;
                case nameof(IndexingProgressViewModel.Status):
                case nameof(IndexingProgressViewModel.IsActive):
                case nameof(IndexingProgressViewModel.ProgressPercent):
                case nameof(IndexingProgressViewModel.PrimaryStatusText):
                case nameof(IndexingProgressViewModel.DetailStatusText):
                case nameof(IndexingProgressViewModel.CurrentFileName):
                    SyncIndexingProgressToTaskCenter();
                    break;
            }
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
                var detail = !string.IsNullOrWhiteSpace(IndexingProgress.DetailStatusText)
                    ? IndexingProgress.DetailStatusText
                    : IndexingProgress.CurrentFileName;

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
                    var reason = !string.IsNullOrWhiteSpace(IndexingProgress.DetailStatusText)
                        ? IndexingProgress.DetailStatusText
                        : (!string.IsNullOrWhiteSpace(IndexingProgress.PrimaryStatusText)
                            ? IndexingProgress.PrimaryStatusText
                            : "Indexing failed.");
                    handle.Fail(reason);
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

            if (Export.Status == ExportOperationStatus.Running)
            {
                var title = Export.ActiveMode == ExportOperationMode.ExtractBundle
                    ? "Extracting bundle files"
                    : "Exporting assets";
                var detail = !string.IsNullOrWhiteSpace(Export.CurrentItemName)
                    ? $"{Export.CompletedCount:N0}/{Export.TotalCount:N0} • {Export.CurrentItemName}"
                    : Export.StatusText;

                if (_activeExportTaskHandle == null)
                {
                    _activeExportTaskHandle = TaskCenterService.BeginTrackedTask(
                        TaskCenterCategory.Export,
                        title,
                        detail,
                        canCancel: true,
                        onCancelRequested: () => Export.RequestCancel(),
                        startImmediately: true);
                    _lastExportTaskId = _activeExportTaskHandle.TaskId;
                }

                double? progress = Export.TotalCount > 0 || Export.ProgressPercent > 0
                    ? Export.ProgressPercent
                    : null;
                _activeExportTaskHandle.ReportProgress(progress, detail, title);
                CancelActiveTaskCommand.NotifyCanExecuteChanged();
                return;
            }

            if (Export.Status == ExportOperationStatus.Cancelling)
            {
                _activeExportTaskHandle?.MarkCancelling(Export.StatusText);
                CancelActiveTaskCommand.NotifyCanExecuteChanged();
                return;
            }

            if (_activeExportTaskHandle == null)
            {
                if (!string.IsNullOrEmpty(_lastExportTaskId))
                {
                    if (Export.Status == ExportOperationStatus.Failed)
                    {
                        TaskCenterService.UpdateTerminalTaskDetails(
                            _lastExportTaskId,
                            detail: Export.StatusText,
                            errorSummary: Export.StatusText,
                            diagnosticDetail: Export.LastErrorLogPath);
                    }
                    else if (Export.Status is ExportOperationStatus.Completed or ExportOperationStatus.Cancelled)
                    {
                        TaskCenterService.UpdateTerminalTaskDetails(
                            _lastExportTaskId,
                            detail: Export.StatusText,
                            diagnosticDetail: Export.LastErrorLogPath);
                    }
                }

                return;
            }

            var handle = _activeExportTaskHandle;
            _lastExportTaskId = handle.TaskId;
            _activeExportTaskHandle = null;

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

            CancelActiveTaskCommand.NotifyCanExecuteChanged();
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
                PreviewSession.ActiveRightTab = preset.RightTab switch
                {
                    WorkspaceRightTab.Dump => RightPanelTab.Dump,
                    WorkspaceRightTab.References => RightPanelTab.References,
                    WorkspaceRightTab.Script => RightPanelTab.Script,
                    _ => RightPanelTab.Preview
                };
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
            {
                state.OpenTabs = tabsSnapshot;
                state.ActiveTabId = activeTabId;
            });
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
            {
                state.OpenTabs = tabsSnapshot;
                state.ActiveTabId = activeTabId;
            });
        }

        public bool RestoreWorkspaceTabsFromRecoveryState(SessionRecoveryState? state, bool persist = true)
        {
            if (_disposed || state?.OpenTabs == null || state.OpenTabs.Count == 0)
            {
                return false;
            }

            return WorkspaceTabs.RestoreFromContexts(
                state.OpenTabs,
                state.ActiveTabId,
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
                var sceneRoot = selectedNode;
                while (sceneRoot.Parent != null)
                {
                    sceneRoot = sceneRoot.Parent;
                }

                WorkspaceTabContext sceneContext;
                if (selectedNode.IsLazySceneRoot || (selectedNode.Parent == null && selectedNode.GameObject == null))
                {
                    var sceneTitle = !string.IsNullOrWhiteSpace(selectedNode.LazyScene?.Name)
                        ? selectedNode.LazyScene!.Name
                        : (selectedNode.Name ?? string.Empty);
                    var sceneState = new WorkspaceTabScene3DState
                    {
                        SceneTitle = sceneTitle,
                        SceneSerializedFileName = selectedNode.LazyScene?.SerializedFileName ?? selectedNode.CachedSerializedFileName ?? string.Empty,
                        SceneSourcePath = !string.IsNullOrWhiteSpace(selectedNode.LazyScene?.OriginalPath)
                            ? selectedNode.LazyScene!.OriginalPath
                            : (selectedNode.LazyScene?.ScenePath ?? string.Empty),
                        TargetNodeName = selectedNode.Name ?? string.Empty,
                        EntireScene = true
                    };
                    sceneContext = new WorkspaceTabContext
                    {
                        ContentKind = WorkspaceTabContentKind.Scene3D,
                        Title = sceneTitle,
                        Subtitle = "Scene 3D",
                        Scene3DState = sceneState,
                        ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
                        ActiveRightTab = WorkspaceRightTab.Preview,
                        SearchQuery = AssetList.SearchText ?? string.Empty
                    };
                }
                else
                {
                    var nodePathId = selectedNode.GameObject?.m_PathID ?? selectedNode.CachedGameObjectPathId;
                    var serializedFileName = selectedNode.GameObject?.assetsFile?.fileName
                        ?? selectedNode.CachedSerializedFileName
                        ?? sceneRoot.LazyScene?.SerializedFileName
                        ?? string.Empty;
                    var sceneName = sceneRoot.LazyScene?.Name ?? sceneRoot.Name ?? string.Empty;
                    sceneContext = new WorkspaceTabContext
                    {
                        ContentKind = WorkspaceTabContentKind.SceneHierarchyNode,
                        Title = selectedNode.Name ?? sceneName,
                        Subtitle = !string.IsNullOrWhiteSpace(sceneName) ? $"Scene Hierarchy • {sceneName}" : "Scene Hierarchy",
                        HierarchyNodeName = selectedNode.Name ?? string.Empty,
                        HierarchyNodePathId = nodePathId,
                        HierarchySceneFileName = serializedFileName,
                        HierarchyViewMode = SceneHierarchy.ActiveMode.ToString(),
                        ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
                        ActiveRightTab = WorkspaceRightTab.Preview,
                        SearchQuery = AssetList.SearchText ?? string.Empty
                    };
                }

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

            var uniqueId = selected.Handle != null && !string.IsNullOrWhiteSpace(selected.Handle.UniqueID)
                ? selected.Handle.UniqueID
                : (selected.UniqueID ?? string.Empty);
            var serializedFile = selected.SourceFile?.fileName ?? selected.Handle?.SerializedFileName ?? string.Empty;
            var typeName = !string.IsNullOrWhiteSpace(selected.DisplayType)
                ? selected.DisplayType
                : AssetItem.GetCachedTypeString(selected.Type);

            var context = new WorkspaceTabContext
            {
                ContentKind = WorkspaceTabContentKind.Asset,
                Title = selected.Name ?? string.Empty,
                Subtitle = WorkspaceTabItemViewModel.BuildSubtitle(typeName, serializedFile),
                AssetUniqueId = uniqueId,
                PathId = selected.PathID,
                AssetType = typeName,
                AssetTypeId = (int)selected.Type,
                SerializedFileName = serializedFile,
                ActiveRightTab = ToWorkspaceRightTab(PreviewSession.ActiveRightTab),
                ActiveLeftTab = WorkspaceLayout.SelectedLeftTab,
                SearchQuery = AssetList.SearchText ?? string.Empty
            };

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
        {
            ArgumentNullException.ThrowIfNull(target);

            target.CameraMoveSpeed = Scene3DPreview.CameraMoveSpeed;
            target.IsFreeCameraEnabled = Scene3DPreview.IsFreeCameraEnabled;
            target.IsWalkModeEnabled = Scene3DPreview.IsWalkModeEnabled;
            target.IsThirdPersonWalkCamera = Scene3DPreview.IsThirdPersonWalkCamera;
            target.SelectedCameraLabel = Scene3DPreview.IsStudioCamera
                ? string.Empty
                : (Scene3DPreview.SelectedCamera?.Label ?? string.Empty);
            target.IsShaderViewEnabled = Scene3DPreview.UseOriginalShaders;
            target.SelectedDisplayModeIndex = Scene3DPreview.SelectedDisplayModeIndex;
            target.UseSceneLights = Scene3DPreview.UseSceneLights;
            target.ShowRenderers = Scene3DPreview.ShowRenderers;
            target.ShowColliders = Scene3DPreview.ShowColliders;
            target.ShowTriggers = Scene3DPreview.ShowTriggers;
            target.ShowInactiveObjects = Scene3DPreview.ShowInactiveObjects;
            target.VisibleLayerMask = Scene3DPreview.VisibleLayerMask;
            target.SelectedMeshDebugModeIndex = Scene3DPreview.SelectedMeshDebugModeIndex;
            target.ShowVolumeOverlay = Scene3DPreview.ShowVolumeOverlay;
            target.ShowCameraOverlay = Scene3DPreview.ShowCameraOverlay;
            target.ShowLightOverlay = Scene3DPreview.ShowLightOverlay;
        }

        public void ApplyScene3DViewSettingsFromState(WorkspaceTabScene3DState state, bool includeWalkMode = true)
        {
            ArgumentNullException.ThrowIfNull(state);

            if (Scene3DPreview.IsShaderViewAvailable)
            {
                Scene3DPreview.UseOriginalShaders = state.IsShaderViewEnabled;
            }
            else if (!state.IsShaderViewEnabled)
            {
                Scene3DPreview.UseOriginalShaders = false;
            }

            Scene3DPreview.SelectedDisplayModeIndex = state.SelectedDisplayModeIndex;
            Scene3DPreview.UseSceneLights = state.UseSceneLights;
            Scene3DPreview.ShowRenderers = state.ShowRenderers;
            Scene3DPreview.ShowColliders = state.ShowColliders;
            Scene3DPreview.ShowTriggers = state.ShowTriggers;
            Scene3DPreview.ShowInactiveObjects = state.ShowInactiveObjects;
            Scene3DPreview.ShowVolumeOverlay = state.ShowVolumeOverlay;
            Scene3DPreview.ShowCameraOverlay = state.ShowCameraOverlay;
            Scene3DPreview.ShowLightOverlay = state.ShowLightOverlay;
            Scene3DPreview.SelectedMeshDebugModeIndex = state.SelectedMeshDebugModeIndex;
            Scene3DPreview.IsFreeCameraEnabled = state.IsFreeCameraEnabled;
            Scene3DPreview.IsThirdPersonWalkCamera = state.IsThirdPersonWalkCamera;
            Scene3DPreview.CameraMoveSpeed = state.CameraMoveSpeed;

            if (Scene3DPreview.LayerFilters.Count > 0)
            {
                for (var i = 0; i < Scene3DPreview.LayerFilters.Count; i++)
                {
                    var layer = Scene3DPreview.LayerFilters[i];
                    var bit = 1u << (layer.Layer & 31);
                    layer.IsVisible = (state.VisibleLayerMask & bit) != 0;
                }
            }

            if (!string.IsNullOrWhiteSpace(state.SelectedCameraLabel))
            {
                for (var i = 0; i < Scene3DPreview.CameraChoices.Count; i++)
                {
                    var choice = Scene3DPreview.CameraChoices[i];
                    if (string.Equals(choice.Label, state.SelectedCameraLabel, StringComparison.OrdinalIgnoreCase))
                    {
                        Scene3DPreview.SelectedCamera = choice;
                        break;
                    }
                }
            }

            if (includeWalkMode)
            {
                Scene3DPreview.IsWalkModeEnabled = state.IsWalkModeEnabled;
            }
        }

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
        {
            PreviewSession.ClearNavigationHistory();
            if (tab == null)
            {
                return;
            }

            var current = tab.CreateCurrentHistoryEntry();
            var back = tab.BackHistory;
            var forward = tab.ForwardHistory;
            if (current == null && back.Count == 0 && forward.Count == 0)
            {
                return;
            }

            var capacity = Math.Max(1, PreviewSession.NavigationHistory.Capacity);
            var forwardBudget = Math.Min(forward.Count, Math.Max(0, (capacity - 1) / 2));
            var backBudget = Math.Min(back.Count, Math.Max(0, capacity - 1 - forwardBudget));
            var backStart = back.Count - backBudget;

            for (var i = backStart; i < back.Count; i++)
            {
                PreviewSession.RecordNavigation(ToAssetNavigationEntry(back[i]));
            }

            if (current != null)
            {
                PreviewSession.RecordNavigation(ToAssetNavigationEntry(current));
            }

            var pushedForward = 0;
            for (var i = 0; i < forwardBudget; i++)
            {
                var forwardEntry = forward[forward.Count - 1 - i];
                if (PreviewSession.RecordNavigation(ToAssetNavigationEntry(forwardEntry)))
                {
                    pushedForward++;
                }
            }

            for (var i = 0; i < pushedForward; i++)
            {
                PreviewSession.TryNavigateBack(out _);
            }
        }

        internal static AssetNavigationEntry? ToAssetNavigationEntry(WorkspaceTabHistoryEntry? entry)
        {
            if (entry == null || !entry.HasIdentity)
            {
                return null;
            }

            var assetType = Enum.IsDefined(typeof(ClassIDType), entry.AssetTypeId)
                ? (ClassIDType)entry.AssetTypeId
                : ClassIDType.UnknownType;
            var typeName = !string.IsNullOrWhiteSpace(entry.TypeName)
                ? entry.TypeName
                : AssetItem.GetCachedTypeString(assetType);

            var nav = new AssetNavigationEntry
            {
                AssetUniqueId = entry.AssetUniqueId,
                Name = entry.Name,
                AssetType = assetType,
                TypeName = typeName,
                PathId = entry.PathId,
                SerializedFileName = entry.SerializedFileName
            };

            return nav.IsValid ? nav : null;
        }

        internal static WorkspaceRightTab ToWorkspaceRightTab(RightPanelTab tab)
        {
            return tab switch
            {
                RightPanelTab.Dump => WorkspaceRightTab.Dump,
                RightPanelTab.References => WorkspaceRightTab.References,
                RightPanelTab.Script => WorkspaceRightTab.Script,
                _ => WorkspaceRightTab.Preview
            };
        }

        internal static RightPanelTab ToRightPanelTab(WorkspaceRightTab tab)
        {
            return tab switch
            {
                WorkspaceRightTab.Dump => RightPanelTab.Dump,
                WorkspaceRightTab.References => RightPanelTab.References,
                WorkspaceRightTab.Script => RightPanelTab.Script,
                _ => RightPanelTab.Preview
            };
        }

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

            var catalogHints = ProjectSession.CurrentAnalysisResult?.DecryptionHints?.Hints;
            var barriers = CatalogHintBarriers.Select(catalogHints);

            var ctx = new DecryptionDialogContext(
                IsInitialLoadPrompt: false,
                ProjectRoot: ProjectSession.ProjectFolderPath,
                ReadableAssetFileCount: ProjectSession.ReadableAssetFileCount,
                EncryptedFileCount: ProjectSession.EncryptedFileCount,
                CoveragePercent: ProjectSession.CoveragePercent,
                DetectedBarriers: barriers,
                CatalogHints: catalogHints);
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

        private async Task ExecuteOpenBuildDiffDialogAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.OpenBuildDiffDialogAsync != null)
            {
                await CommandHandlers.OpenBuildDiffDialogAsync();
                return;
            }

            StatusText = "Ready to compare builds.";
        }

        private async Task ExecuteOpenGlobalSearchDialogAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.OpenGlobalSearchDialogAsync != null)
            {
                await CommandHandlers.OpenGlobalSearchDialogAsync();
                return;
            }

            StatusText = "Ready for global project search.";
        }

        private async Task ExecuteQuerySelectedAssetGraphUsageAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.QuerySelectedAssetGraphUsageAsync != null)
            {
                await CommandHandlers.QuerySelectedAssetGraphUsageAsync();
                return;
            }

            StatusText = "Ready to query semantic asset usage graph.";
        }

        private async Task ExecuteOpenAnimatorGraphDialogAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.OpenAnimatorGraphDialogAsync != null)
            {
                await CommandHandlers.OpenAnimatorGraphDialogAsync();
                return;
            }

            StatusText = "Ready to open interactive Animator Graph.";
        }

        private async Task ExecuteExportSelectedAnimationClipMetadataAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.ExportSelectedAnimationClipMetadataAsync != null)
            {
                await CommandHandlers.ExportSelectedAnimationClipMetadataAsync();
                return;
            }

            StatusText = "Ready to export AnimationClip metadata JSON.";
        }

        private async Task ExecuteExportCurrentTextureMipChainAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.ExportCurrentTextureMipChainAsync != null)
            {
                await CommandHandlers.ExportCurrentTextureMipChainAsync();
                return;
            }

            StatusText = "Ready to export Texture2D mipmap chain.";
        }

        private async Task ExecuteExportCurrentTextureHdrExrAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.ExportCurrentTextureHdrExrAsync != null)
            {
                await CommandHandlers.ExportCurrentTextureHdrExrAsync();
                return;
            }

            StatusText = "Ready to export HDR OpenEXR texture.";
        }

        private async Task ExecuteExportCurrentTextureHdrTiffAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.ExportCurrentTextureHdrTiffAsync != null)
            {
                await CommandHandlers.ExportCurrentTextureHdrTiffAsync();
                return;
            }

            StatusText = "Ready to export HDR Float32 TIFF texture.";
        }

        private async Task ExecuteExportSelectedSpriteAtlasMetadataAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.ExportSelectedSpriteAtlasMetadataAsync != null)
            {
                await CommandHandlers.ExportSelectedSpriteAtlasMetadataAsync();
                return;
            }

            StatusText = "Ready to export SpriteAtlas batch and JSON manifest.";
        }

        private async Task ExecuteExportLive2DModelsAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.ExportLive2DModelsAsync != null)
            {
                await CommandHandlers.ExportLive2DModelsAsync();
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select Live2D Export Folder"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                StatusText = $"Ready to export Live2D models to: {folder}";
            }
        }

        private async Task ExecuteEditSelectedTextAssetCopyAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.EditSelectedTextAssetCopyAsync != null)
            {
                await CommandHandlers.EditSelectedTextAssetCopyAsync();
                return;
            }

            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest("Select Replacement TextAsset File"));
            if (files.Count > 0)
            {
                StatusText = $"Ready to create verified edited TextAsset copy using: {files[0]}";
            }
        }

        private async Task ExecuteEditSelectedTexture2DCopyAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.EditSelectedTexture2DCopyAsync != null)
            {
                await CommandHandlers.EditSelectedTexture2DCopyAsync();
                return;
            }

            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest("Select Replacement Texture2D Image"));
            if (files.Count > 0)
            {
                StatusText = $"Ready to create verified edited Texture2D copy using: {files[0]}";
            }
        }

        private async Task ExecuteEditSelectedMonoBehaviourCopyAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.EditSelectedMonoBehaviourCopyAsync != null)
            {
                await CommandHandlers.EditSelectedMonoBehaviourCopyAsync();
                return;
            }

            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest("Select MonoBehaviour Field Patch File"));
            if (files.Count > 0)
            {
                StatusText = $"Ready to create verified edited MonoBehaviour copy using: {files[0]}";
            }
        }

        private async Task ExecuteEditSelectedMeshCopyAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.EditSelectedMeshCopyAsync != null)
            {
                await CommandHandlers.EditSelectedMeshCopyAsync();
                return;
            }

            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest("Select Replacement GLB/glTF Mesh"));
            if (files.Count > 0)
            {
                StatusText = $"Ready to reimport edited GLB/glTF mesh using: {files[0]}";
            }
        }

        private async Task ExecuteEditSelectedMaterialCopyAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.EditSelectedMaterialCopyAsync != null)
            {
                await CommandHandlers.EditSelectedMaterialCopyAsync();
                return;
            }
            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest("Select Material Patch JSON"));
            if (files.Count > 0) StatusText = $"Ready to create verified edited Material copy using: {files[0]}";
        }

        private async Task ExecuteEditSelectedAudioClipCopyAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.EditSelectedAudioClipCopyAsync != null)
            {
                await CommandHandlers.EditSelectedAudioClipCopyAsync();
                return;
            }
            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest("Select Replacement Audio (.wav / .fsb)"));
            if (files.Count > 0) StatusText = $"Ready to replace AudioClip copy using: {files[0]}";
        }

        private async Task ExecuteEditSelectedAnimationClipCopyAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.EditSelectedAnimationClipCopyAsync != null)
            {
                await CommandHandlers.EditSelectedAnimationClipCopyAsync();
                return;
            }
            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest("Select Replacement AnimationClip (.anim)"));
            if (files.Count > 0) StatusText = $"Ready to replace AnimationClip copy using: {files[0]}";
        }

        private async Task ExecuteLoadExternalTypeTreeSchemaAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.LoadExternalTypeTreeSchemaAsync != null)
            {
                await CommandHandlers.LoadExternalTypeTreeSchemaAsync();
                return;
            }
            var files = await _dialogService.PickOpenFilesAsync(new FilePickerRequest("Select External TypeTree Schema (.tpk / .json)"));
            if (files.Count > 0) StatusText = $"Ready to load external TypeTree schema: {files[0]}";
        }

        private async Task ExecuteCreateModPatchPackageAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.CreateModPatchPackageAsync != null)
            {
                await CommandHandlers.CreateModPatchPackageAsync();
                return;
            }
            StatusText = "Ready to create non-destructive mod patch package.";
        }

        private async Task ExecuteApplyModPatchPackageAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.ApplyModPatchPackageAsync != null)
            {
                await CommandHandlers.ApplyModPatchPackageAsync();
                return;
            }
            StatusText = "Ready to apply mod patch package.";
        }

        private async Task ExecuteRestoreModPatchPackageAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.RestoreModPatchPackageAsync != null)
            {
                await CommandHandlers.RestoreModPatchPackageAsync();
                return;
            }
            StatusText = "Ready to restore mod patch backup.";
        }

        private async Task ExecuteOpenModdingHubAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.OpenModdingHubAsync != null)
            {
                await CommandHandlers.OpenModdingHubAsync();
                return;
            }
            StatusText = "Ready to open Modding Hub & History.";
        }

        private async Task ExecuteOpenExternalMiddlewareAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.OpenExternalMiddlewareAsync != null)
            {
                await CommandHandlers.OpenExternalMiddlewareAsync();
                return;
            }
            StatusText = "Ready to open External Middleware Browser.";
        }

        private async Task ExecuteOpenPluginManagerAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.OpenPluginManagerAsync != null)
            {
                await CommandHandlers.OpenPluginManagerAsync();
                return;
            }
            StatusText = "Ready to open Plugin & Extension Manager.";
        }

        private async Task ExecuteRunPluginAnalyzerOnSelectedAssetAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.RunPluginAnalyzerOnSelectedAssetAsync != null)
            {
                await CommandHandlers.RunPluginAnalyzerOnSelectedAssetAsync();
                return;
            }
            StatusText = "Ready to run plugin analyzers on selected asset.";
        }

        private async Task ExecuteOpenCommandPaletteAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.OpenCommandPaletteAsync != null)
            {
                await CommandHandlers.OpenCommandPaletteAsync();
                return;
            }
            StatusText = "Ready to open Command Palette.";
        }

        private void ExecuteToggleSelectedAssetBookmark()
        {
            if (_disposed) return;
            if (CommandHandlers.ToggleSelectedAssetBookmark != null)
            {
                CommandHandlers.ToggleSelectedAssetBookmark();
                return;
            }
            StatusText = "Ready to toggle bookmark on selected asset.";
        }

        private void ExecuteSaveCurrentAssetFilter()
        {
            if (_disposed) return;
            if (CommandHandlers.SaveCurrentAssetFilter != null)
            {
                CommandHandlers.SaveCurrentAssetFilter();
                return;
            }
            StatusText = "Ready to save current asset filter.";
        }

        private async Task ExecuteOpenStructuredInspectorAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.OpenStructuredInspectorAsync != null)
            {
                await CommandHandlers.OpenStructuredInspectorAsync();
                return;
            }
            StatusText = "Ready to open Structured Object & Component Inspector.";
        }

        private async Task ExecuteOpenStructuredEditWorkbenchAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.OpenStructuredEditWorkbenchAsync != null)
            {
                await CommandHandlers.OpenStructuredEditWorkbenchAsync();
                return;
            }
            StatusText = "Ready to open Structured Edit & Transaction Workbench.";
        }

        private async Task ExecuteExportSanitizedDiagnosticReportAsync()
        {
            if (_disposed) return;
            if (CommandHandlers.ExportSanitizedDiagnosticReportAsync != null)
            {
                await CommandHandlers.ExportSanitizedDiagnosticReportAsync();
                return;
            }
            StatusText = "Ready to export sanitized diagnostic report.";
        }

        private async Task ExecuteOpenFullScene3DPreviewAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.OpenFullScene3DPreviewAsync != null)
            {
                await CommandHandlers.OpenFullScene3DPreviewAsync();
                return;
            }

            StatusText = "Ready to open Full-Scene 3D Preview (Free Camera + Frustum Culling).";
        }

        private async Task ExecuteOpenLive2DInteractivePreviewAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.OpenLive2DInteractivePreviewAsync != null)
            {
                await CommandHandlers.OpenLive2DInteractivePreviewAsync();
                return;
            }

            StatusText = "Ready to open Interactive Live2D Preview.";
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
        {
            var mode = string.Equals(modeKey?.Trim(), "gallery", StringComparison.OrdinalIgnoreCase)
                ? AssetListViewMode.Gallery
                : AssetListViewMode.Table;
            AssetList.SetViewMode(mode);
        }

        private void ExecuteSetGalleryTileSize(string? sizeKey)
        {
            var size = sizeKey?.Trim().ToLowerInvariant() switch
            {
                "s" or "small" => AssetGalleryTileSize.Small,
                "l" or "large" => AssetGalleryTileSize.Large,
                _ => AssetGalleryTileSize.Medium
            };
            AssetList.SetGalleryTileSize(size);
        }

        private void ExecuteClearClassFilter()
        {
            if (CommandHandlers.ClearClassFilter != null)
            {
                CommandHandlers.ClearClassFilter();
                return;
            }

            AssetList.ClearClassFilterOverride();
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
                var prev = MeshPreview.CurrentFrame > 0
                    ? MeshPreview.CurrentFrame - 1
                    : (MeshPreview.IsLooping ? MeshPreview.TotalFrames - 1 : 0);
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
                var next = MeshPreview.CurrentFrame + 1 < MeshPreview.TotalFrames
                    ? MeshPreview.CurrentFrame + 1
                    : (MeshPreview.IsLooping ? 0 : MeshPreview.TotalFrames - 1);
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

            var baseName = !string.IsNullOrWhiteSpace(MeshPreview.ActiveMeshName)
                ? MeshPreview.ActiveMeshName
                : !string.IsNullOrWhiteSpace(MeshPreview.ActiveAvatarName)
                    ? MeshPreview.ActiveAvatarName
                    : PreviewSession.ActiveAsset?.Name ?? "model";
            var suggestedFileName = AssetExportService.FixFileName(baseName) + ".glb";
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

            var baseName = !string.IsNullOrWhiteSpace(MeshPreview.ActiveMeshName)
                ? MeshPreview.ActiveMeshName
                : !string.IsNullOrWhiteSpace(MeshPreview.ActiveAvatarName)
                    ? MeshPreview.ActiveAvatarName
                    : PreviewSession.ActiveAsset?.Name ?? "model";
            var suggestedFileName = AssetExportService.FixFileName(baseName) + ".glb";
            var path = await _dialogService.PickSaveFileAsync(new SaveFilePickerRequest("Batch Export Animations", suggestedFileName, "glb"));
            if (!string.IsNullOrWhiteSpace(path))
            {
                StatusText = $"Selected batch export target: {path}";
            }
        }

        private void ExecuteSetReferencesTypeFilter(string? filterKey)
        {
            var filter = filterKey?.Trim().ToLowerInvariant() switch
            {
                "textures" => Services.ReferencesTypeFilter.Textures,
                "materials" => Services.ReferencesTypeFilter.Materials,
                "meshes" => Services.ReferencesTypeFilter.Meshes,
                "animations" => Services.ReferencesTypeFilter.Animations,
                "objects" => Services.ReferencesTypeFilter.Objects,
                _ => Services.ReferencesTypeFilter.All
            };
            PreviewSession.SetReferencesTypeFilter(filter);
        }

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

            var baseName = !string.IsNullOrWhiteSpace(PreviewSession.ScriptClassName)
                ? PreviewSession.ScriptClassName
                : (!string.IsNullOrWhiteSpace(PreviewSession.ScriptTitle) ? PreviewSession.ScriptTitle : "Script");
            var suggestedFileName = AssetExportService.FixFileName(baseName) + ".cs";
            var path = await _dialogService.PickSaveFileAsync(new SaveFilePickerRequest("Save C# Script", suggestedFileName, "cs"));
            if (!string.IsNullOrWhiteSpace(path))
            {
                StatusText = $"Selected script output: {path}";
            }
        }

        private async Task ExecuteExportGhidraScriptAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.ExportGhidraScriptAsync != null)
            {
                await CommandHandlers.ExportGhidraScriptAsync();
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select Ghidra Export Folder"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                StatusText = $"Ready to export Ghidra symbols to: {folder}";
            }
        }

        private async Task ExecuteSelectScriptsFolderAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.SelectScriptsFolderAsync != null)
            {
                await CommandHandlers.SelectScriptsFolderAsync();
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select Managed or Il2CppDumper Folder"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                StatusText = $"Scripts folder set to: {folder}";
            }
        }

        private async Task ExecuteExportCSharpProjectAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (CommandHandlers.ExportCSharpProjectAsync != null)
            {
                await CommandHandlers.ExportCSharpProjectAsync();
                return;
            }

            var folder = await _dialogService.PickOpenFolderAsync(new FolderPickerRequest("Select Output Folder for C# Script Project (.sln/.csproj)"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                StatusText = $"Ready to export C# script project to: {folder}";
            }
        }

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
            PreviewSession.PropertyChanged -= OnPreviewSessionPropertyChanged;
            MeshPreview.PropertyChanged -= OnMeshPreviewPropertyChanged;
            Export.PropertyChanged -= OnExportPropertyChanged;
            Options.EnablePreviewChanged -= OnOptionsEnablePreviewChanged;
            Options.DisplayInfoChanged -= OnOptionsDisplayInfoChanged;
            Options.SpecifyUnityVersionChanged -= OnOptionsSpecifyUnityVersionChanged;
            Options.PreferredCultureChanged -= OnOptionsPreferredCultureChanged;
            Localization.CulturePreferenceChanged -= OnLocalizationCulturePreferenceChanged;
            WorkspaceLayout.LayoutApplied -= OnWorkspaceLayoutApplied;
            WorkspaceTabs.BeforeActiveTabDeactivating -= OnBeforeWorkspaceTabDeactivating;
            WorkspaceTabs.ActiveTabChanged -= OnWorkspaceTabsActiveTabChanged;
            WorkspaceTabs.PropertyChanged -= OnWorkspaceTabsPropertyChanged;
            TaskCenter.PanelOpenChanged -= OnTaskCenterPanelOpenChanged;
            _activeIndexingTaskHandle = null;
            _activeExportTaskHandle = null;
            CommandHandlers.Clear();
            SessionRecoveryService.FlushPendingCheckpoint();
            _loadingService.StopIndexing();
            PreviewSession.Dispose();
            Export.Dispose();
            SessionRecovery.Dispose();
            WorkspaceTabs.Dispose();
            WorkspaceLayout.Dispose();
            TaskCenter.Dispose();
            Localization.Dispose();
            if (_ownsTaskCenterService)
            {
                TaskCenterService.Dispose();
            }
            AssetList.Reset();
            IndexingProgress.Reset();
            MeshPreview.Reset();
            Scene3DPreview.ClearScene(clearProjectCameras: true);
            Live2DPreview.Dispose();
            UiCanvasPreview.Dispose();
            ParticleSystemPreview.Dispose();
            SceneHierarchy.Reset();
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
                $"AssetStudio {AppVersionInfo.PrefixedDisplayVersion}\nhttps://github.com/GustavoMartins123/AssetStudio").ConfigureAwait(false);
        }

        private sealed class NoOpDialogService : IDialogService
        {
            public static readonly NoOpDialogService Instance = new();

            public Task<IReadOnlyList<string>> PickOpenFilesAsync(FilePickerRequest request)
                => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

            public Task<string?> PickOpenFolderAsync(FolderPickerRequest request)
                => Task.FromResult<string?>(null);

            public Task<string?> PickSaveFileAsync(SaveFilePickerRequest request)
                => Task.FromResult<string?>(null);

            public Task ShowMessageAsync(string title, string message)
                => Task.CompletedTask;

            public Task ShowErrorAsync(string title, string message)
                => Task.CompletedTask;

            public Task<bool> ConfirmAsync(string title, string message)
                => Task.FromResult(false);

            public Task<RiskyLoadChoice> ShowRiskyLoadDialogAsync(string title, string message)
                => Task.FromResult(RiskyLoadChoice.Cancel);

            public Task<MemoryPressureResult> ShowMemoryPressureDialogAsync(string title, string message)
                => Task.FromResult(MemoryPressureResult.Continue);

            public Task<bool> ShowExportOptionsAsync(AppSettings settings)
                => Task.FromResult(false);

            public Task<ProjectManagerDialogResult?> ShowProjectManagerAsync(string? activeProjectPath)
                => Task.FromResult<ProjectManagerDialogResult?>(null);

            public Task<SceneExportDialogResult?> ShowSceneExportDialogAsync(SceneExportDialogRequest request)
                => Task.FromResult<SceneExportDialogResult?>(null);

            public Task<bool> CopyTextToClipboardAsync(string text)
                => Task.FromResult(false);

            public Task<bool> OpenPathInExplorerAsync(string path)
                => Task.FromResult(false);

            public Task<bool> OpenUrlAsync(string url)
                => Task.FromResult(false);
        }
    }
}
