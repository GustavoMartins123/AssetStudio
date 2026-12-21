#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;
using Object = AssetStudio.Object;

namespace AssetStudio.Avalonia;

public partial class MainWindow : Window
{
    private const int MaxPreviewTextChars = PreviewSessionViewModel.MaxPreviewTextChars;
    internal const string PreviewCacheBadgeBorderControlName = "PreviewCacheBadgeBorder";
    internal const string PreviewCacheBadgeTextControlName = "PreviewCacheBadgeText";

    private readonly PreviewLifecycleCoordinator _previewLifecycle = new();
    private readonly PreviewCoordinator _previewCoordinator = new();

    internal PreviewSessionViewModel PreviewSession => ViewModel.PreviewSession;
    internal MediaPlaybackViewModel MediaPlayback => ViewModel.MediaPlayback;
    private AsyncPreviewRequestCoordinator _previewRequestCoordinator => PreviewSession.PreviewCoordinator;
    private AsyncPreviewRequestCoordinator _dumpRequestCoordinator => PreviewSession.DumpCoordinator;

    internal string CurrentPreviewCacheBadgeText => PreviewSession.CacheBadgeText;
    internal bool IsPreviewCacheBadgeVisible => PreviewSession.IsCacheBadgeVisible;
    internal bool LastPreviewWasFromCache => PreviewSession.LastPreviewWasFromCache;
    internal string? LastPreviewSourceKind => PreviewSession.LastPreviewSourceKind;
    internal bool LastPreviewMaterialsLoading => PreviewSession.LastPreviewMaterialsLoading;

    private string? _lastPreviewedAssetUniqueId { get => _previewLifecycle.LastPreviewedAssetUniqueId; set => _previewLifecycle.LastPreviewedAssetUniqueId = value; }
    private bool _suppressNextRightTabSelectionPreview { get => _previewLifecycle.SuppressNextRightTabSelectionPreview; set => _previewLifecycle.SuppressNextRightTabSelectionPreview = value; }
    private bool _2dAnimWasPlayingBeforeTabSwitch { get => _previewLifecycle.TwoDAnimWasPlayingBeforeTabSwitch; set => _previewLifecycle.TwoDAnimWasPlayingBeforeTabSwitch = value; }
    private bool _scene3DAnimWasPlayingBeforeTabSwitch { get => _previewLifecycle.Scene3DAnimWasPlayingBeforeTabSwitch; set => _previewLifecycle.Scene3DAnimWasPlayingBeforeTabSwitch = value; }

    internal static string FormatPreviewCacheBadge(bool fromCache, string? sourceKind, bool materialsLoading = false) => PreviewLifecycleCoordinator.FormatPreviewCacheBadge(fromCache, sourceKind, materialsLoading);
    internal static bool ShouldShowPreviewCacheBadge(bool fromCache, bool materialsLoading = false) => PreviewLifecycleCoordinator.ShouldShowPreviewCacheBadge(fromCache, materialsLoading);
    internal void UpdatePreviewCacheBadge(bool fromCache, string? sourceKind = null, bool materialsLoading = false) => PreviewLifecycleCoordinator.UpdatePreviewCacheBadge(PreviewSession, fromCache, sourceKind, materialsLoading);
    internal void ClearPreviewCacheBadge() => PreviewLifecycleCoordinator.ClearPreviewCacheBadge(PreviewSession);
    private static void DispatchMediaPlaybackToUi(Action action) { if (Dispatcher.UIThread.CheckAccess()) action(); else Dispatcher.UIThread.Post(action); }
    private static string FormatMediaTime(long currentMs, long totalMs) => PreviewLifecycleCoordinator.FormatMediaTime(currentMs, totalMs);
    private static string GetPreviewAssetId(Object asset) => PreviewLifecycleCoordinator.GetPreviewAssetId(asset);
    internal static string TruncatePreviewText(string? text, string fallbackText = "") => PreviewSessionViewModel.TruncatePreviewText(text, fallbackText);
    private void SetTextWithTruncation(TextBox textBox, string? text, string fallbackText = "") => textBox.Text = TruncatePreviewText(text, fallbackText);

