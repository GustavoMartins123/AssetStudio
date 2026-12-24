using Avalonia.Controls;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.Settings;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private SettingsCoordinator? _settingsCoordinator;

    private SettingsCoordinator GetSettingsCoordinator()
        => _settingsCoordinator ??= new SettingsCoordinator(projectContext?.Store);

    private void ResetForm()
    {
        BeginProjectSessionTransition(projectContext?.Project.ProjectRoot);
        _workspaceTabCoordinator?.CancelPendingActivation();
        CancelLazySceneHierarchyOperations();
        CancelProgressiveScan();
        ViewModel.LoadingService.StopIndexing();
        CancelProjectAnalysis();
        HideProjectAnalysisBanner();
        _previewRequestCoordinator.CancelCurrent();
        _dumpRequestCoordinator.CancelCurrent();
        _referencesRequestCoordinator.CancelCurrent();
        _scriptRequestCoordinator.CancelCurrent();
        _animationPreviewCoordinator.CancelCurrent();
        _scene3DCoordinator?.SuspendForHiddenTab();
        StopScene3DShaderFrameLoop();
        _scene3DAnimationTimer?.Stop();
        _live2DPreviewTimer?.Stop();
        _particlePreviewTimer?.Stop();
        _2dAnimTimer?.Stop();
        _audioTimer?.Stop();
        _ffmpegVideoTimer?.Stop();
        avatarPreviewSettingsSaveTimer?.Stop();
        AssetStudio.Modding.ProjectPreviewCache.CancelAndDrainForProject(GetCurrentCacheFolderPath());
        _animationRigPreviewCache.Clear();
        ClearPreparedCompositePreviewCache();
        treeSearchSession.Invalidate();
        appliedTreeSearchMatches = null;
        CloseAllDockedEditors(restoreLivePreview: false);
        VideoReset(clearTempCache: true);
        StopScene3DShaderView(synchronousDispose: true);
        ClearPreview();
        DisposeLive2DDisplayBitmap();
        DisposePendingPostedBitmaps();
        ResetAssetGalleryThumbnails();
        ReleaseGlPreviewResources();
        _sqliteCache.ReleaseReadConnections();
        assetsManager.DecompressionCache = null;
        assetsManager.InstanceCacheDirectory = string.Empty;
        var hasOtherSessions = ActiveSessionRegistry.HasOtherActiveSessions(_projectSessionScope);
        _projectSessionScope?.ShaderSceneCache.Clear(clearSharedSegmentCache: !hasOtherSessions);
        lock (preloaderLock)
        {
            preloaderCts?.Cancel();
            preloaderCts?.Dispose();
            preloaderCts = null;
            preloadedUniqueIds.Clear();
        }
        ResetPreviewRelationCaches();
        Volatile.Write(ref _spriteDependenciesLoadedFor, null);
        if (!hasOtherSessions)
        {
            BundleFile.CacheDirectory = "";
            SpriteHelper.ClearAtlasCache();
            AssetExportHelper.ClearShaderGuidCache();
        }
        logger.ClearErrors();
        ViewModel.AssetList.Reset();
        lazySourcePathBySerializedFile.Clear();
        lazySourceFileSearchCache.Clear();
        resolvedSourcePathCache.Clear();
        AssetListDataGrid.SelectedItem = null;
        AssetListDataGrid.ItemsSource = visibleAssetItems;
        AssetClassesDataGrid.ItemsSource = visibleAssetClassItems;
        sceneTreeNodes.Clear();
        treeSearchResults.Clear();
        _assetSelectionCoordinator?.CancelAndDisposeSearchDebounce();
        assetContextCellText = string.Empty;
        assetContextItem = null;
        lock (assemblyLoader)
        {
            assemblyLoader.Clear();
        }
        ResetScriptDecompilerCaches();
        nextGameObjectSearchIndex = 0;
        SceneTreeView.ItemsSource = null;
        TextPreviewBox.Text = string.Empty;
        TextPreviewBox.IsVisible = false;
        ClearTextAssetPreview();
        PreviewLabel.IsVisible = true;
        PreviewLabel.Text = "[Preview Panel]";
        ViewModel.ResetSession();
        if (projectContext?.Project != null)
        {
            ViewModel.ProjectSession.SetLoadedProject(projectContext.Project, isLazyMode: assetsManager.LazyLoading);
        }
        HideIndexingProgressPanel();
        ResetFilterTypeMenu();
        StatusStripUpdate("Ready");

        ViewModel.ProjectSession.UpdateWindowTitle(projectContext?.Project.DisplayName);

        _currentlySelectedUniqueID = null;
        isRefreshingFilterList = false;
        isRefreshingClassesList = false;
    }

    private static T? FindVisualChild<T>(global::Avalonia.Visual? visual) where T : class
    {
        if (visual == null) return null;
        if (visual is T target) return target;
        foreach (var child in global::Avalonia.VisualTree.VisualExtensions.GetVisualChildren(visual))
        {
            var result = FindVisualChild<T>(child);
            if (result != null) return result;
        }
        return null;
    }

    private void ApplyUnityVersionOption()
        => GetSettingsCoordinator().ApplyUnityVersionOptions(assetsManager, ViewModel.Options, appSettings, projectContext);

    private void SaveAppSettings()
        => GetSettingsCoordinator().SaveSettings(appSettings, ViewModel.Options, projectContext);

    private void SetPreviewInfoOverlay(string? text)
        => PreviewSession.PreviewMetadataSummary = text ?? string.Empty;

    private void ClearPreviewInfoOverlay()
        => PreviewSession.PreviewMetadataSummary = string.Empty;

    private void ScheduleLazyLruEviction(bool keepAtLeastOne)
        => GetSettingsCoordinator().ScheduleLazyLruEviction(
            assetsManager,
            () => Volatile.Read(ref texturePreviewIdCounter),
            keepAtLeastOne);

    private void ClearCurrentPreviewAssetPins()
    {
        currentPreviewTexture = null;
        currentPreviewSprite = null;
        ResetTextureArrayPreview();
        ResetTextureMipmapPreview();
        Volatile.Write(ref _spriteDependenciesLoadedFor, null);
        currentPreviewMesh = null;
        currentPreviewAvatar = null;
        currentPreviewAnimationClip = null;
        currentPreviewAudioClip = null;
        currentPreviewVideoClip = null;
    }

    private void ClearPreviewOverlaysAndControls()
    {
        _lastMaterialShaderCamera = null;
        PreviewSession.ShaderPreview.Clear();
        PreviewSession.ClearShaderPreviewDiagnostic();
        ApplyAvatarPreviewControlSettings();
        HidePreviewGeometryControls();
        ClearMeshMaterialControls();
        ClearPreviewCandidateControls();
        ClearPreviewCacheBadge();
        ClearPreviewInfoOverlay();
    }

    private void ClearPreview(string message = "[Preview Panel]")
    {
        _lastPreviewedAssetUniqueId = null;
        _2dAnimWasPlayingBeforeTabSwitch = false;
        _scene3DAnimWasPlayingBeforeTabSwitch = false;
        _live2DWasPlayingBeforeTabSwitch = false;

        _previewRequestCoordinator.CancelCurrent();
        _animationPreviewCoordinator.CancelCurrent();
        _previewLifecycle.ReleaseActiveSession();
        ClearMaterialShaderPreviewSession();
        _previewResolutionCoordinator.ClearActivePreview();
        var nextVersion = Interlocked.Increment(ref texturePreviewIdCounter);
        PreviewSession.SyncPreviewVersion(nextVersion);
        PreviewSession.CancelPendingPreview();

        CloseAllDockedEditors(restoreLivePreview: false);
        ClearScene3DAndLive2DPreviewState();
        ClearUiAndParticlePreviewState();
        PreviewSession.ClearMonoBehaviourTree();
        PreviewSession.ClearGameObjectInspector();
        Stop2DAnimation();
        TextPreviewBox.Text = string.Empty;
        TextPreviewBox.IsVisible = false;
        TextPreviewBox.FontFamily = global::Avalonia.Media.FontFamily.Default;
        TextPreviewBox.FontSize = 14;
        ClearTextAssetPreview();
        ClearImagePreviewBitmap();
        if (GLPreviewControl != null)
        {
            GLPreviewControl.ClearNativeMeshPresentation();
            GLPreviewControl.StopAnimation();
            GLPreviewControl.IsVisible = false;
        }
        if (SceneGpuPreviewHost != null)
        {
            SceneGpuPreviewHost.IsVisible = false;
        }
        if (SceneOverlayHost != null)
        {
            SceneOverlayHost.IsVisible = false;
        }
        HideAnimationPlayback();
        if (TextureGLPreview != null)
        {
            TextureGLPreview.IsVisible = false;
        }
        ClearPreviewOverlaysAndControls();
        AudioReset();
        VideoReset();
        ClearCurrentPreviewAssetPins();
        PreviewSession.ActivateSurface(PreviewSurfaceKind.None, asset: null, title: message, isLoading: false);
        for (int i = 0; i < 4; i++)
        {
            textureChannels[i] = true;
        }
        PreviewLabel.Text = message;
        PreviewLabel.IsVisible = true;
        ScheduleLazyLruEviction(keepAtLeastOne: false);
    }

    private void ReleaseGlPreviewResources()
    {
        try
        {
            GLPreviewControl?.SetMeshGroup(Array.Empty<Mesh>());
        }
        catch
        {
        }

        try
        {
            if (TextureGLPreview != null)
            {
                TextureGLPreview.ReleasePreviewResourcesForClearOrMemoryPressure();
                TextureGLPreview.IsVisible = false;
            }
        }
        catch
        {
        }
    }

    private void OnDisplayAllOptionChanged(bool displayAllEnabled)
    {
        if (GetSettingsCoordinator().ApplyDisplayAllOption(appSettings, ViewModel.Options, assetsManager, displayAllEnabled, projectContext))
        {
            BuildAssetStructures();
        }
    }

    private void OnEnablePreviewOptionChanged(bool enablePreviewEnabled)
    {
        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        GetSettingsCoordinator().ApplyEnablePreviewOption(appSettings, ViewModel.Options, enablePreviewEnabled, projectContext);
        if (!enablePreviewEnabled)
        {
            ClearPreview("Preview disabled");
        }
        else if (AssetListDataGrid.SelectedItem is AssetItem selected)
        {
            QueuePreviewAsset(selected, immediate: true);
        }
    }

    internal static bool ShouldShowPreviewInfoOverlay(bool displayInfoEnabled, string? previewInfoText)
        => SettingsCoordinator.ShouldShowPreviewInfoOverlay(displayInfoEnabled, previewInfoText);

    private void OnDisplayInfoOptionChanged(bool showInfo)
    {
        GetSettingsCoordinator().ApplyDisplayInfoOption(appSettings, ViewModel.Options, showInfo, projectContext);
        if (AssetListDataGrid.SelectedItem is AssetItem selected)
        {
            PreviewLabel.Text = showInfo
                ? $"{selected.TypeString}: {selected.Name}"
                : string.Empty;
            PreviewLabel.IsVisible = showInfo
                && !TextPreviewBox.IsVisible
                && !PreviewSession.HasDialoguePreview && !MediaPlayback.IsAudioActive && !MediaPlayback.IsVideoActive
                && (ImagePreviewBox == null || !ImagePreviewBox.IsVisible)
                && (TextureGLPreview == null || !TextureGLPreview.IsVisible)
                && (GLPreviewControl == null || !GLPreviewControl.IsVisible);
        }
    }

    private void OnUseDiskDecompressionCacheOptionChanged(bool enabled)
    {
        var status = GetSettingsCoordinator().ApplyDiskDecompressionCacheOption(
            appSettings,
            ViewModel.Options,
            assetsManager,
            enabled,
            GetCurrentCacheFolderPath(),
            projectContext);
        StatusStripUpdate(status);
    }

    private void OnAutoLoadCatalogDependenciesOptionChanged(bool enabled)
    {
        var status = GetSettingsCoordinator().ApplyAutoLoadCatalogDependenciesOption(
            appSettings,
            ViewModel.Options,
            assetsManager,
            enabled,
            projectContext);
        StatusStripUpdate(status);
    }

    private void OnAutoLoadExternalDependenciesOptionChanged(bool enabled)
    {
        var status = GetSettingsCoordinator().ApplyAutoLoadExternalDependenciesOption(
            appSettings,
            ViewModel.Options,
            assetsManager,
            enabled,
            projectContext);
        StatusStripUpdate(status);
    }

    private void OnShowErrorMessageOptionChanged(bool showErrorMessage)
        => GetSettingsCoordinator().ApplyShowErrorMessageOption(
            appSettings,
            ViewModel.Options,
            showErrorMessage,
            enabled => logger.ShowErrorMessage = enabled,
            projectContext);

    private async Task SetProjectRootCommandHandlerAsync()
    {
        var selectedFolder = await PickLoadFolderDialogAsync("Select project root");
        if (string.IsNullOrWhiteSpace(selectedFolder)) return;

        var status = GetSettingsCoordinator().ApplyProjectRoot(
            assetsManager,
            appSettings,
            ViewModel.Options,
            selectedFolder,
            SaveLoadFolder,
            projectContext);
        StatusStripUpdate(status);
    }

    private async Task ShowExportOptionsCommandHandlerAsync()
    {
        var (saved, status) = await GetSettingsCoordinator().ShowAndApplyExportOptionsAsync(
            appSettings,
            exportOptions,
            ViewModel.Options,
            ViewModel.DialogService,
            projectContext);
        if (saved && !string.IsNullOrWhiteSpace(status))
        {
            StatusStripUpdate(status);
        }
    }

    private void ResetFilterTypeMenu()
    {
        updatingFilterTypeMenu = true;
        while (filterTypeMenu.Items.Count > 1)
        {
            filterTypeMenu.Items.RemoveAt(1);
        }
        filterTypeAll.IsChecked = true;
        updatingFilterTypeMenu = false;
    }

    private void BuildFilterTypeMenu()
    {
        updatingFilterTypeMenu = true;
        var checkedTypes = GetFilterTypeItems()
            .Where(x => x.IsChecked == true && x.Tag is ClassIDType)
            .Select(x => (ClassIDType)x.Tag!)
            .ToHashSet();
        bool wasAllChecked = filterTypeAll.IsChecked == true;

        while (filterTypeMenu.Items.Count > 1)
        {
            filterTypeMenu.Items.RemoveAt(1);
        }

        var types = exportableAssetTypes
            .OrderBy(x => x.ToString());

        foreach (var type in types)
        {
            var item = new MenuItem
            {
                Header = type.ToString(),
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = checkedTypes.Contains(type),
                Tag = type,
                Command = ViewModel.ToggleFilterTypeCommand,
                CommandParameter = type
            };
            filterTypeMenu.Items.Add(item);
        }

        filterTypeAll.IsChecked = wasAllChecked || !GetFilterTypeItems().Any(x => x.IsChecked == true);
        updatingFilterTypeMenu = false;
    }

    private void ExecuteFilterTypeAllFromUi()
    {
        if (updatingFilterTypeMenu) return;

        PrioritizeUserInteraction();
        updatingFilterTypeMenu = true;
        if (filterTypeAll.IsChecked == true)
        {
            foreach (var item in GetFilterTypeItems())
            {
                item.IsChecked = false;
            }
        }
        updatingFilterTypeMenu = false;
        _ = FilterAssetListAsync(CancellationToken.None);
    }

    private void ExecuteToggleFilterTypeFromUi(ClassIDType type)
    {
        if (updatingFilterTypeMenu) return;

        PrioritizeUserInteraction();
        updatingFilterTypeMenu = true;
        filterTypeAll.IsChecked = !GetFilterTypeItems().Any(x => x.IsChecked == true);
        updatingFilterTypeMenu = false;
        _ = FilterAssetListAsync(CancellationToken.None);
    }

    private IEnumerable<MenuItem> GetFilterTypeItems()
    {
        return filterTypeMenu.Items
            .OfType<MenuItem>()
            .Where(x => x.Tag is ClassIDType);
    }
}
