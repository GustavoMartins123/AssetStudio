#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia;

public partial class MainWindow : IScene3DHost, ILive2DAndEditPreviewHost
{
    private Scene3DCoordinator? _scene3DCoordinator;
    private Live2DAndEditPreviewCoordinator? _live2DAndEditCoordinator;
    private DispatcherTimer? _live2DPreviewTimer;
    private DateTime _live2DLastTickUtc;
    private WriteableBitmap? _live2DDisplayBitmap;
    private bool _live2DWasPlayingBeforeTabSwitch;

    private bool _scene3DPreviewHooksAttached;
    private bool _live2DPreviewHooksAttached;

    private Live2DAndEditPreviewCoordinator Live2DAndEdit => _live2DAndEditCoordinator ??= new Live2DAndEditPreviewCoordinator(this);

    private Scene3DCoordinator Scene3D =>
        _scene3DCoordinator ??= new Scene3DCoordinator(new Scene3DSessionState(), this);

    private bool IsScene3DAssetStreamingActive => _scene3DCoordinator?.State.Streams.IsAssetStreamingActive ?? false;
    private bool IsScene3DMeshStreamingActive => _scene3DCoordinator?.State.Streams.IsMeshStreamingActive ?? false;

    private void InitializeScene3DAndLive2DPreviewHooks()
    {
        InitializeScene3DSessionEditHooks();
        InitializeScene3DAnimationHooks();
        InitializeScene3DShaderViewHooks();
        InitializeUiAndParticlePreviewHooks();

        if (!_scene3DPreviewHooksAttached)
        {
            _scene3DPreviewHooksAttached = true;
            ViewModel.Scene3DPreview.FiltersChanged += OnScene3DFiltersChanged;
            ViewModel.Scene3DPreview.ResetCameraRequested += OnScene3DResetCameraRequested;
            ViewModel.Scene3DPreview.CameraChanged += OnScene3DCameraChanged;
            ViewModel.Scene3DPreview.CancelLoadingRequested += OnScene3DCancelLoadingRequested;
            ViewModel.Scene3DPreview.ExitSceneModeRequested += OnExitScene3DModeRequested;
        }

        InitializeLive2DPreviewHooks();
    }

    private void UnwireScene3DAndLive2DPreviewHooks()
    {
        UnwireScene3DSessionEditHooks();
        UnwireScene3DAnimationHooks();
        UnwireScene3DShaderViewHooks();
        UnwireUiAndParticlePreviewHooks();
        UnwireLive2DPreviewHooks();

        if (_scene3DPreviewHooksAttached)
        {
            _scene3DPreviewHooksAttached = false;
            ViewModel.Scene3DPreview.FiltersChanged -= OnScene3DFiltersChanged;
            ViewModel.Scene3DPreview.ResetCameraRequested -= OnScene3DResetCameraRequested;
            ViewModel.Scene3DPreview.CameraChanged -= OnScene3DCameraChanged;
            ViewModel.Scene3DPreview.CancelLoadingRequested -= OnScene3DCancelLoadingRequested;
            ViewModel.Scene3DPreview.ExitSceneModeRequested -= OnExitScene3DModeRequested;
        }
    }

    private void OnScene3DFiltersChanged()
    {
        GLPreviewControl?.SyncScene3DSettingsFromViewModel();
        if (!_deferScene3DShaderViewStartDuringSceneLoad
            && ViewModel.Scene3DPreview.IsSceneModeActive
            && ViewModel.Scene3DPreview.IsShaderViewEnabled
            && !IsWindowClosingOrClosed)
        {
            TickScene3DShaderView();
        }
    }

    private void OnScene3DResetCameraRequested() => GLPreviewControl?.ResetSceneFreeCamera();
    private void OnScene3DCameraChanged() => GLPreviewControl?.ApplySelectedSceneCamera();

    private void OnScene3DCancelLoadingRequested()
    {
        CancelPendingScene3DPreview();
        ResumeScene3DShaderViewAfterAbortedTransition();
    }

    private void OnExitScene3DModeRequested()
    {
        _activeScene3DTabState = null;
        CloseAllDockedEditors(restoreLivePreview: true);
        ResetScene3DSessionEdits(stopShaderView: false);
        CancelPendingScene3DPreview();
        GLPreviewControl.ClearScene3DMode();
        GLPreviewControl.IsVisible = false;
        if (SceneGpuPreviewHost != null) SceneGpuPreviewHost.IsVisible = false;
        if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
        PreviewLabel.IsVisible = true;
        if (!IsSuppressingWorkspaceTabFeedback && ViewModel.WorkspaceTabs.ActiveTab?.HasScene3D == true)
        {
            ViewModel.WorkspaceTabs.ClearContent(persist: true);
        }
    }

    private void InitializeLive2DPreviewHooks()
    {
        if (_live2DPreviewHooksAttached)
        {
            return;
        }

        _live2DPreviewHooksAttached = true;
        ViewModel.Live2DPreview.FrameInvalidated += RenderLive2DPreviewFrame;
        ViewModel.Live2DPreview.CloseRequested += OnLive2DCloseRequested;
        if (Live2DPreviewViewport != null)
        {
            Live2DPreviewViewport.PointerPressed += Live2DPreviewViewport_PointerPressed;
            Live2DPreviewViewport.PointerReleased += Live2DPreviewViewport_PointerReleased;
            Live2DPreviewViewport.PointerMoved += Live2DPreviewViewport_PointerMoved;
            Live2DPreviewViewport.PointerWheelChanged += Live2DPreviewViewport_PointerWheelChanged;
        }
        _live2DPreviewTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _live2DPreviewTimer.Tick -= OnLive2DPreviewTimerTick;
        _live2DPreviewTimer.Tick += OnLive2DPreviewTimerTick;
    }