    private CancellationToken BeginAsyncPreviewRequest(out long requestId, out long previewVersion) =>
        _previewLifecycle.BeginAsyncPreviewRequest(PreviewSession, () => Volatile.Read(ref texturePreviewIdCounter), out requestId, out previewVersion);

    private bool IsPreviewRequestCurrent(long requestId, long previewVersion, CancellationToken token) =>
        _previewLifecycle.IsPreviewRequestCurrent(PreviewSession, requestId, previewVersion, () => Volatile.Read(ref texturePreviewIdCounter), token);

    private async void AssetListDataGrid_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (isRefreshingFilterList) return;
        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        _scene3DInspectOverrideTarget = null;
        if ((sender is DataGrid grid ? grid.SelectedItem : AssetListDataGrid.SelectedItem) is AssetItem assetItem)
        {
            var id = assetItem.Handle != null ? assetItem.Handle.UniqueID : assetItem.UniqueID;
            if (!string.Equals(_currentlySelectedUniqueID, id, StringComparison.Ordinal)) { PreviewSession.ShaderPreview.Clear(); PreviewSession.ClearComputeShaderPreview(); }
            _currentlySelectedUniqueID = id;
            RecordRecentAssetSelection(assetItem);
            if (RightTabControl.SelectedIndex == 1) await UpdateDumpForSelectedAsset();
            else if (RightTabControl.SelectedIndex == 2) await UpdateReferencesForActiveSelectionAsync();
            else if (RightTabControl.SelectedIndex == 3) await UpdateScriptForActiveSelectionAsync();
            UpdatePreloadWindow(assetItem);
            QueuePreviewAsset(assetItem);
            return;
        }

