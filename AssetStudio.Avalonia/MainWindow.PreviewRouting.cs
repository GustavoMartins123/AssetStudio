#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Presentation;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.Avalonia.ViewModels;
using Object = AssetStudio.Object;

namespace AssetStudio.Avalonia;

public partial class MainWindow : Window
{
    private const int MaxPreviewTextChars = PreviewSessionViewModel.MaxPreviewTextChars;
    internal const string PreviewCacheBadgeBorderControlName = "PreviewCacheBadgeBorder";
    internal const string PreviewCacheBadgeTextControlName = "PreviewCacheBadgeText";

    private static readonly IReadOnlyDictionary<string, object?> InteractivePipelineOptions =
        new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [PreviewPipelineOptionKeys.PreferInteractiveHostDecode] = true,
            [MaterialPreviewProvider.ForceInteractivePbrOptionKey] = true
        };

    private readonly PreviewLifecycleCoordinator _previewLifecycle = new();
    private readonly PreviewCoordinator _previewCoordinator = new();
    private readonly object _telemetrySessionLock = new();
    private PreviewSession? _observedTelemetrySession;
    private bool _previewLifecycleTelemetrySubscribed;
    private PreviewSurfaceHost? _previewSurfaceHost;
    private PreviewPipelineRunner? _previewPipelineRunner;
    private MainWindowPreviewScopeContextProvider? _previewScopeContextProvider;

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
        !IsWindowClosingOrClosed
        && _previewLifecycle.IsPreviewRequestCurrent(PreviewSession, requestId, previewVersion, () => Volatile.Read(ref texturePreviewIdCounter), token);

    private bool IsExternallyOwnedPreviewBitmap(IDisposable bitmap)
    {
        if (bitmap is global::Avalonia.Media.Imaging.Bitmap typed)
        {
            if (ReferenceEquals(typed, _2dAnimCurrentBitmap))
            {
                return true;
            }

            foreach (var owned in _2dAnimBitmaps.Values)
            {
                if (ReferenceEquals(owned, typed))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void ReplaceImagePreviewBitmap(IImage? next, bool showImageBox)
    {
        var host = _previewSurfaceHost;
        if (host != null)
        {
            host.ReplaceImageSource(next, showImageBox);
            return;
        }

        if (IsWindowClosingOrClosed)
        {
            if (next is IDisposable d && !IsExternallyOwnedPreviewBitmap(d))
            {
                try { d.Dispose(); } catch { }
            }
            return;
        }

        if (ImagePreviewBox == null)
        {
            if (next is IDisposable d && !IsExternallyOwnedPreviewBitmap(d))
            {
                try { d.Dispose(); } catch { }
            }
            return;
        }

        PreviewSurfaceHost.ReplaceDisposableValue(
            getter: () => ImagePreviewBox.Source,
            setter: value => ImagePreviewBox.Source = value,
            next: next,
            isExternallyOwned: IsExternallyOwnedPreviewBitmap);
        ImagePreviewBox.IsVisible = showImageBox && next != null;
    }

    private void ClearImagePreviewBitmap() => ReplaceImagePreviewBitmap(null, showImageBox: false);

    private void InitializePreviewPipeline()
    {
        var registry = _compositionRoot?.PreviewProviderRegistry
            ?? BuiltInPreviewProviderRegistration.CreateDefaultRegistry(EnsureExternalMiddlewareRegistry());
        var uiDispatcher = _compositionRoot?.UiDispatcher ?? AvaloniaUiDispatcher.Instance;

        _previewScopeContextProvider = new MainWindowPreviewScopeContextProvider(this);
        _previewSurfaceHost = new PreviewSurfaceHost(new PreviewSurfaceHostAdapters
        {
            UiDispatcher = uiDispatcher,
            IsWindowClosingOrClosed = () => IsWindowClosingOrClosed,
            GetPreviewSession = () => PreviewSession,
            GetImagePreviewBox = () => ImagePreviewBox,
            GetTextPreviewBox = () => TextPreviewBox,
            GetPreviewLabel = () => PreviewLabel,
            GetTextureGlPreview = () => TextureGLPreview,
            GetGlPreviewControl = () => GLPreviewControl,
            GetSceneGpuPreviewHost = () => SceneGpuPreviewHost,
            GetSceneOverlayHost = () => SceneOverlayHost,
            IsExternallyOwnedImage = IsExternallyOwnedPreviewBitmap,
            IsDisplayInfoEnabled = () => ViewModel.Options.DisplayInfo,
            IsLazyMode = () => assetsManager.LazyLoading,
            GetMonospaceFontFamily = () => TextAssetMonoFontFamily,
            StatusStripUpdate = StatusStripUpdate,
            SetPreviewInfoOverlay = SetPreviewInfoOverlay,
            ClearPreviewInfoOverlay = ClearPreviewInfoOverlay,
            ClearPreviewCacheBadge = ClearPreviewCacheBadge,
            UpdatePreviewCacheBadge = UpdatePreviewCacheBadge,
            TryApplyPendingWorkspaceTabPostLoadState = () => TryApplyPendingWorkspaceTabPostLoadState(),
            ClearPreview = ClearPreview,
            PrepareSurfacesForSwitch = PreparePreviewSurfacesForAsset,
            SuspendActiveSurface = () => _previewLifecycle.SuspendActiveSession(),
            ResumeActiveSurface = () => _previewLifecycle.ResumeActiveSession(),
            PresentTexture2D = PreviewTexture2D,
            PresentTextureArray = PreviewTexture2DArray,
            PresentSprite = PreviewSprite,
            PresentFontLazy = PreviewFont,
            PresentAudioClip = PreviewAudioClip,
            PresentExternalAudioFile = PreviewExternalAudioFile,
            PresentEmbeddedAudioPlan = PreviewTextAssetEmbeddedAudioPlan,
            PresentVideoClip = PreviewVideoClip,
            PresentVideoPlayer = PreviewVideoPlayer,
            PresentVideoPlayerWithClip = (item, player, clip) => AudioVideoPreview.PreviewVideoPlayerWithClip(item, player, clip),
            PresentMovieTexture = PreviewMovieTexture,
            PresentEmbeddedVideo = PreviewTextAssetEmbeddedVideo,
            PresentExternalVideoBytes = PreviewEmbeddedVideoBytes,
            PresentExternalVideoFile = PreviewExternalVideoFile,
            PresentDialogueCards = (item, preview) => ShowTextAssetDialoguePreview(item, preview),
            PresentMonoBehaviourLazy = PreviewMonoBehaviour,
            PresentMonoScript = PreviewMonoScript,
            PresentMesh = (item, mesh) => PreviewMesh(item, mesh),
            PresentGameObject3D = PreviewGameObject3DAsync,
            PresentPrefab3D = PreviewPrefabInstanceAsync,
            PresentAnimatorGraph = PreviewAnimatorGraph,
            PresentAnimationClip = clip => PreviewAnimationClip(clip),
            PresentAvatar = avatar => PreviewAvatar(avatar),
            PresentMaterial = (item, mat) => PreviewMaterial(item, mat),
            PresentShader = PreviewShader,
            PresentComputeShader = ShowComputeShaderPreview,
            PresentUiObject = PreviewUiObjectAsync,
            TryPresentUiMonoBehaviour = TryStartUiMonoBehaviourPreview,
            PresentParticleObject = PreviewParticleObjectAsync,
            PresentLive2DBundle = PresentLive2DBundleFromPipeline,
            PresentUnified3DSnapshot = PresentUnified3DSnapshotFromPipeline,
            PresentDefaultDump = PreviewDefaultDumpAsync
        });

        _previewPipelineRunner = new PreviewPipelineRunner(
            registry: registry,
            lifecycle: _previewLifecycle,
            scopeContextProvider: _previewScopeContextProvider,
            sharedDevicePool: _compositionRoot?.SharedPreviewDevicePool);

        InitializePreviewPipelineTelemetry();
    }

    private void InitializePreviewPipelineTelemetry()
    {
        lock (_telemetrySessionLock)
        {
            if (_previewLifecycleTelemetrySubscribed)
            {
                return;
            }

            _previewLifecycleTelemetrySubscribed = true;
        }

        _previewLifecycle.ActiveSessionChanged += OnActivePreviewSessionChanged;
        OnActivePreviewSessionChanged(_previewLifecycle.ActiveSession);
    }

    private void TeardownPreviewPipelineTelemetry()
    {
        PreviewSession? previous;
        bool wasSubscribed;
        lock (_telemetrySessionLock)
        {
            wasSubscribed = _previewLifecycleTelemetrySubscribed;
            _previewLifecycleTelemetrySubscribed = false;
            previous = _observedTelemetrySession;
            _observedTelemetrySession = null;
        }

        if (wasSubscribed)
        {
            _previewLifecycle.ActiveSessionChanged -= OnActivePreviewSessionChanged;
        }

        if (previous != null)
        {
            previous.StateChanged -= OnPreviewSessionStateChanged;
            previous.ProgressChanged -= OnPreviewSessionProgressChanged;
        }
    }

    private void OnActivePreviewSessionChanged(PreviewSession? nextSession)
    {
        PreviewSession? previous;
        bool shouldObserve;
        lock (_telemetrySessionLock)
        {
            previous = _observedTelemetrySession;
            shouldObserve = _previewLifecycleTelemetrySubscribed && !IsWindowClosingOrClosed && nextSession != null;
            _observedTelemetrySession = shouldObserve ? nextSession : null;
        }

        if (previous != null && !ReferenceEquals(previous, nextSession))
        {
            previous.StateChanged -= OnPreviewSessionStateChanged;
            previous.ProgressChanged -= OnPreviewSessionProgressChanged;
        }

        if (shouldObserve && nextSession != null && !ReferenceEquals(previous, nextSession))
        {
            nextSession.StateChanged += OnPreviewSessionStateChanged;
            nextSession.ProgressChanged += OnPreviewSessionProgressChanged;
        }

        PublishPreviewSessionTelemetry(shouldObserve ? nextSession : null);
    }

    private void OnPreviewSessionStateChanged(PreviewSession session, PreviewSessionState _, PreviewSessionState __)
    {
        if (ReferenceEquals(Volatile.Read(ref _observedTelemetrySession), session))
        {
            PublishPreviewSessionTelemetry(session);
        }
    }

    private void OnPreviewSessionProgressChanged(PreviewSession session, PreviewProgressSnapshot _)
    {
        if (ReferenceEquals(Volatile.Read(ref _observedTelemetrySession), session))
        {
            PublishPreviewSessionTelemetry(session);
        }
    }

    private void PublishPreviewSessionTelemetry(PreviewSession? session)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var previewSession = PreviewSession;
        if (previewSession.IsDisposed)
        {
            return;
        }

        previewSession.UpdateFromPreviewSession(session);
    }

    private void SyncPluginPreviewersWithRegistry()
    {
        if (_compositionRoot?.PreviewProviderRegistry is { } registry)
        {
            OperationCoordinator.SyncPreviewerPluginsWithRegistry(registry);
        }
    }

    private void PresentUnified3DSnapshotFromPipeline(Scene3DPreviewSnapshot snapshot, bool showBoneControls)
    {
        if (IsWindowClosingOrClosed || GLPreviewControl == null)
        {
            return;
        }

        GLPreviewControl.LoadUnifiedAssetScene(snapshot);
        GLPreviewControl.IsVisible = true;
        ShowPreviewGeometryControls(showBoneControls: showBoneControls);
        GLPreviewControl.Focus();
    }

    private void PresentLive2DBundleFromPipeline(AssetItem assetItem, Live2DPreviewPresentationPayload payload)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var detached = payload.DetachModelBundle();
        if (detached == null)
        {
            return;
        }

        ClearImagePreviewBitmap();
        TextPreviewBox.Text = string.Empty;
        TextPreviewBox.IsVisible = false;
        if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        if (SceneGpuPreviewHost != null) SceneGpuPreviewHost.IsVisible = false;
        if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
        PreviewLabel.IsVisible = false;
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Live2D, assetItem, title: payload.ModelName, metadataSummary: payload.SummaryText, isLoading: false);
        ViewModel.Live2DPreview.LoadModels(new[] { detached });
        RenderLive2DPreviewFrame();
        _live2DLastTickUtc = DateTime.UtcNow;
        if (ViewModel.Live2DPreview.IsPlaying
            && !_tabSuspensionCoordinator.IsSuspended
            && WindowState != WindowState.Minimized
            && IsVisible)
        {
            _live2DPreviewTimer?.Start();
        }
        StatusStripUpdate($"Interactive Live2D preview loaded: {payload.ModelName}");
    }

    private async void AssetListDataGrid_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        await AsyncTaskObserver.RunGuardedUiEventAsync(async () =>
        {
            if (isRefreshingFilterList) return;
            PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
            _scene3DInspectOverrideTarget = null;
            if ((sender is DataGrid grid ? grid.SelectedItem : AssetListDataGrid.SelectedItem) is AssetItem assetItem)
            {
                var id = assetItem.Handle != null ? assetItem.Handle.UniqueID : assetItem.UniqueID;
                if (!string.Equals(_currentlySelectedUniqueID, id, StringComparison.Ordinal))
                {
                    PreviewSession.ShaderPreview.Clear();
                    ClearMaterialShaderPreviewSession();
                    PreviewSession.ClearComputeShaderPreview();
                }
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
            AssetStudio.Modding.ProjectLoadingService.CancelPreloadWindow(preloaderLock, ref preloaderCts);
        }, "MainWindow.AssetListDataGrid_SelectionChanged");
    }

    private void EnsurePreviewTabUnsuspendedForFreshAsset()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (_tabSuspensionCoordinator.IsSuspended)
        {
            var tabScope = ActiveWorkspaceScope?.ActiveTabScope;
            var activeTabId = ViewModel.WorkspaceTabs.ActiveTabId;
            if (tabScope != null
                && (tabScope.IsDisposed
                    || (!string.IsNullOrWhiteSpace(activeTabId)
                        && !string.Equals(tabScope.TabId, activeTabId, StringComparison.Ordinal))))
            {
                tabScope = null;
            }

            var tabId = tabScope?.TabId ?? activeTabId ?? string.Empty;
            _tabSuspensionCoordinator.ResumeTab(
                tabScope,
                this,
                Services.Workspace.TabSuspensionSnapshot.CreateInactive(tabId, _tabSuspensionCoordinator.CurrentSuspensionEpoch));
        }

        if (RightTabControl == null || RightTabControl.SelectedIndex == 0)
        {
            PreviewSession.ShaderPreview.SetSuspended(false);
            GLPreviewControl?.ClearHiddenTabSuspensionForIncomingLoad();
            _scene3DCoordinator?.ResumeAfterHiddenTab();
        }

        _assetSelectionCoordinator?.ResumeGalleryDecodes();
    }

    private void SuspendPreviewForHiddenTab()
    {
        if (PreviewSession.IsLoading || IsVideoPreparationInFlight()) _lastPreviewedAssetUniqueId = null;
        _previewLifecycle.SuspendActiveSession();
        _tabSuspensionCoordinator.SuspendTab(ActiveWorkspaceScope?.ActiveTabScope, this);
    }

    private async void RightTabControl_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        await AsyncTaskObserver.RunGuardedUiEventAsync(async () =>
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

                if (ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading) { if (WindowState != WindowState.Minimized && IsVisible) ResumeScene3DPreviewForVisibleTab(); return; }
                if (ViewModel.Live2DPreview.IsActive) { if (WindowState != WindowState.Minimized && IsVisible) ResumeLive2DPreviewForVisibleTab(); return; }
                if (IsUiOrParticlePreviewActive)
                {
                    if (WindowState != WindowState.Minimized && IsVisible)
                    {
                        _previewLifecycle.ResumeActiveSession();
                        _tabSuspensionCoordinator.ResumeTab(ActiveWorkspaceScope?.ActiveTabScope, this);
                    }
                    return;
                }

                if (_previewLifecycle.CanResumeCurrentPreviewAsset(_currentlySelectedUniqueID))
                {
                    if (WindowState != WindowState.Minimized && IsVisible)
                    {
                        _previewLifecycle.ResumeActiveSession();
                        _tabSuspensionCoordinator.ResumeTab(ActiveWorkspaceScope?.ActiveTabScope, this);
                    }
                }
                else
                {
                    EnsurePreviewTabUnsuspendedForFreshAsset();
                    PreviewSelectedAssetImmediately();
                }
            }
        }, "MainWindow.RightTabControl_SelectionChanged");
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
        _previewLifecycle.ResumeActiveSession();
        _tabSuspensionCoordinator.ResumeTab(ActiveWorkspaceScope?.ActiveTabScope, this);
    }

    private void ResumeLive2DPreviewForVisibleTab()
    {
        TextPreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
        if (ImagePreviewBox != null) ImagePreviewBox.IsVisible = false;
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
        if (SceneGpuPreviewHost != null) SceneGpuPreviewHost.IsVisible = false;
        if (SceneOverlayHost != null) SceneOverlayHost.IsVisible = false;
        _previewLifecycle.ResumeActiveSession();
        _tabSuspensionCoordinator.ResumeTab(ActiveWorkspaceScope?.ActiveTabScope, this);
    }

    private void CancelPendingPreview()
    {
        ClearMaterialShaderPreviewSession();
        _previewLifecycle.CancelPendingPreview(_previewResolutionCoordinator, PreviewSession, CancelVideoPreviewLoad, () => Interlocked.Increment(ref texturePreviewIdCounter));
    }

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
            if (IsWindowClosingOrClosed || token.IsCancellationRequested || !_dumpRequestCoordinator.IsCurrent(requestId) || !IsInspectionTargetStillCurrent(assetItem, isScene3DTarget, pickedItemSnapshot)) return;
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
        if (IsWindowClosingOrClosed || (_projectSessionScope?.IsTearingDownOrDisposed ?? false)) return null;
        var localPath = await PickLoadFolderDialogAsync("Select Assembly Folder");
        if (string.IsNullOrWhiteSpace(localPath) || IsWindowClosingOrClosed || (_projectSessionScope?.IsTearingDownOrDisposed ?? false)) return null;
        _lastLoadedAssemblyDirectory = localPath; SaveLoadFolder(localPath); return localPath;
    }

    private void PreviewPrefabOrGameObject3DAsync(AssetItem assetItem, GameObject? directGameObject, Object? prefabAsset, string fbxHeader)
    {
        if (IsWindowClosingOrClosed) return;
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
            static (_, _) => false,
            (item, go, ct) => TryOpenUiOrParticlePreviewForNonMeshGameObjectBackgroundAsync(item, go, requestId, previewVersion, ct));

        _ = _previewCoordinator.RunPrefabOrGameObject3DPreviewAsync(
            ctx, () => !IsWindowClosingOrClosed && IsPreviewRequestCurrent(requestId, previewVersion, token), msg => logger.Log(LoggerEvent.Error, msg),
            (result, signalUiApplied) => Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) return;
                    PreviewSession.ActivateSurface(isPrefab ? PreviewSurfaceKind.Prefab : PreviewSurfaceKind.Mesh3D, assetItem, isLoading: false);
                    PreviewSession.PreviewMetadataSummary = result.OverlayInfo; TextPreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
                    if (GLPreviewControl != null && result.Snapshot != null)
                    {
                        currentPreviewMesh = result.PrimaryMesh; GLPreviewControl.LoadUnifiedAssetScene(result.Snapshot); GLPreviewControl.IsVisible = true;
                        if (result.AllSurfaces != null) BuildMeshMaterialControlsFromUnifiedSurfaces(result.AllSurfaces);
                        ShowPreviewGeometryControls(showBoneControls: false); GLPreviewControl.Focus();
                    }
                    if (includeInfo && !string.IsNullOrEmpty(result.OverlayInfo)) SetPreviewInfoOverlay(result.OverlayInfo);
                    TryApplyPendingWorkspaceTabPostLoadState();
                    StatusStripUpdate($"OpenGL PBR Preview | {(isPrefab ? "Prefab" : "GameObject")}: {result.Title} | Parts: {result.UnifiedPartCount} | {result.Snapshot?.UniqueTextureCount ?? 0} PBR texture(s)");
                }
                finally { signalUiApplied(); }
            }),
            (snapshot, shouldCancel) => StreamSnapshotTexturesToGpu(snapshot, shouldCancel),
            (kind, text, status) => PostTextFallbackResult(assetItem, kind, requestId, previewVersion, token, text, status), token);
    }

    private void PostTextFallbackResult(AssetItem assetItem, PreviewSurfaceKind surfaceKind, long requestId, long previewVersion, CancellationToken token, string text, string status)
    {
        if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) return;
            PreviewSession.ShowTextPreview(text, surfaceKind, assetItem, truncate: false);
            TextPreviewBox.Text = text; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false; StatusStripUpdate(status);
        });
    }

    private void PreviewDefaultDumpAsync(AssetItem assetItem, Object asset, string fbxHeader)
    {
        if (IsWindowClosingOrClosed) return;
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Text, assetItem, isLoading: true, loadingStatusText: $"Loading asset preview: {assetItem.Name}...");
        PreviewSession.TextContent = "Loading asset preview..."; TextPreviewBox.Text = PreviewSession.TextContent; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false;
        _ = _previewCoordinator.RunDefaultDumpPreviewAsync(
            assetItem, asset, fbxHeader, msg => logger.Log(LoggerEvent.Error, msg),
            truncated => Dispatcher.UIThread.Post(() =>
            {
                if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) return;
                PreviewSession.ShowTextPreview(truncated ?? string.Empty, truncated != null ? PreviewSurfaceKind.Text : PreviewSurfaceKind.None, assetItem, truncate: false);
                TextPreviewBox.Text = truncated ?? string.Empty; TextPreviewBox.IsVisible = truncated != null; PreviewLabel.IsVisible = truncated == null && ViewModel.Options.DisplayInfo;
            }),
            (errText, status) => PostTextFallbackResult(assetItem, PreviewSurfaceKind.Text, requestId, previewVersion, token, errText, status), token);
    }

    private PreviewAssetIdentity BuildPreviewAssetIdentity(AssetItem assetItem, Object asset, string assetKey) =>
        new(
            ProjectSessionId: _projectSessionScope?.SessionId,
            TabId: ActiveWorkspaceScope?.ActiveTabScope?.TabId,
            AssetUniqueId: assetKey,
            PathId: asset.m_PathID,
            SerializedFileName: asset.assetsFile?.fileName ?? assetItem.SourceFile?.fileName ?? string.Empty,
            ClassId: asset.type,
            DisplayName: assetItem.Name ?? string.Empty,
            ContainerPath: assetItem.Container);

    private bool CanCoalesceOntoActivePreviewSurface(PreviewAssetIdentity identity, out PreviewSession? activeSession)
    {
        activeSession = _previewLifecycle.ActiveSession;
        if (activeSession == null
            || activeSession.IsDisposed
            || activeSession.CancellationToken.IsCancellationRequested
            || !activeSession.Identity.MatchesSingleFlight(identity))
        {
            return false;
        }

        var state = activeSession.State;
        if (state is >= PreviewSessionState.Resolving and <= PreviewSessionState.Updating)
        {
            return true;
        }

        if (state is PreviewSessionState.Active or PreviewSessionState.DegradedFallback or PreviewSessionState.Suspended)
        {
            return PreviewSession.ActiveKind != PreviewSurfaceKind.None
                && (_previewSurfaceHost == null || _previewSurfaceHost.ActiveSurfaceKind != PreviewSurfaceKind.None);
        }

        return false;
    }

    private void PreviewAsset(AssetItem assetItem, Object? resolvedAsset = null, bool assetResolutionAttempted = false)
    {
        if (IsWindowClosingOrClosed) return;
        if (DeferUntilScene3DSessionResolved(() => PreviewAsset(assetItem, resolvedAsset, assetResolutionAttempted))) return;
        if (!ViewModel.Options.EnablePreview) { ClearPreview("Preview disabled"); return; }

        var assetKey = assetItem.Handle != null ? assetItem.Handle.UniqueID : assetItem.UniqueID;
        var asset = assetResolutionAttempted ? resolvedAsset : (resolvedAsset ?? ResolveAssetForPreview(assetItem));
        if (asset == null)
        {
            _previewRequestCoordinator.CancelCurrent(); _animationPreviewCoordinator.CancelCurrent(); _previewLifecycle.ResetTabResumeFlags();
            PreviewSession.ShaderPreview.Clear(); ClearMaterialShaderPreviewSession(); PreviewSession.ClearComputeShaderPreview();
            Interlocked.Increment(ref texturePreviewIdCounter);
            _lastPreviewedAssetUniqueId = assetKey;
            ClearPreview("Preview Panel");
            TextPreviewBox.Text = PreviewCoordinator.BuildPreviewUnavailableMessage(assetItem);
            TextPreviewBox.IsVisible = true;
            PreviewLabel.IsVisible = false;
            StatusStripUpdate($"Preview unavailable for {assetItem.Name}.");
            return;
        }

        var identity = BuildPreviewAssetIdentity(assetItem, asset, assetKey ?? string.Empty);
        if (CanCoalesceOntoActivePreviewSurface(identity, out var existingSession))
        {
            _lastPreviewedAssetUniqueId = assetKey;
            if ((RightTabControl == null || RightTabControl.SelectedIndex == 0)
                && (existingSession?.State == PreviewSessionState.Suspended || _tabSuspensionCoordinator.IsSuspended))
            {
                _previewLifecycle.ResumeActiveSession();
                _tabSuspensionCoordinator.ResumeTab(ActiveWorkspaceScope?.ActiveTabScope, this);
                PreviewSession.ShaderPreview.SetSuspended(false);
            }
            return;
        }

        if (RightTabControl == null || RightTabControl.SelectedIndex == 0)
        {
            EnsurePreviewTabUnsuspendedForFreshAsset();
        }

        _previewRequestCoordinator.CancelCurrent(); _animationPreviewCoordinator.CancelCurrent(); _previewLifecycle.ResetTabResumeFlags();
        PreviewSession.ShaderPreview.Clear(); ClearMaterialShaderPreviewSession(); PreviewSession.ClearComputeShaderPreview();
        Interlocked.Increment(ref texturePreviewIdCounter);
        _lastPreviewedAssetUniqueId = assetKey;

        if (_previewSurfaceHost == null || _previewPipelineRunner == null)
        {
            InitializePreviewPipeline();
        }

        var capability = PreviewCoordinator.AssessAssetCapability(asset);
        _previewSurfaceHost!.ResetSurfaceHostState(
            keepGlControlVisible: capability.KeepGlControlVisible,
            keepAudioSession: capability.KeepAudioSession,
            keepVideoSession: capability.KeepVideoSession,
            keepAvatarCompositeBuffers: capability.KeepAvatarCompositeBuffers);
        ScheduleLazyLruEviction(keepAtLeastOne: true);
        PreviewLabel.IsVisible = ViewModel.Options.DisplayInfo;
        PreviewLabel.Text = ViewModel.Options.DisplayInfo ? $"{assetItem.DisplayType}: {assetItem.Name}" : string.Empty;

        string fbxHeader = PreviewCoordinator.BuildFbxSubAssetHeader(assetItem);
        TrackWindowInFlightTask(
            RunPreviewPipelineAsync(assetItem, asset, identity, fbxHeader, forceReload: true),
            "run-preview-pipeline");
    }

    private async Task RunPreviewPipelineAsync(
        AssetItem assetItem,
        Object asset,
        PreviewAssetIdentity identity,
        string fbxHeader,
        bool forceReload)
    {
        if (IsWindowClosingOrClosed || _previewSurfaceHost == null || _previewPipelineRunner == null)
        {
            return;
        }

        var capabilityContext = PreviewCoordinator.BuildCapabilityContext(
            asset: asset,
            assetItem: assetItem,
            identity: identity,
            platformCapabilities: _compositionRoot?.PlatformCapabilities,
            enablePreview: ViewModel.Options.EnablePreview,
            isLazyMode: assetsManager.LazyLoading);

        var request = new PreviewResolutionRequest(
            Identity: identity,
            AssetItem: assetItem,
            AssetObject: asset,
            ForceReload: forceReload,
            AllowFallback: false,
            Options: InteractivePipelineOptions);

        var structuredPreview = StructuredPreview;
        var scanSnapshot = currentScanResult;
        var cacheFolder = GetCurrentCacheFolderPath();

        var services = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [StructuredMonoBehaviourSupport.TypeTreeConverterServiceKey] = (Func<MonoBehaviour, CancellationToken, Task<TypeTree>>)MonoBehaviourToTypeTree,
            [StructuredMonoBehaviourSupport.PPtrResolverServiceKey] = (Func<MonoBehaviour?, Func<int, long, AssetReferenceItem?>?>)(mono =>
            {
                if (mono == null)
                {
                    return null;
                }

                var sourceFile = mono.assetsFile;
                var semanticLookup = structuredPreview.BuildSemanticOutgoingLookupBackground(
                    sourceFile,
                    mono.m_PathID,
                    scanSnapshot,
                    cacheFolder);

                return (fileId, pathId) => structuredPreview.ResolvePPtrMetadataForInspector(
                    sourceFile,
                    fileId,
                    pathId,
                    ClassIDType.UnknownType,
                    relation: string.Empty,
                    semanticLookup);
            }),
            [Live2DPreviewProvider.LoadedSerializedFilesServiceKey] = GetLoadedFilesSnapshot(),
            [Live2DPreviewProvider.AssetsManagerServiceKey] = assetsManager,
            [AnimatorPreviewProvider.AssetsManagerServiceKey] = assetsManager
        };

        try
        {
            var result = await _previewSurfaceHost.ExecuteRequestAsync(
                _previewPipelineRunner,
                request,
                capabilityContext,
                services,
                fbxHeader).ConfigureAwait(false);

            if (result.Status == PreviewExecutionStatus.Failed
                && !IsWindowClosingOrClosed
                && _previewLifecycle.ActiveSession?.Identity.MatchesSingleFlight(identity) == true)
            {
                var failureMessage = result.FailureMessage ?? "Preview execution failed.";
                var diagnostics = result.Diagnostics;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsWindowClosingOrClosed && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                    {
                        HandlePreviewDispatchError(assetItem, failureMessage, diagnostics);
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!IsWindowClosingOrClosed)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsWindowClosingOrClosed && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                    {
                        HandlePreviewDispatchError(assetItem, ex);
                    }
                });
            }
        }
    }

    private void PreparePreviewSurfacesForAsset(
        bool keepGlControlVisible,
        bool keepAudioSession,
        bool keepVideoSession,
        bool keepAvatarCompositeBuffers)
    {
        ClearScene3DAndLive2DPreviewState(); PreviewSession.ClearGameObjectInspector();
        TextPreviewBox.IsVisible = false; TextPreviewBox.FontFamily = global::Avalonia.Media.FontFamily.Default; TextPreviewBox.FontSize = 14; ClearTextAssetPreview();
        ClearImagePreviewBitmap();
        if (GLPreviewControl != null && !keepGlControlVisible) GLPreviewControl.IsVisible = false;
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        ClearPreviewInfoOverlay(); if (!keepAudioSession) AudioReset(); if (!keepVideoSession) VideoReset();
        ClearMeshMaterialControls(); ClearPreviewCandidateControls(); ClearPreviewCacheBadge(); PreviewSession.ClearShaderPreviewDiagnostic();
        Stop2DAnimation(); HideAnimationPlayback(); GLPreviewControl?.StopAnimation();
        if (GLPreviewControl != null && !keepAvatarCompositeBuffers) GLPreviewControl.ClearAvatarCompositeAndMediaBuffers();
        currentPreviewMesh = null; currentPreviewAvatar = null; currentPreviewAnimationClip = null; currentPreviewTexture = null; currentPreviewSprite = null;
        ResetTextureArrayPreview(); ResetTextureMipmapPreview(); currentPreviewAudioClip = null; currentPreviewVideoClip = null;
    }

    private void HandlePreviewDispatchError(AssetItem assetItem, Exception ex)
    {
        if (IsWindowClosingOrClosed) return;
        var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
        var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Rendering);
        if (!DiagnosticExceptionClassifier.IsRecorded(ex))
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                logger.Log(LoggerEvent.Error, $"Error displaying preview for {assetItem.Name} [{classified.Code}]: {compact}");
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
        }
        StatusStripUpdate($"Preview error [{classified.Code}]: {ex.Message}");
        ShowPreviewErrorSurface(PreviewCoordinator.BuildPreviewErrorMessage(assetItem, ex));
    }

    private void HandlePreviewDispatchError(
        AssetItem assetItem,
        string failureMessage,
        IReadOnlyList<PreviewDiagnostic>? diagnostics)
    {
        if (IsWindowClosingOrClosed) return;
        PreviewDiagnostic? primary = null;
        PreviewDiagnostic? lastError = null;
        if (diagnostics != null)
        {
            for (int i = 0; i < diagnostics.Count; i++)
            {
                var diag = diagnostics[i];
                if (diag.Severity != PreviewDiagnosticSeverity.Error)
                {
                    continue;
                }

                lastError = diag;
                if (!IsGenericPreviewDiagnosticCode(diag.Code))
                {
                    primary = diag;
                    break;
                }
            }
        }

        primary ??= lastError;

        var code = primary?.Code ?? AssetDiagnosticCode.DecodeFailed;
        var message = !string.IsNullOrWhiteSpace(primary?.Message) ? primary.Message : failureMessage;
        var detail = !string.IsNullOrWhiteSpace(primary?.Detail) ? primary.Detail : message;
        using (GUILogger.SuppressInteractivePresentation())
        {
            logger.Log(LoggerEvent.Error, $"Error displaying preview for {assetItem.Name} [{code}]: {message}");
        }
        StatusStripUpdate($"Preview error [{code}]: {message}");
        ShowPreviewErrorSurface(
            $"Preview unavailable for '{assetItem.Name}' ({assetItem.TypeString}).{Environment.NewLine}[{code}] {message}{Environment.NewLine}{Environment.NewLine}{detail}");
    }

    private static bool IsGenericPreviewDiagnosticCode(string? code)
    {
        return string.IsNullOrWhiteSpace(code)
            || string.Equals(code, AssetDiagnosticCode.DecodeFailed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "PREVIEW_STAGE_FAILED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "PREVIEW_PIPELINE_UNHANDLED", StringComparison.OrdinalIgnoreCase);
    }

    private void ShowPreviewErrorSurface(string text)
    {
        if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        ClearImagePreviewBitmap();
        ClearTextAssetPreview();
        TextPreviewBox.Text = text;
        TextPreviewBox.IsVisible = true;
        PreviewLabel.IsVisible = false;
    }

    private sealed class MainWindowPreviewScopeContextProvider(MainWindow window) : IPreviewScopeContextProvider
    {
        public string? CurrentProjectSessionId => window._projectSessionScope?.SessionId;
        public string? CurrentTabId => window.ActiveWorkspaceScope?.ActiveTabScope?.TabId;

        public CancellationToken ParentCancellationToken =>
            window.ActiveWorkspaceScope?.ActiveTabScope?.CancellationToken
            ?? window._projectSessionScope?.CancellationToken
            ?? CancellationToken.None;

        public PreviewScope? CreatePreviewScope(string previewIdentity, string assetKey, PreviewSurfaceKind surfaceKind)
        {
            if (window.IsWindowClosingOrClosed)
            {
                return null;
            }

            try
            {
                if (window.ActiveWorkspaceScope?.ActiveTabScope is { IsDisposed: false } activeTab)
                {
                    return activeTab.BeginPreview(previewIdentity, assetKey, surfaceKind);
                }

                if (window._projectSessionScope is { IsTearingDownOrDisposed: false } session)
                {
                    return session.CreatePreviewScope(previewIdentity, assetKey, surfaceKind);
                }
            }
            catch (ObjectDisposedException)
            {
            }

            return null;
        }
    }
}