    private void UnwireLive2DPreviewHooks()
    {
        if (_live2DPreviewHooksAttached)
        {
            _live2DPreviewHooksAttached = false;
            ViewModel.Live2DPreview.FrameInvalidated -= RenderLive2DPreviewFrame;
            ViewModel.Live2DPreview.CloseRequested -= OnLive2DCloseRequested;
            if (Live2DPreviewViewport != null)
            {
                Live2DPreviewViewport.PointerPressed -= Live2DPreviewViewport_PointerPressed;
                Live2DPreviewViewport.PointerReleased -= Live2DPreviewViewport_PointerReleased;
                Live2DPreviewViewport.PointerMoved -= Live2DPreviewViewport_PointerMoved;
                Live2DPreviewViewport.PointerWheelChanged -= Live2DPreviewViewport_PointerWheelChanged;
            }
        }

        StopAndDetachLive2DPreviewTimer();
    }

    private void StopAndDetachLive2DPreviewTimer()
    {
        if (_live2DPreviewTimer != null)
        {
            _live2DPreviewTimer.Stop();
            _live2DPreviewTimer.Tick -= OnLive2DPreviewTimerTick;
            _live2DPreviewTimer = null;
        }
    }

    private void OnLive2DCloseRequested()
    {
        _live2DPreviewTimer?.Stop();
        DisposeLive2DDisplayBitmap();
        PreviewLabel.IsVisible = true;
    }

    private void OnLive2DPreviewTimerTick(object? sender, EventArgs e)
    {
        if (_tabSuspensionCoordinator.IsSuspended
            || WindowState == global::Avalonia.Controls.WindowState.Minimized
            || !IsVisible
            || Live2DPreviewViewport is { IsEffectivelyVisible: false }
            || !Live2DAndEdit.TryStepLive2DAnimationFrame(IsWindowClosingOrClosed, ViewModel.Live2DPreview, ref _live2DLastTickUtc))
        {
            _live2DPreviewTimer?.Stop();
        }
    }

    private void DisposeLive2DDisplayBitmap()
    {
        if (Live2DPreviewImage != null)
        {
            Live2DPreviewImage.Source = null;
        }

        var bitmap = _live2DDisplayBitmap;
        _live2DDisplayBitmap = null;
        bitmap?.Dispose();
    }

    private void CancelPendingScene3DPreview() => _scene3DCoordinator?.CancelPendingPreview();

    internal void ClearScene3DAndLive2DPreviewState()
    {
        _activeScene3DTabState = null;
        _scene3DAnimWasPlayingBeforeTabSwitch = false;
        _live2DWasPlayingBeforeTabSwitch = false;
        CloseAllDockedEditors(restoreLivePreview: true);
        bool willClearScene = ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading;
        ResetScene3DSessionEdits(stopShaderView: !willClearScene);
        CancelPendingScene3DPreview();
        if (willClearScene)
        {
            ViewModel.Scene3DPreview.ClearScene();
            GLPreviewControl?.ClearScene3DMode();
        }
        else if (GLPreviewControl?.IsUnifiedAssetPreviewActive == true)
        {
            GLPreviewControl.ClearScene3DMode();
        }
        if (ViewModel.Live2DPreview.IsActive)
        {
            ViewModel.Live2DPreview.IsActive = false;
            _live2DPreviewTimer?.Stop();
        }
        DisposeLive2DDisplayBitmap();
        ClearUiAndParticlePreviewState();
    }

    internal Task OpenFullScene3DPreviewCommandHandlerAsync()
        => PreviewSceneHierarchyNodeIn3DAsync(selectedNode: null, entireScene: true);

    internal Task PreviewSceneHierarchyNodeIn3DAsync(GameObjectNode? selectedNode, bool entireScene)
        => PreviewSceneHierarchyNodeIn3DAsync(selectedNode, entireScene, restoreSceneState: null, skipWorkspaceTabUpdate: false);