        _currentlySelectedUniqueID = null;
        _dumpRequestCoordinator.CancelCurrent(); _referencesRequestCoordinator.CancelCurrent(); _scriptRequestCoordinator.CancelCurrent();
        PreviewSession.DumpTextContent = string.Empty; PreviewSession.ClearReferences(); PreviewSession.ClearScript();
        CancelPendingPreview();
        if (!ViewModel.Scene3DPreview.IsSceneModeActive && !ViewModel.Scene3DPreview.IsLoading && !ViewModel.Live2DPreview.IsActive && !IsUiOrParticlePreviewActive)
            ClearPreview("Preview Panel");
        else if (!ViewModel.Scene3DPreview.IsLoading)
            ScheduleLazyLruEviction(keepAtLeastOne: false);
        lock (preloaderLock) { preloaderCts?.Cancel(); }
    }

    private void SuspendPreviewMediaAndTimersForHiddenTab()
    {
        try
        {
            if (FfmpegVideoPlayer?.IsPlaying == true) { ClearVideoAutoPlaySession(); FfmpegVideoPlayer.Pause(); if (MediaPlayback.IsVideoActive) MediaPlayback.SetPaused(); }
            _ffmpegVideoTimer?.Stop();
        }
        catch { }

        try
        {
            var audioService = _audioPlaybackService;
            if (audioService != null && audioService.HasActiveBackend && audioService.IsPlaying) { audioService.Pause(); if (MediaPlayback.IsAudioActive) MediaPlayback.SetPaused(); }
            _audioTimer?.Stop();
        }
        catch { }

        _2dAnimWasPlayingBeforeTabSwitch = _is2dAnimationPreviewActive && !_2dAnimPaused;
        if (_2dAnimWasPlayingBeforeTabSwitch) _2dAnimClock.Pause();
        _2dAnimTimer?.Stop(); _live2DPreviewTimer?.Stop();
        _scene3DAnimWasPlayingBeforeTabSwitch = _scene3DAnimationPlayback != null && _scene3DAnimationClock.IsPlaying;
        if (_scene3DAnimWasPlayingBeforeTabSwitch) _scene3DAnimationClock.Pause();
        _scene3DAnimationTimer?.Stop(); _scene3DShaderTimer?.Stop();
    }

    private void SuspendPreviewForHiddenTab()
    {
        if (PreviewSession.IsLoading || IsVideoPreparationInFlight()) _lastPreviewedAssetUniqueId = null;
        CancelPendingPreview(); SuspendPreviewMediaAndTimersForHiddenTab();
        GLPreviewControl?.SuspendForHiddenTab();
        if (SceneGpuPreviewHost != null) SceneGpuPreviewHost.IsVisible = false;
        if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
        SuspendUiAndParticlePreviewForHiddenTab();
    }

    private async void RightTabControl_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.Source != RightTabControl) return;
        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        if (RightTabControl.SelectedIndex == 1)
        {
            PreviewSession.ActiveRightTab = RightPanelTab.Dump; _referencesRequestCoordinator.CancelCurrent(); _scriptRequestCoordinator.CancelCurrent();
            SuspendPreviewForHiddenTab(); await UpdateDumpForSelectedAsset();
        }
        else if (RightTabControl.SelectedIndex == 2)
        {
            PreviewSession.ActiveRightTab = RightPanelTab.References; _dumpRequestCoordinator.CancelCurrent(); _scriptRequestCoordinator.CancelCurrent();
            SuspendPreviewForHiddenTab(); await UpdateReferencesForActiveSelectionAsync();
        }
        else if (RightTabControl.SelectedIndex == 3)
        {
            PreviewSession.ActiveRightTab = RightPanelTab.Script; _dumpRequestCoordinator.CancelCurrent(); _referencesRequestCoordinator.CancelCurrent();
            SuspendPreviewForHiddenTab(); await UpdateScriptForActiveSelectionAsync();
        }
        else if (RightTabControl.SelectedIndex == 0)
        {
            PreviewSession.ActiveRightTab = RightPanelTab.Preview;
            _dumpRequestCoordinator.CancelCurrent(); _referencesRequestCoordinator.CancelCurrent(); _scriptRequestCoordinator.CancelCurrent();
            if (_previewLifecycle.TryConsumeSuppressedRightTabSelection()) return;

            if (ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading) { ResumeScene3DPreviewForVisibleTab(); return; }
            if (ViewModel.Live2DPreview.IsActive) { ResumeLive2DPreviewForVisibleTab(); return; }
            if (IsUiOrParticlePreviewActive) { ResumeUiAndParticlePreviewAfterHiddenTab(); return; }

            if (_previewLifecycle.CanResumeCurrentPreviewAsset(_currentlySelectedUniqueID))
            {
                GLPreviewControl?.ResumeAfterHiddenTab();
                if (SceneGpuPreviewHost != null && GLPreviewControl?.NativeMeshPresentationActive == true) SceneGpuPreviewHost.IsVisible = true;
                TextureGLPreview?.RequestNextFrameRendering();
                if (_2dAnimWasPlayingBeforeTabSwitch && _is2dAnimationPreviewActive && !_2dAnimPaused) { _2dAnimWasPlayingBeforeTabSwitch = false; _2dAnimClock.Resume(); _2dAnimTimer?.Start(); }
            }
            else PreviewSelectedAssetImmediately();
        }
    }

    private void ResumeScene3DPreviewForVisibleTab()
    {
        TextPreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
        if (ImagePreviewBox != null) ImagePreviewBox.IsVisible = false;
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        if (GLPreviewControl != null)
        {
            GLPreviewControl.IsVisible = true;
            bool loading = ViewModel.Scene3DPreview.IsLoading || _deferScene3DShaderViewStartDuringSceneLoad;
            if (!loading) GLPreviewControl.ResumeAfterHiddenTab();
            bool showNativeScene = !loading && GLPreviewControl.NativeScenePresentationActive && ViewModel.Scene3DPreview.IsShaderViewEnabled
                && MeshPreviewControl.IsSceneShaderCompositeAllowed(GetActiveScene3DDisplayMode()) && !ViewModel.Scene3DPreview.IsMeshDebugModeActive;
            if (SceneGpuPreviewHost != null) { SceneGpuPreviewHost.IsVisible = showNativeScene; if (showNativeScene) _sceneSurfaces.Current?.Resize(); }
            SyncSceneOverlayHostVisibility(allowOverlay: showNativeScene);
        }
        if (_scene3DShaderWorker != null && !ViewModel.Scene3DPreview.IsLoading && !_deferScene3DShaderViewStartDuringSceneLoad) { EnsureScene3DShaderFrameLoopRunning(); TickScene3DShaderView(); }
        if (_scene3DAnimWasPlayingBeforeTabSwitch && _scene3DAnimationPlayback != null) { _scene3DAnimWasPlayingBeforeTabSwitch = false; ApplyScene3DAnimationTime(_scene3DAnimationClock.Play(), render: false); }
    }

    private void ResumeLive2DPreviewForVisibleTab()
    {
        TextPreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
        if (ImagePreviewBox != null) ImagePreviewBox.IsVisible = false;
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
        if (SceneGpuPreviewHost != null) SceneGpuPreviewHost.IsVisible = false;
        if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
        _live2DLastTickUtc = DateTime.UtcNow; _live2DPreviewTimer?.Start(); RenderLive2DPreviewFrame();
    }

    private void CancelPendingPreview() =>
        _previewLifecycle.CancelPendingPreview(_previewResolutionCoordinator, PreviewSession, CancelVideoPreviewLoad, () => Interlocked.Increment(ref texturePreviewIdCounter));

    private void PreviewSelectedAssetImmediately()
    {
        if (AssetListDataGrid.SelectedItem is not AssetItem assetItem)
        {
            if (ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading || ViewModel.Live2DPreview.IsActive || IsUiOrParticlePreviewActive) return;
            ClearPreview("Preview Panel");
            return;
        }
        CancelPendingPreview(); QueuePreviewAsset(assetItem, immediate: true);
    }

    private void QueuePreviewAsset(AssetItem assetItem, bool immediate = false)
    {
        if (RightTabControl.SelectedIndex != 0 || IsWindowClosingOrClosed) return;
        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        _previewRequestCoordinator.CancelCurrent(); _animationPreviewCoordinator.CancelCurrent();
        OnPreviewAssetQueuedForVideo(assetItem);
        var previewId = Interlocked.Increment(ref texturePreviewIdCounter);
        if (PreviewLabel != null) { PreviewLabel.IsVisible = ViewModel.Options.DisplayInfo; PreviewLabel.Text = ViewModel.Options.DisplayInfo ? $"{assetItem.DisplayType}: {assetItem.Name}" : string.Empty; }
        _ = _previewCoordinator.RunQueuedPreviewResolutionAsync(
            _previewResolutionCoordinator, assetItem, immediate ? TimeSpan.Zero : TimeSpan.FromMilliseconds(PreviewDebounceMilliseconds),
            () => PrioritizeUserInteraction(UserPreviewPriorityMilliseconds), ResolveAssetForPreview, () => IsWindowClosingOrClosed,
            msg => logger.Log(LoggerEvent.Error, msg),
            err => Dispatcher.UIThread.Post(() => { if (!IsWindowClosingOrClosed && previewId == Volatile.Read(ref texturePreviewIdCounter) && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem)) StatusStripUpdate($"Preview error: {err}"); }),
            async resolved => await Dispatcher.UIThread.InvokeAsync(() => { if (!IsWindowClosingOrClosed && previewId == Volatile.Read(ref texturePreviewIdCounter) && RightTabControl.SelectedIndex == 0 && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem)) PreviewAsset(assetItem, resolved, assetResolutionAttempted: true); }));
    }

    private bool IsInspectionTargetStillCurrent(AssetItem assetItem, bool isScene3DTarget, Scene3DRenderItem? pickedItemSnapshot) =>
        isScene3DTarget ? ViewModel.Scene3DPreview.IsSceneModeActive && ReferenceEquals(ViewModel.Scene3DPreview.SelectedItem, pickedItemSnapshot) : ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem);

    private async Task UpdateReferencesForActiveSelectionAsync()
    {
        var (target, isScene3DTarget, pickedItemSnapshot) = await ResolveInspectionTargetForRightTabAsync(preferScriptComponent: false);
        if (isScene3DTarget && target != null) await UpdateReferencesForAssetAsync(target, true, pickedItemSnapshot);
        else if (AssetListDataGrid.SelectedItem is AssetItem selected) await UpdateReferencesForAssetAsync(selected, false, null);
        else PreviewSession.ClearReferences();
    }

    private async Task UpdateScriptForActiveSelectionAsync()
    {
        var (target, isScene3DTarget, _) = await ResolveInspectionTargetForRightTabAsync(preferScriptComponent: true);
        if (isScene3DTarget && target != null) await UpdateScriptForSelectedAssetAsync(overrideAsset: target);
        else await UpdateScriptForSelectedAssetAsync();
    }

    private async Task UpdateDumpForSelectedAsset()
    {
        var (assetItem, isScene3DTarget, pickedItemSnapshot) = await ResolveInspectionTargetForRightTabAsync(preferScriptComponent: false);
        if (assetItem == null) { PreviewSession.CancelPendingDump(); PreviewSession.DumpTextContent = string.Empty; return; }
        var token = PreviewSession.BeginDumpRequest(out var requestId, "Loading dump...");
        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        try
        {
            var outcome = await _previewCoordinator.LoadDumpForAssetAsync(assetItem, assetsManager, EnsureLazyAssetReadyForPreview, MonoBehaviourToTypeTree,
                () => Interlocked.Increment(ref foregroundLazyLoadCount), () => Interlocked.Decrement(ref foregroundLazyLoadCount), token);
            if (token.IsCancellationRequested || !_dumpRequestCoordinator.IsCurrent(requestId) || !IsInspectionTargetStillCurrent(assetItem, isScene3DTarget, pickedItemSnapshot)) return;
            if (!outcome.IsSuccess) PreviewSession.FailDumpRequest(requestId, outcome.ErrorMessage ?? "Dump failed.");
            else PreviewSession.CompleteDumpRequest(requestId, outcome.IsEmpty ? null : outcome.DumpText, "No Dump Available", truncate: false);
        }
        catch (OperationCanceledException) { }
    }

    private Task<string?> DumpAsset(Object asset, CancellationToken cancellationToken = default) => _previewCoordinator.DumpAssetAsync(asset, MonoBehaviourToTypeTree, cancellationToken);
    private Task<TypeTree> MonoBehaviourToTypeTree(MonoBehaviour monoBehaviour, CancellationToken cancellationToken = default) => _previewCoordinator.ConvertMonoBehaviourToTypeTreeAsync(assemblyLoader, monoBehaviour, EnsureAssemblyLoaderReadyAsync, cancellationToken);
    private Object? ResolveAssetForPreview(AssetItem assetItem) => _previewCoordinator.ResolveAssetForPreview(assetsManager, assetItem, EnsureLazyAssetReadyForPreview, () => Interlocked.Increment(ref foregroundLazyLoadCount), () => Interlocked.Decrement(ref foregroundLazyLoadCount), msg => logger.Log(LoggerEvent.Error, msg));
    private void PreviewPrefabInstanceAsync(AssetItem assetItem, Object prefab, string fbxHeader) => PreviewPrefabOrGameObject3DAsync(assetItem, null, prefab, fbxHeader);
    private void PreviewGameObject3DAsync(AssetItem assetItem, GameObject gameObject, string fbxHeader) => PreviewPrefabOrGameObject3DAsync(assetItem, gameObject, null, fbxHeader);

    private Task EnsureAssemblyLoaderReadyAsync(CancellationToken cancellationToken = default) =>
        _previewCoordinator.EnsureAssemblyLoaderReadyAsync(assemblyLoader, _previewLifecycle.AssemblyLoaderGate, _currentProjectAnalysis?.Report?.BackupManagedDirectory,
            GetCurrentCacheFolderPath(), assetsManager.ProjectRoot,
            () => Dispatcher.UIThread.CheckAccess() ? PickAssemblyFolderOnUiThreadAsync() : Dispatcher.UIThread.InvokeAsync(PickAssemblyFolderOnUiThreadAsync),
            dir => _lastLoadedAssemblyDirectory = dir, cancellationToken);

    private async Task<string?> PickAssemblyFolderOnUiThreadAsync()
    {
        var localPath = await PickLoadFolderDialogAsync("Select Assembly Folder");
        if (string.IsNullOrWhiteSpace(localPath)) return null;
        _lastLoadedAssemblyDirectory = localPath; SaveLoadFolder(localPath); return localPath;
    }

    private void PreviewPrefabOrGameObject3DAsync(AssetItem assetItem, GameObject? directGameObject, Object? prefabAsset, string fbxHeader)
    {
        bool isPrefab = prefabAsset != null; string kindLabel = isPrefab ? "prefab" : "GameObject";
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.ActivateSurface(isPrefab ? PreviewSurfaceKind.Prefab : PreviewSurfaceKind.Mesh3D, assetItem, isLoading: true, loadingStatusText: $"Loading {kindLabel} 3D preview: {assetItem.Name}...");
        PreviewSession.TextContent = $"Loading {kindLabel} preview..."; TextPreviewBox.Text = PreviewSession.TextContent; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false;
        StatusStripUpdate($"Loading {kindLabel} preview: {assetItem.Name}...");
        bool includeInfo = ViewModel.Options.DisplayInfo;
        var cacheFolder = GetCurrentCacheFolderPath();
        string? cacheSignature = currentScanResult != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder) ? _sqliteCache.GetFolderSignature(currentScanResult) : null;
        var ctx = new Prefab3DPreviewPrepareContext(
            assetItem, directGameObject, prefabAsset, fbxHeader, includeInfo, cacheFolder, cacheSignature,
            (pptr, sf) => sf != null ? ResolvePPtr(pptr, sf) : null, ResolveScene3DAssetItem, ResolveAssetForPreview, sf => EnsureLocalHierarchyObjectsLoadedForFile(sf),
            TraverseGameObjectHierarchy, FindMaterialHandleForPPtr, ResolveSemanticRelationHandleForPreview,
            ResolveUnifiedPbrSurfaceForMaterial, TryLoadResolvedMeshMaterialsForPreview, BuildUnifiedPbrSurfaceFromResolvedSlot, FormatPrefabCore,
            (item, go) => TryOpenUiOrParticlePreviewForNonMeshGameObjectBackground(item, go, requestId, previewVersion, token));

        _ = _previewCoordinator.RunPrefabOrGameObject3DPreviewAsync(
            ctx, () => !IsWindowClosingOrClosed && IsPreviewRequestCurrent(requestId, previewVersion, token), msg => logger.Log(LoggerEvent.Error, msg),
            (result, signalUiApplied) => Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (!IsPreviewRequestCurrent(requestId, previewVersion, token)) return;
                    PreviewSession.ActivateSurface(isPrefab ? PreviewSurfaceKind.Prefab : PreviewSurfaceKind.Mesh3D, assetItem, isLoading: false);
                    PreviewSession.PreviewMetadataSummary = result.OverlayInfo; TextPreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
                    if (GLPreviewControl != null && result.Snapshot != null)
                    {
                        currentPreviewMesh = result.PrimaryMesh; GLPreviewControl.LoadUnifiedAssetScene(result.Snapshot); GLPreviewControl.IsVisible = true;
                        if (result.AllSurfaces != null) BuildMeshMaterialControlsFromUnifiedSurfaces(result.AllSurfaces);
                        ShowPreviewGeometryControls(showBoneControls: false); GLPreviewControl.Focus();
                    }
                    if (includeInfo && !string.IsNullOrEmpty(result.OverlayInfo)) SetPreviewInfoOverlay(result.OverlayInfo);
                    StatusStripUpdate($"OpenGL PBR Preview | {(isPrefab ? "Prefab" : "GameObject")}: {result.Title} | Parts: {result.UnifiedPartCount} | {result.Snapshot?.UniqueTextureCount ?? 0} PBR texture(s)");
                }
                finally { signalUiApplied(); }
            }),
            (snapshot, shouldCancel) => StreamSnapshotTexturesToGpu(snapshot, shouldCancel),
            (kind, text, status) => PostTextFallbackResult(assetItem, kind, requestId, previewVersion, token, text, status), token);
    }

    private void PostTextFallbackResult(AssetItem assetItem, PreviewSurfaceKind surfaceKind, long requestId, long previewVersion, CancellationToken token, string text, string status) =>
        Dispatcher.UIThread.Post(() => { if (!IsPreviewRequestCurrent(requestId, previewVersion, token)) return; PreviewSession.ShowTextPreview(text, surfaceKind, assetItem, truncate: false); TextPreviewBox.Text = text; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false; StatusStripUpdate(status); });

    private void PreviewDefaultDumpAsync(AssetItem assetItem, Object asset, string fbxHeader)
    {
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Text, assetItem, isLoading: true, loadingStatusText: $"Loading asset preview: {assetItem.Name}...");
        PreviewSession.TextContent = "Loading asset preview..."; TextPreviewBox.Text = PreviewSession.TextContent; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false;
        _ = _previewCoordinator.RunDefaultDumpPreviewAsync(
            assetItem, asset, fbxHeader, msg => logger.Log(LoggerEvent.Error, msg),
            truncated => Dispatcher.UIThread.Post(() => { if (!IsPreviewRequestCurrent(requestId, previewVersion, token)) return; PreviewSession.ShowTextPreview(truncated ?? string.Empty, truncated != null ? PreviewSurfaceKind.Text : PreviewSurfaceKind.None, assetItem, truncate: false); TextPreviewBox.Text = truncated ?? string.Empty; TextPreviewBox.IsVisible = truncated != null; PreviewLabel.IsVisible = truncated == null && ViewModel.Options.DisplayInfo; }),
            (errText, status) => PostTextFallbackResult(assetItem, PreviewSurfaceKind.Text, requestId, previewVersion, token, errText, status), token);
    }

    private void PreviewAsset(AssetItem assetItem, Object? resolvedAsset = null, bool assetResolutionAttempted = false)
    {
        if (DeferUntilScene3DSessionResolved(() => PreviewAsset(assetItem, resolvedAsset, assetResolutionAttempted))) return;
        _previewRequestCoordinator.CancelCurrent(); _animationPreviewCoordinator.CancelCurrent(); _previewLifecycle.ResetTabResumeFlags();
        PreviewSession.ShaderPreview.Clear(); PreviewSession.ClearComputeShaderPreview();
        Interlocked.Increment(ref texturePreviewIdCounter);
        var assetKey = assetItem.Handle != null ? assetItem.Handle.UniqueID : assetItem.UniqueID;
        _lastPreviewedAssetUniqueId = assetKey;
        if (!ViewModel.Options.EnablePreview) { ClearPreview("Preview disabled"); return; }

        var asset = assetResolutionAttempted ? resolvedAsset : (resolvedAsset ?? ResolveAssetForPreview(assetItem));
        if (asset == null) { ClearPreview("Preview Panel"); SetTextWithTruncation(TextPreviewBox, PreviewCoordinator.BuildPreviewUnavailableMessage(assetItem)); TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false; StatusStripUpdate($"Preview unavailable for {assetItem.Name}."); return; }

        var capability = PreviewCoordinator.AssessAssetCapability(asset);
        _previewLifecycle.BeginPreviewScope(assetItem.DisplayType, assetKey ?? string.Empty);
        PreparePreviewSurfacesForAsset(capability);
        ScheduleLazyLruEviction(keepAtLeastOne: true);
        PreviewLabel.IsVisible = ViewModel.Options.DisplayInfo;
        PreviewLabel.Text = ViewModel.Options.DisplayInfo ? $"{assetItem.DisplayType}: {assetItem.Name}" : string.Empty;
        try { DispatchAssetPreview(capability.Kind, assetItem, asset, PreviewCoordinator.BuildFbxSubAssetHeader(assetItem)); }
        catch (Exception ex) { HandlePreviewDispatchError(assetItem, ex); }
    }

    private void PreparePreviewSurfacesForAsset(PreviewCapabilityAssessment capability)
    {
        ClearScene3DAndLive2DPreviewState(); PreviewSession.ClearGameObjectInspector();
        TextPreviewBox.IsVisible = false; TextPreviewBox.FontFamily = global::Avalonia.Media.FontFamily.Default; TextPreviewBox.FontSize = 14; ClearTextAssetPreview();
        if (ImagePreviewBox != null) { ImagePreviewBox.Source = null; ImagePreviewBox.IsVisible = false; }
        if (GLPreviewControl != null && !capability.KeepGlControlVisible) GLPreviewControl.IsVisible = false;
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        ClearPreviewInfoOverlay(); if (!capability.KeepAudioSession) AudioReset(); if (!capability.KeepVideoSession) VideoReset();
        ClearMeshMaterialControls(); ClearPreviewCandidateControls(); ClearPreviewCacheBadge(); PreviewSession.ClearShaderPreviewDiagnostic();
        Stop2DAnimation(); HideAnimationPlayback(); GLPreviewControl?.StopAnimation();
        if (GLPreviewControl != null && !capability.KeepAvatarCompositeBuffers) GLPreviewControl.ClearAvatarCompositeAndMediaBuffers();
        currentPreviewMesh = null; currentPreviewAvatar = null; currentPreviewAnimationClip = null; currentPreviewTexture = null; currentPreviewSprite = null;
        ResetTextureArrayPreview(); ResetTextureMipmapPreview(); currentPreviewAudioClip = null; currentPreviewVideoClip = null;
    }

    private void DispatchAssetPreview(PreviewDispatchKind kind, AssetItem assetItem, Object asset, string fbxHeader)
    {
        switch (kind)
        {
            case PreviewDispatchKind.AudioClip: PreviewAudioClip(assetItem, (AudioClip)asset); break;
            case PreviewDispatchKind.Texture2D: PreviewTexture2D(assetItem, (Texture2D)asset); break;
            case PreviewDispatchKind.Texture2DArray: PreviewTexture2DArray(assetItem, new Texture2DArrayConverter((Texture2DArray)asset)); break;
            case PreviewDispatchKind.Cubemap: PreviewTexture2DArray(assetItem, Texture2DArrayConverter.FromCubemap((Cubemap)asset)); break;
            case PreviewDispatchKind.Sprite: PreviewSprite(assetItem, (Sprite)asset); break;
            case PreviewDispatchKind.Font: PreviewFont(assetItem, (AssetStudio.Font)asset); break;
            case PreviewDispatchKind.Material: PreviewMaterial(assetItem, (Material)asset); break;
            case PreviewDispatchKind.TextAsset: PreviewTextAsset(assetItem, (TextAsset)asset, fbxHeader); break;
            case PreviewDispatchKind.Shader: PreviewShader(assetItem, (Shader)asset); break;
            case PreviewDispatchKind.ComputeShader: ShowComputeShaderPreview(assetItem, asset); break;
            case PreviewDispatchKind.MonoBehaviour: PreviewMonoBehaviour(assetItem, (MonoBehaviour)asset, fbxHeader); break;
            case PreviewDispatchKind.MonoScript: PreviewMonoScript(assetItem, (MonoScript)asset); break;
            case PreviewDispatchKind.Mesh: PreviewMesh(assetItem, (Mesh)asset); break;
            case PreviewDispatchKind.GameObject: PreviewGameObject3DAsync(assetItem, (GameObject)asset, fbxHeader); break;
            case PreviewDispatchKind.PrefabInstance: PreviewPrefabInstanceAsync(assetItem, asset, fbxHeader); break;
            case PreviewDispatchKind.VideoClip: PreviewVideoClip(assetItem, (VideoClip)asset); break;
            case PreviewDispatchKind.VideoPlayer: PreviewVideoPlayer(assetItem, (VideoPlayer)asset); break;
            case PreviewDispatchKind.MovieTexture: PreviewMovieTexture(assetItem, (MovieTexture)asset); break;
            case PreviewDispatchKind.AnimatorGraph: PreviewAnimatorGraph(asset); break;
            case PreviewDispatchKind.Avatar: PreviewAvatar((Avatar)asset); break;
            case PreviewDispatchKind.AnimationClip: PreviewAnimationClip((AnimationClip)asset); break;
            case PreviewDispatchKind.UiObject: PreviewUiObjectAsync(assetItem, asset); break;
            case PreviewDispatchKind.ParticleObject: PreviewParticleObjectAsync(assetItem, asset); break;
            default: PreviewDefaultDumpAsync(assetItem, asset, fbxHeader); break;
        }
    }

    private void HandlePreviewDispatchError(AssetItem assetItem, Exception ex)
    {
        logger.Log(LoggerEvent.Error, $"Error displaying preview for {assetItem.Name}: {ex.Message}"); StatusStripUpdate($"Preview error: {ex.Message}");
        if (GLPreviewControl != null) GLPreviewControl.IsVisible = false; if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        if (ImagePreviewBox != null) { ImagePreviewBox.Source = null; ImagePreviewBox.IsVisible = false; }
        ClearTextAssetPreview(); SetTextWithTruncation(TextPreviewBox, PreviewCoordinator.BuildPreviewErrorMessage(assetItem, ex));
        TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false;
    }
}