    internal async Task PreviewSceneHierarchyNodeIn3DAsync(
        GameObjectNode? selectedNode,
        bool entireScene,
        WorkspaceTabScene3DState? restoreSceneState,
        bool skipWorkspaceTabUpdate)
    {
        if (IsWindowClosingOrClosed) return;
        if (!skipWorkspaceTabUpdate || (_scene3DSessionEdits.HasPendingEdits && !Scene3D.State.LeavePromptActive))
        {
            if (!await ConfirmLeaveScene3DSessionAsync() || IsWindowClosingOrClosed) return;
        }

        var targetNode = ResolveScene3DPreviewTargetNode(selectedNode, skipWorkspaceTabUpdate);
        var loadedFilesSnapshot = assetsManager.assetsFileList.ToList();
        if (targetNode == null && loadedFilesSnapshot.Count == 0 && string.IsNullOrWhiteSpace(restoreSceneState?.SceneCacheKey))
        {
            const string msg = "Select a scene or GameObject in Scene Hierarchy and click 'Preview 3D', or load a scene/bundle first.";
            StatusStripUpdate(msg);
            if (!skipWorkspaceTabUpdate) await ViewModel.DialogService.ShowMessageAsync("Full-Scene 3D Preview", msg);
            return;
        }

        var buildReq = CreateScene3DSnapshotBuildRequest(targetNode, entireScene, restoreSceneState, loadedFilesSnapshot);
        CancelPendingScene3DPreview();
        var capturedToken = CaptureCurrentExecutionToken();
        var sessionLinkedCts = _projectSessionScope != null
            ? _projectSessionScope.CreateLinkedCancellationTokenSource()
            : new CancellationTokenSource();
        var cts = Scene3D.State.Streams.ReplacePreviewCts(sessionLinkedCts)!;
        var token = cts.Token;
        var generation = Scene3D.State.Streams.Generation;
        bool previewFinishedLoading = false;

        void ReportPreviewLoading(int percent, string status)
        {
            if (token.IsCancellationRequested || Volatile.Read(ref previewFinishedLoading)) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (IsWindowClosingOrClosed
                    || token.IsCancellationRequested
                    || Volatile.Read(ref previewFinishedLoading)
                    || !IsExecutionTokenCurrentForActiveContext(capturedToken))
                {
                    return;
                }
                ViewModel.Scene3DPreview.UpdateLoadingProgress(percent, status);
                StatusStripUpdate(status);
            }, DispatcherPriority.Background);
        }

        _lastPreviewedAssetUniqueId = null;
        _2dAnimWasPlayingBeforeTabSwitch = false;
        _scene3DAnimWasPlayingBeforeTabSwitch = false;
        CancelPendingPreview();
        CloseAllDockedEditors(restoreLivePreview: false);
        VideoReset();
        AudioReset();
        Stop2DAnimation();
        HideAnimationPlayback();
        ClearTextAssetPreview();
        PreviewSession.ClearMonoBehaviourTree();
        PreviewSession.ClearGameObjectInspector();
        ClearPreviewOverlaysAndControls();
        ClearCurrentPreviewAssetPins();
        ViewModel.Live2DPreview.IsActive = false;
        _live2DPreviewTimer?.Stop();
        ClearUiAndParticlePreviewState();
        GLPreviewControl.ClearNativeMeshPresentation();
        GLPreviewControl.StopAnimation();
        PauseScene3DShaderViewForSceneTransition();
        PreparePreviewSurfaceForScene3DLoad();

        ViewModel.Scene3DPreview.BeginLoading($"Loading 3D Preview: {buildReq.Title}", $"Preparing scene{buildReq.InitialCountHint}...");
        StatusStripUpdate($"Loading 3D preview for '{buildReq.Title}'{buildReq.InitialCountHint}...");

        var activeSceneState = BuildActiveScene3DTabState(
            buildReq.Title, buildReq.Descriptor, buildReq.PreviewTargetNode,
            buildReq.SceneCacheKey, entireScene, loadedFilesSnapshot, restoreSceneState);
        _activeScene3DTabState = activeSceneState;
        if (!skipWorkspaceTabUpdate) OnWorkspaceTabsScene3DOpened(activeSceneState, buildReq.Title);
        capturedToken = CaptureCurrentExecutionToken();

        try
        {
            var result = await Scene3D.Snapshots.BuildSceneSnapshotAsync(buildReq, ReportPreviewLoading, token);
            if (IsWindowClosingOrClosed || token.IsCancellationRequested || !IsExecutionTokenCurrentForActiveContext(capturedToken)) return;

            var snapshot = result.Snapshot;
            if (snapshot == null || !snapshot.CanPreview(entireScene, buildReq.ReportedRenderers))
            {
                await HandleEmptyScene3DSnapshotAsync(buildReq, snapshot, skipWorkspaceTabUpdate);
                return;
            }

            if (!result.LoadedFromCache && buildReq.CanUseFullScene3DCache && !string.IsNullOrWhiteSpace(result.CacheSignature))
            {
                var snapshotToCache = snapshot;
                var signatureToCache = result.CacheSignature!;
                var sessionCt = _projectSessionScope?.CancellationToken ?? CancellationToken.None;
                var cacheWriteTask = Task.Run(() =>
                {
                    if (!sessionCt.IsCancellationRequested && !IsWindowClosingOrClosed)
                    {
                        _sqliteCache.SaveCachedScene3DLayout(buildReq.CacheFolder!, signatureToCache, buildReq.SceneCacheKey!, snapshotToCache);
                    }
                }, sessionCt);
                _projectSessionScope?.RegisterInFlightTask(cacheWriteTask);
            }

            Volatile.Write(ref previewFinishedLoading, true);
            bool useStreaming = ApplyLoadedScene3DSnapshotToView(snapshot, buildReq, result.UseStreamingGpuUpload, restoreSceneState, activeSceneState, skipWorkspaceTabUpdate);
            var cacheSuffix = result.LoadedFromCache ? " [cached layout]" : string.Empty;
            StatusStripUpdate(SceneSnapshotBuilder.FormatSceneLoadedStatus(
                buildReq.Title, cacheSuffix, snapshot, ViewModel.Scene3DPreview.IsShaderViewEnabled, useStreaming));

            if ((useStreaming && snapshot.UniqueMeshCount > 0) || snapshot.UniqueTextureCount > 0)
            {
                var streamTask = Scene3D.Streaming.StreamScenePreviewAssetsAsync(snapshot, buildReq.Title, cacheSuffix, streamMeshes: useStreaming, token, cts);
                TrackWindowInFlightTask(streamTask, "stream-scene-preview-assets");
                cts = null!;
            }
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref previewFinishedLoading, true);
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsWindowClosingOrClosed && generation == Scene3D.State.Streams.Generation)
                {
                    ViewModel.Scene3DPreview.EndLoading();
                    ResumeScene3DShaderViewAfterAbortedTransition();
                    StatusStripUpdate($"3D Scene Preview cancelled for '{buildReq.Title}'.");
                }
            });
        }
        catch (Exception ex)
        {
            Volatile.Write(ref previewFinishedLoading, true);
            if (IsWindowClosingOrClosed || !Scene3D.State.Streams.IsCurrent(generation, token)) return;
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error opening full-scene 3D preview", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            ViewModel.Scene3DPreview.EndLoading();
            ResumeScene3DShaderViewAfterAbortedTransition();
            StatusStripUpdate($"Full-Scene 3D Preview failed: {compact}");
            await ViewModel.DialogService.ShowErrorAsync("Full-Scene 3D Preview Failed", compact);
        }
        finally
        {
            if (cts != null) Scene3D.State.Streams.ReleasePreviewCtsIfCurrent(cts);
        }
    }

    private GameObjectNode? ResolveScene3DPreviewTargetNode(GameObjectNode? selectedNode, bool skipWorkspaceTabUpdate)
    {
        var targetNode = selectedNode
            ?? (skipWorkspaceTabUpdate ? null : SceneTreeView?.SelectedItem as GameObjectNode)
            ?? (skipWorkspaceTabUpdate ? null : SceneHierarchy.SelectedNode);
        while (targetNode != null && targetNode.IsPlaceholder) targetNode = targetNode.Parent;

        if (targetNode == null && !skipWorkspaceTabUpdate)
        {
            var checkedNodes = GetSelectedParentNodes();
            if (checkedNodes.Count > 0) targetNode = checkedNodes[0];
        }
        return targetNode;
    }

    private Scene3DSnapshotBuildRequest CreateScene3DSnapshotBuildRequest(
        GameObjectNode? targetNode,
        bool entireScene,
        WorkspaceTabScene3DState? restoreSceneState,
        List<SerializedFile> loadedFilesSnapshot)
    {
        GameObjectNode? sceneRoot = targetNode != null ? SceneGlbExportService.FindSceneRootNode(targetNode) : null;
        GameObjectNode? previewTargetNode = targetNode != null ? (entireScene ? sceneRoot : targetNode) : null;
        var descriptor = sceneRoot?.LazyScene;
        string title = previewTargetNode != null && !string.IsNullOrWhiteSpace(previewTargetNode.Name)
            ? previewTargetNode.Name
            : (!string.IsNullOrWhiteSpace(restoreSceneState?.SceneTitle)
                ? restoreSceneState!.SceneTitle
                : (loadedFilesSnapshot.Count == 1 ? loadedFilesSnapshot[0].fileName : $"Scene ({loadedFilesSnapshot.Count} files)"));
        var initialCountHint = descriptor is { GameObjectCount: > 0 }
            ? $" ({descriptor.GameObjectCount:N0} objects, {Math.Max(0, descriptor.RendererCount):N0} renderers)"
            : string.Empty;
        var cacheFolder = GetCurrentCacheFolderPath();
        bool hasCacheFolder = !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder);
        var projectRoot = !string.IsNullOrWhiteSpace(cacheFolder) ? cacheFolder : assetsManager.ProjectRoot;
        string? sceneCacheKey = descriptor != null
            ? SQLiteProjectIndexCache.BuildSceneCacheKey(descriptor)
            : (!string.IsNullOrWhiteSpace(restoreSceneState?.SceneCacheKey) ? restoreSceneState!.SceneCacheKey : null);
        bool canUseFullCache = entireScene && hasCacheFolder && currentScanResult != null && !string.IsNullOrWhiteSpace(sceneCacheKey);

        return new Scene3DSnapshotBuildRequest(
            sceneRoot, previewTargetNode, descriptor, title, entireScene, descriptor?.RendererCount ?? -1,
            initialCountHint, loadedFilesSnapshot, cacheFolder, currentScanResult, hasCacheFolder,
            projectRoot, sceneCacheKey, canUseFullCache);
    }

    private void PreparePreviewSurfaceForScene3DLoad()
    {
        if (SceneGpuPreviewHost != null) SceneGpuPreviewHost.IsVisible = false;
        if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
        TextPreviewBox.Text = string.Empty;
        TextPreviewBox.IsVisible = false;
        PreviewLabel.IsVisible = false;
        if (ImagePreviewBox != null)
        {
            ClearImagePreviewBitmap();
        }
        TextureGLPreview.IsVisible = false;
        PreviewSession.ActivateSurface(PreviewSurfaceKind.None, asset: null, isLoading: false);
        GLPreviewControl.IsVisible = true;
        if (RightTabControl != null && RightTabControl.SelectedIndex != 0)
        {
            _suppressNextRightTabSelectionPreview = true;
            RightTabControl.SelectedIndex = 0;
        }
        PreviewSession.ActiveRightTab = RightPanelTab.Preview;
    }

    private async Task HandleEmptyScene3DSnapshotAsync(
        Scene3DSnapshotBuildRequest req,
        Scene3DPreviewSnapshot? snapshot,
        bool skipWorkspaceTabUpdate)
    {
        _activeScene3DTabState = null;
        StopScene3DShaderView();
        ViewModel.Scene3DPreview.EndLoading();
        GLPreviewControl.IsVisible = false;
        PreviewLabel.IsVisible = true;
        string detail = snapshot != null
            ? SceneSnapshotBuilder.BuildEmptySceneDetailMessage(req.Title, req.EntireScene, req.ReportedRenderers, snapshot)
            : $"No renderable meshes or colliders were found in '{req.Title}'.";
        StatusStripUpdate(detail);
        if (!skipWorkspaceTabUpdate) await ViewModel.DialogService.ShowMessageAsync("Full-Scene 3D Preview", detail);
    }

    private bool ApplyLoadedScene3DSnapshotToView(
        Scene3DPreviewSnapshot snapshot,
        Scene3DSnapshotBuildRequest req,
        bool useStreamingGpuUpload,
        WorkspaceTabScene3DState? restoreSceneState,
        WorkspaceTabScene3DState activeSceneState,
        bool skipWorkspaceTabUpdate)
    {
        ResetScene3DSessionEdits(stopShaderView: false);
        if (RightTabControl == null || RightTabControl.SelectedIndex == 0)
        {
            EnsurePreviewTabUnsuspendedForFreshAsset();
        }
        BeginScene3DShaderViewSceneTransition();
        try
        {
            ViewModel.Scene3DPreview.LoadSceneSnapshot(snapshot, req.ProjectRoot, activeSceneState.SceneSourcePath, raiseFiltersChanged: false);
            if (restoreSceneState != null)
            {
                if (ViewModel.Scene3DPreview.IsWalkModeEnabled && !restoreSceneState.IsWalkModeEnabled)
                {
                    ViewModel.Scene3DPreview.IsWalkModeEnabled = false;
                }
                ViewModel.ApplyScene3DViewSettingsFromState(restoreSceneState, includeWalkMode: false);
            }
            useStreamingGpuUpload |= ViewModel.Scene3DPreview.IsShaderViewEnabled;
            if (useStreamingGpuUpload) GLPreviewControl.LoadFullScene3DStreaming(snapshot, ViewModel.Scene3DPreview);
            else GLPreviewControl.LoadFullScene3D(snapshot, ViewModel.Scene3DPreview);

            if (restoreSceneState != null) ApplyRestoredScene3DCameraPoseAndWalkMode(restoreSceneState);
        }
        finally
        {
            EndScene3DShaderViewSceneTransition();
        }
        GLPreviewControl.Focus();
        SyncActiveScene3DTabStateAfterLoad(activeSceneState, req.Title, persist: !skipWorkspaceTabUpdate);
        if (_sceneRenderingCoordinator != null)
        {
            _sceneRenderingCoordinator.State.ActiveExecutionToken = CaptureCurrentExecutionToken(includeActiveTab: false);
        }
        TryApplyPendingWorkspaceTabPostLoadState();
        return useStreamingGpuUpload;
    }

    private void OnScene3DGlFallbackSyncRequested(Scene3DPreviewSnapshot snapshot, bool needMeshes, bool needTextures) =>
        Scene3D.Streaming.RequestGlFallbackSync(snapshot, needMeshes, needTextures);

    internal int StreamSnapshotTexturesToGpu(
        Scene3DPreviewSnapshot snapshot,
        Func<bool> shouldCancel,
        Action<int, int>? onProgress = null,
        bool forceGlUpload = false,
        Func<int, bool>? textureIndexFilter = null,
        Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>>? onTextureBatch = null,
        CancellationToken cancellationToken = default) =>
        Scene3D.Textures.StreamSnapshotTexturesToGpu(snapshot, shouldCancel, onProgress, forceGlUpload, textureIndexFilter, onTextureBatch, cancellationToken);

    internal Scene3DResolvedSurface ResolveUnifiedPbrSurfaceForMaterial(
        Material rootMat,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null) =>
        Scene3D.Materials.ResolveUnifiedPbrSurfaceForMaterial(rootMat, cacheFolder, cacheSignature, meshOrObjectNameHint);

    internal Scene3DResolvedSurface BuildUnifiedPbrSurfaceFromResolvedSlot(
        ResolvedMeshSubMeshMaterial slot,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null) =>
        Scene3D.Materials.BuildUnifiedPbrSurfaceFromResolvedSlot(slot, cacheFolder, cacheSignature, meshOrObjectNameHint);

    bool ISceneViewLifetime.IsClosingOrClosed => IsWindowClosingOrClosed;
    bool IScene3DHost.IsWindowVisible => IsVisible;
    bool ISceneStreamHost.IsViewportAvailable => GLPreviewControl != null;
    bool ISceneStreamHost.IsSceneModeActive => ViewModel.Scene3DPreview.IsSceneModeActive;
    bool IScene3DHost.IsTransformGizmoDragging => GLPreviewControl?.IsTransformGizmoDragging == true;
    AssetsManager ISceneAssetSource.AssetsManager => assetsManager;
    SQLiteProjectIndexCache ISceneSurfaceHost.SqliteCache => _sqliteCache;
    Scene3DPreviewViewModel ISceneViewLifetime.Scene3DPreview => ViewModel.Scene3DPreview;
    SceneTransformEditorViewModel? IScene3DHost.DockedTransformEditorVm => _dockedTransformEditorVm;
    MaterialEditorViewModel? IScene3DHost.DockedMaterialEditorVm => _dockedMaterialEditorVm;
    int ISceneStreamHost.MaxCachedPreviewTextureDimension => MaxCachedPreviewTextureDimension;

    void ISceneStreamHost.PostToUi(Action action, Scene3DUiDispatchPriority priority) => Dispatcher.UIThread.Post(action, MapDispatchPriority(priority));
    void ISceneViewLifetime.StatusStripUpdate(string text) => StatusStripUpdate(text);
    Task IScene3DHost.ShowErrorAsync(string title, string message) => ViewModel.DialogService.ShowErrorAsync(title, message);
    Task<Scene3DLeavePromptChoice> IScene3DHost.ShowLeaveSceneSessionPromptAsync(int pendingCount) => ShowScene3DLeavePromptDialogAsync(pendingCount);
    Task<bool> IScene3DHost.ShowOpenModdingHubAfterQueuePromptAsync(int stagedCount, int totalQueued, int distinctFiles) =>
        ShowOpenModdingHubAfterScene3DQueueDialogAsync(stagedCount, totalQueued, distinctFiles);
    Task IScene3DHost.OpenModdingHubAsync(int initialTabIndex) => OpenModdingHubCommandHandlerAsync(initialTabIndex);
    string? ISceneAssetSource.ResolveDiskPath(string serializedFileName) => ResolveSceneDependencyDiskPath(serializedFileName);
    void ISceneSnapshotHost.RemovePendingFileFromProgressiveQueue(string diskPath) => RemovePendingFileFromProgressiveQueue(diskPath);
    Task ISceneSnapshotHost.ExpandLazySceneNodeAsync(GameObjectNode sceneRoot) => ExpandLazySceneNodeAsync(sceneRoot);
    Func<Renderer, Mesh?> ISceneSnapshotHost.CreateSceneMeshResolver()
    {
        var resolverContext = new SceneExportResolverContext();
        return renderer => ResolveSceneMeshForRenderer(renderer, resolverContext);
    }
    AssetHandle? ISceneSurfaceHost.FindMaterialHandleForPPtr(AssetStudio.Object owner, PPtr<Material> pptr) => FindMaterialHandleForPPtr(owner, pptr);
    AssetHandle? ISceneSurfaceHost.FindTextureHandleForPPtr(Material owner, PPtr<Texture> pptr) => FindTextureHandleForPPtr(owner, pptr);
    AssetStudio.Object? ISceneSurfaceHost.ResolveSemanticRelationHandleForPreview(AssetHandle handle) => ResolveSemanticRelationHandleForPreview(handle);
    string ISceneSurfaceHost.GetPreviewObjectKey(AssetStudio.Object obj) => GetPreviewObjectKey(obj);
    Texture2D? ISceneSurfaceHost.ResolveTexturePPtrForPreview(Material owner, PPtr<Texture> pptr) => ResolveTexturePPtrForPreview(owner, pptr);
    bool ISceneSurfaceHost.ShouldPreserveMaterialTextureAlpha(Material? material, string? shaderName) => ShouldPreserveMaterialTextureAlpha(material, shaderName);
    bool ISceneSurfaceHost.ShouldPreserveResolvedSlotTextureAlphaForPreview(ResolvedMeshSubMeshMaterial slot, string? meshOrObjectNameHint) =>
        ShouldPreserveResolvedSlotTextureAlphaForPreview(slot, meshOrObjectNameHint);
    List<ResolvedMeshSubMeshMaterial> ISceneSurfaceHost.TryLoadResolvedMeshMaterialsForPreview(Mesh mesh, string? rendererObjectKey) =>
        TryLoadResolvedMeshMaterialsForPreview(mesh, rendererObjectKey);
    AssetHandle? ISceneSurfaceHost.ResolveMaterialHandleByAssetIdForPreview(string materialAssetId) => ResolveMaterialHandleByAssetIdForPreview(materialAssetId);
    Material? ISceneSurfaceHost.ResolveMaterialForPreview(Material rootMat) => ResolveMaterialForPreview(rootMat);
    Texture2D? ISceneSurfaceHost.FindTextureForMaterial(Material mat) => FindTextureForMaterial(mat);
    bool ISceneSurfaceHost.IsDecalMeshOrObjectName(string? name) => IsDecalMeshOrObjectName(name);
    string ISceneSurfaceHost.GetPreviewHandleName(string assetId, string fallback) => GetPreviewHandleName(assetId, fallback);
    float ISceneSurfaceHost.ClampPreviewColor(float channel) => ClampPreviewColor(channel);
    string? ISceneStreamHost.ResolveLazyHandleSourcePath(AssetHandle handle) => ResolveLazyHandleSourcePath(handle);
    TexturePreviewImageResult? ISceneStreamHost.TryLoadCachedTexturePreviewThumbnailByAssetId(string assetId, int maxDimension, bool isNormalMap) =>
        TryLoadCachedTexturePreviewThumbnailByAssetId(assetId, maxDimension, isNormalMap);
    TexturePreviewImageResult? ISceneStreamHost.LoadTexturePreviewThumbnail(Texture2D texture, int maxDimension, bool isNormalMap) =>
        LoadTexturePreviewThumbnail(texture, maxDimension, isNormalMap);
    byte[]? ISceneStreamHost.ConvertPreviewImageToRgbaBytes(TexturePreviewImageResult? image, out int width, out int height, bool preserveAlpha, bool preserveRawAlpha) =>
        ConvertScene3DPreviewImageToRgbaBytes(image, out width, out height, preserveAlpha, preserveRawAlpha: preserveRawAlpha);
    void ISceneStreamHost.ConvertBgraToPreviewRgbaInPlace(byte[] bgra, bool preserveAlpha) => ConvertBgraToPreviewRgbaInPlace(bgra, preserveAlpha);
    (bool Meshes, bool Textures) ISceneStreamHost.DeferScene3DInspectionAssets(Scene3DPreviewSnapshot snapshot, bool streamMeshes) => GLPreviewControl.DeferScene3DInspectionAssets(snapshot, streamMeshes);
    void ISceneStreamHost.ApplyScene3DMeshBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch, bool forceGlUpload) => GLPreviewControl.ApplyScene3DMeshBatch(snapshot, batch, forceGlUpload);
    long ISceneStreamHost.GetPendingScene3DMeshUploadBytes() => GLPreviewControl.GetPendingScene3DMeshUploadBytes();
    long ISceneStreamHost.GetPendingScene3DTextureUploadBytes() => GLPreviewControl.PendingScene3DTextureUploadBytes;
    void ISceneStreamHost.ApplyScene3DTextureBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch, bool forceGlUpload) =>
        GLPreviewControl.ApplyScene3DTextureBatch(snapshot, batch, forceGlUpload);
    bool ISceneStreamHost.SupportsHighPrecisionTextureBatch => true;
    void ISceneStreamHost.ApplyScene3DHighPrecisionTextureBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)> batch, bool forceGlUpload) => GLPreviewControl.ApplyScene3DHighPrecisionTextureBatch(snapshot, batch, forceGlUpload);
    void ISceneStreamHost.NotifyDeferredGlFallbackSyncCompleted(Scene3DPreviewSnapshot snapshot, bool syncedMeshes, bool syncedTextures, bool completedSuccessfully) =>
        GLPreviewControl?.NotifyDeferredGlFallbackSyncCompleted(snapshot, syncedMeshes, syncedTextures, completedSuccessfully);
    void ISceneStreamHost.OnScene3DMeshStreamingCompleted(Scene3DPreviewSnapshot snapshot) => OnScene3DMeshStreamingCompleted(snapshot);
    void ISceneAnimationHost.SetScene3DAnimationFrame(Scene3DAnimationFrame frame) => GLPreviewControl?.SetScene3DAnimationFrame(frame);
    void ISceneAnimationHost.ClearScene3DAnimationFrame() => GLPreviewControl?.ClearScene3DAnimationFrame();
    void ISceneAnimationHost.SetAnimationScrubberSmallChange(double smallChange) => Scene3DAnimationScrubber.SmallChange = smallChange;
    void ISceneAnimationHost.StartAnimationTimer()
    {
        if (_tabSuspensionCoordinator.IsSuspended
            || WindowState == global::Avalonia.Controls.WindowState.Minimized
            || !IsVisible
            || GLPreviewControl is { IsEffectivelyVisible: false })
        {
            return;
        }
        _scene3DAnimationTimer ??= CreateScene3DAnimationTimer();
        _scene3DAnimationTimer.Start();
    }
    void ISceneAnimationHost.StopAnimationTimer() => _scene3DAnimationTimer?.Stop();
    Task<AssetItem?> ISceneAnimationHost.ResolveAssetItemAsync(string? sourceFileName, long pathId, ClassIDType expectedType, string? displayName) =>
        ResolveScene3DAssetItemAsync(sourceFileName, pathId, expectedType, displayName);
    AssetStudio.Object? ISceneAnimationHost.ResolveAssetForPreview(AssetItem item) => ResolveAssetForPreview(item);
    void ISceneAnimationHost.EnsureLocalHierarchyObjectsLoadedForFile(SerializedFile? file) => EnsureLocalHierarchyObjectsLoadedForFile(file);
    void IScene3DHost.StopShaderView() => StopScene3DShaderView();
    void IScene3DHost.CloseAllDockedEditors(bool restoreLivePreview) => CloseAllDockedEditors(restoreLivePreview);
    void IScene3DHost.ClearDockedAssetSessionEdit() => _dockedAssetSessionEdit = null;
    void IScene3DHost.RefreshActiveEditHistory() => RefreshActiveEditHistory();
    void IScene3DHost.UpdateSelectedItemEditBadge() => UpdateSelectedItemEditBadge();
    void IScene3DHost.ForgetSessionAsset(Scene3DAssetSessionEdit edit) => ForgetScene3DSessionAsset(edit);
    void IScene3DHost.ClearAllViewportOverrides()
    {
        GLPreviewControl?.ClearScene3DLiveTransformOverrides();
        GLPreviewControl?.ClearScene3DSessionMaterialOverrides();
        GLPreviewControl?.ClearScene3DSessionAssetOverrides();
    }
    void IScene3DHost.ApplyLiveTransformOverride(Scene3DLiveTransformOverride liveOverride) => GLPreviewControl?.ApplyScene3DLiveTransformOverride(liveOverride);
    void IScene3DHost.RemoveLiveTransformOverride(string sourceFileName, long gameObjectPathId) => GLPreviewControl?.RemoveScene3DLiveTransformOverride(sourceFileName, gameObjectPathId);
    void IScene3DHost.SyncDockedTransformGizmo() => SyncDockedTransformGizmo();
    void IScene3DHost.SetSessionMaterialOverride(MaterialLivePreviewOverride liveOverride) => GLPreviewControl?.SetScene3DSessionMaterialOverride(liveOverride);
    void IScene3DHost.RemoveSessionMaterialOverride(string fileName, long pathId) => GLPreviewControl?.RemoveScene3DSessionMaterialOverride(fileName, pathId);
    string? IScene3DHost.ResolveCurrentProjectRootForHistory() => ResolveCurrentProjectRootForHistory();
    string? IScene3DHost.TryFindMatchingAddressablesCatalog(string sourceFilePath) => TryFindMatchingAddressablesCatalog(sourceFilePath);
    string IScene3DHost.DescribeTransformSpecSummary(TransformEditSpec spec) => DescribeTransformSpecSummary(spec);
    string IScene3DHost.DescribeGameObjectSpecSummary(GameObjectEditSpec spec) => DescribeGameObjectSpecSummary(spec);
    string IScene3DHost.DescribeMaterialSpecSummary(MaterialEditSpec spec) => DescribeMaterialSpecSummary(spec);
    bool IScene3DHost.TryResolveLocalTextureEditTarget(
        MaterialPendingLocalTextureEdit localEdit, SerializedFile? materialSourceFile, string materialDiskPath,
        string? materialSerializedEntryName, out string? targetDiskPath, out string? targetSerializedEntry) =>
        TryResolveLocalTextureEditTarget(localEdit, materialSourceFile, materialDiskPath, materialSerializedEntryName, out targetDiskPath, out targetSerializedEntry);
    ExecutionContextToken ISceneViewLifetime.CaptureExecutionContextToken() => CaptureCurrentExecutionToken();
    ModBatchQueueService? IScene3DHost.SessionModBatchQueue => _projectSessionScope?.ModBatchQueue;

    internal async Task OpenLive2DInteractivePreviewCommandHandlerAsync()
    {
        var capturedToken = CaptureCurrentExecutionToken();
        var models = await Live2DAndEdit.DiscoverLive2DModelsAsync(assetsManager.assetsFileList.ToList());
        if (models == null)
        {
            return;
        }

        bool ownershipTransferred = false;
        try
        {
            if (IsWindowClosingOrClosed
                || !IsExecutionTokenCurrentForActiveContext(capturedToken)
                || !await ConfirmLeaveScene3DSessionAsync()
                || IsWindowClosingOrClosed
                || !IsExecutionTokenCurrentForActiveContext(capturedToken))
            {
                return;
            }

            _lastPreviewedAssetUniqueId = null; _2dAnimWasPlayingBeforeTabSwitch = false; _scene3DAnimWasPlayingBeforeTabSwitch = false; _live2DWasPlayingBeforeTabSwitch = false;
            CancelPendingPreview(); CloseAllDockedEditors(restoreLivePreview: false); ResetScene3DSessionEdits(stopShaderView: false);
            CancelPendingScene3DPreview(); ViewModel.Scene3DPreview.ClearScene(); GLPreviewControl.ClearScene3DMode(); GLPreviewControl.StopAnimation();
            ClearUiAndParticlePreviewState(); VideoReset(); AudioReset(); Stop2DAnimation(); HideAnimationPlayback(); ClearTextAssetPreview();
            PreviewSession.ClearGameObjectInspector(); PreviewSession.ClearMonoBehaviourTree(); ClearPreviewOverlaysAndControls(); ClearCurrentPreviewAssetPins();
            TextPreviewBox.Text = string.Empty; TextPreviewBox.IsVisible = false; GLPreviewControl.IsVisible = false; TextureGLPreview.IsVisible = false;
            if (SceneGpuPreviewHost != null) SceneGpuPreviewHost.IsVisible = false;
            if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
            if (ImagePreviewBox != null) { ClearImagePreviewBitmap(); }
            PreviewLabel.IsVisible = false; PreviewSession.ActivateSurface(PreviewSurfaceKind.None, asset: null, isLoading: false);
            ViewModel.Live2DPreview.LoadModels(models);
            ownershipTransferred = true;
            if (RightTabControl != null && RightTabControl.SelectedIndex != 0) { _suppressNextRightTabSelectionPreview = true; RightTabControl.SelectedIndex = 0; }
            PreviewSession.ActiveRightTab = RightPanelTab.Preview; RenderLive2DPreviewFrame();
            _live2DLastTickUtc = DateTime.UtcNow;
            if (ViewModel.Live2DPreview.IsPlaying
                && !_tabSuspensionCoordinator.IsSuspended
                && WindowState != global::Avalonia.Controls.WindowState.Minimized
                && IsVisible)
            {
                _live2DPreviewTimer?.Start();
            }
            TryApplyPendingWorkspaceTabPostLoadState();
            StatusStripUpdate($"Interactive Live2D Preview loaded: {models.Count} model(s). Move pointer to steer gaze or use parameter sliders.");
        }
        catch (Exception ex)
        {
            await Live2DAndEdit.HandleLive2DPreviewFailureAsync(ex);
        }
        finally
        {
            if (!ownershipTransferred)
            {
                for (int i = 0; i < models.Count; i++)
                {
                    try { models[i].Dispose(); } catch { }
                }
            }
        }
    }

    private void RenderLive2DPreviewFrame()
    {
        if (IsWindowClosingOrClosed || !ViewModel.Live2DPreview.IsActive || Live2DPreviewImage == null) return;
        var (w, h) = Live2DAndEditPreviewCoordinator.ClampViewportSize(Live2DPreviewViewport?.Bounds.Width, Live2DPreviewViewport?.Bounds.Height);
        using var skBitmap = ViewModel.Live2DPreview.RenderCurrentFrame(w, h);
        if (skBitmap == null) return;
        var pixelSize = new PixelSize(skBitmap.Width, skBitmap.Height);
        if (_live2DDisplayBitmap == null || _live2DDisplayBitmap.PixelSize != pixelSize)
        {
            _live2DDisplayBitmap?.Dispose();
            Live2DPreviewImage.Source = _live2DDisplayBitmap = new WriteableBitmap(pixelSize, new global::Avalonia.Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        }
        using (var fb = _live2DDisplayBitmap.Lock()) Live2DAndEditPreviewCoordinator.CopyBitmapPixelsToBuffer(skBitmap, fb.Address, fb.RowBytes);
        Live2DPreviewImage.InvalidateVisual();
    }

    private void Live2DPreviewViewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ViewModel.Live2DPreview.IsActive || Live2DPreviewViewport == null) return;
        var p = e.GetCurrentPoint(Live2DPreviewViewport).Properties;
        if (!p.IsRightButtonPressed && !p.IsMiddleButtonPressed) return;
        var pos = e.GetPosition(Live2DPreviewViewport); Live2DAndEdit.BeginLive2DPan(pos.X, pos.Y); e.Pointer.Capture(Live2DPreviewViewport); e.Handled = true;
    }
    private void Live2DPreviewViewport_PointerReleased(object? sender, PointerReleasedEventArgs e) { if (Live2DAndEdit.EndLive2DPan()) { e.Pointer.Capture(null); e.Handled = true; } }
    private void Live2DPreviewViewport_PointerMoved(object? sender, PointerEventArgs e) { if (ViewModel.Live2DPreview.IsActive && Live2DPreviewViewport != null) { var pos = e.GetPosition(Live2DPreviewViewport); if (Live2DAndEdit.HandleLive2DPointerMove(ViewModel.Live2DPreview, pos.X, pos.Y, Live2DPreviewViewport.Bounds.Width, Live2DPreviewViewport.Bounds.Height)) e.Handled = true; } }
    private void Live2DPreviewViewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e) { if (Live2DAndEdit.HandleLive2DWheel(ViewModel.Live2DPreview, e.Delta.Y)) e.Handled = true; }
    internal Task ExportLive2DModelsCommandHandlerAsync() => Live2DAndEdit.ExportLive2DModelsAsync();
    internal Task EditSelectedMeshCopyCommandHandlerAsync() => Live2DAndEdit.EditSelectedMeshCopyAsync();
    private Task EditMeshCopyForItemAsync(AssetItem item) => Live2DAndEdit.EditMeshCopyForItemAsync(item);
    internal Task EditSelectedTextAssetCopyCommandHandlerAsync() => Live2DAndEdit.EditSelectedTextAssetCopyAsync();
    internal Task EditSelectedTexture2DCopyCommandHandlerAsync() => Live2DAndEdit.EditSelectedTexture2DCopyAsync();
    private Task EditTexture2DCopyForItemAsync(AssetItem item) => Live2DAndEdit.EditTexture2DCopyForItemAsync(item);
    internal Task EditSelectedMonoBehaviourCopyCommandHandlerAsync() => Live2DAndEdit.EditSelectedMonoBehaviourCopyAsync();
    private Task EditMonoBehaviourCopyForItemAsync(AssetItem item) => Live2DAndEdit.EditMonoBehaviourCopyForItemAsync(item);
    private AssetItem? ResolveSingleSelectedAsset(ClassIDType expectedType) => Live2DAndEditPreviewCoordinator.ResolveSingleSelectedAsset(GetSelectedAssets(), assetContextItem ?? AssetListDataGrid.SelectedItem as AssetItem, expectedType);
    private string? ResolveEditableSourceFilePath(AssetItem item) => Live2DAndEdit.ResolveEditableSourceFilePath(item);
    private static string? TryFindMatchingAddressablesCatalog(string sourceFilePath) => Live2DAndEditPreviewCoordinator.TryFindMatchingAddressablesCatalog(sourceFilePath);
    Task<bool> ILive2DAndEditPreviewHost.PrecheckAssetEditCapabilityAsync(AssetItem item, string sourcePath, ClassIDType classId, AssetEditCommandKind? commandKind, string dialogTitle) => PrecheckAssetEditCapabilityAsync(item, sourcePath, classId, commandKind, dialogTitle);
    void ILive2DAndEditPreviewHost.OpenDockedMeshEditor(AssetItem item, Mesh? resolvedMesh, string sourcePath, string? serializedEntryName) => OpenDockedMeshEditor(item, resolvedMesh, sourcePath, serializedEntryName);
    void ILive2DAndEditPreviewHost.OpenDockedTexture2DEditor(AssetItem item, Texture2D? resolvedTexture, string sourcePath, string? serializedEntryName) => OpenDockedTexture2DEditor(item, resolvedTexture, sourcePath, serializedEntryName);
    void ILive2DAndEditPreviewHost.OpenDockedMonoBehaviourEditor(AssetItem item, string scriptTitle, TypeTree typeTree, System.Collections.Specialized.OrderedDictionary parsedValues, string sourcePath, string? serializedEntryName, TypeTree? externalTypeTreeForBatch) => OpenDockedMonoBehaviourEditor(item, scriptTitle, typeTree, parsedValues, sourcePath, serializedEntryName, externalTypeTreeForBatch);
    void ILive2DAndEditPreviewHost.ShowMonoBehaviourEditorDialog(string assetName, string scriptTitle, long pathId, TypeTree typeTree, System.Collections.Specialized.OrderedDictionary parsedValues) => new MonoBehaviourEditorDialog(new MonoBehaviourEditorViewModel(assetName, scriptTitle, pathId, typeTree, parsedValues)).Show();
    string ILive2DAndEditPreviewHost.ResolveMonoBehaviourScriptTitle(MonoBehaviour monoBehaviour, AssetItem assetItem, SerializedFile? sourceFile) => ResolveMonoBehaviourScriptTitle(monoBehaviour, assetItem, sourceFile);
}
