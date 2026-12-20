#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.ProjectStorage;
using SkiaSharp;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private DispatcherTimer? _live2DPreviewTimer;
    private DateTime _live2DLastTickUtc;
    private Point _live2DLastPanPoint;
    private bool _live2DIsPanning;
    private WriteableBitmap? _live2DDisplayBitmap;
    private CancellationTokenSource? _scene3DPreviewCts;
    private CancellationTokenSource? _scene3DGlMeshFallbackSyncCts;
    private CancellationTokenSource? _scene3DGlTextureFallbackSyncCts;
    private int _scene3DActiveStreamCount;
    private int _scene3DActiveMeshStreamCount;

    private bool IsScene3DAssetStreamingActive => Volatile.Read(ref _scene3DActiveStreamCount) > 0;
    private bool IsScene3DMeshStreamingActive => Volatile.Read(ref _scene3DActiveMeshStreamCount) > 0;

    private void InitializeScene3DAndLive2DPreviewHooks()
    {
        InitializeScene3DSessionEditHooks();
        InitializeScene3DAnimationHooks();
        InitializeScene3DShaderViewHooks();
        InitializeUiAndParticlePreviewHooks();
        ViewModel.Scene3DPreview.FiltersChanged += () =>
        {
            GLPreviewControl.SyncScene3DSettingsFromViewModel();
            if (!_deferScene3DShaderViewStartDuringSceneLoad
                && ViewModel.Scene3DPreview.IsSceneModeActive
                && ViewModel.Scene3DPreview.IsShaderViewEnabled
                && !IsWindowClosingOrClosed)
            {
                TickScene3DShaderView();
            }
        };
        ViewModel.Scene3DPreview.ResetCameraRequested += () => GLPreviewControl.ResetSceneFreeCamera();
        ViewModel.Scene3DPreview.CameraChanged += () => GLPreviewControl.ApplySelectedSceneCamera();
        ViewModel.Scene3DPreview.CancelLoadingRequested += () =>
        {
            CancelPendingScene3DPreview();
            ResumeScene3DShaderViewAfterAbortedTransition();
        };
        ViewModel.Scene3DPreview.ExitSceneModeRequested += () =>
        {
            _activeScene3DTabState = null;
            CloseAllDockedEditors(restoreLivePreview: true);
            ResetScene3DSessionEdits(stopShaderView: false);
            CancelPendingScene3DPreview();
            GLPreviewControl.ClearScene3DMode();
            GLPreviewControl.IsVisible = false;
            if (SceneGpuPreviewHost != null)
            {
                SceneGpuPreviewHost.IsVisible = false;
            }
            if (SceneOverlayHost != null)
            {
                SceneOverlayHost.IsVisible = false;
            }
            PreviewLabel.IsVisible = true;
            if (!IsSuppressingWorkspaceTabFeedback && ViewModel.WorkspaceTabs.ActiveTab?.HasScene3D == true)
            {
                ViewModel.WorkspaceTabs.ClearContent(persist: true);
            }
        };

        ViewModel.Live2DPreview.FrameInvalidated += RenderLive2DPreviewFrame;
        ViewModel.Live2DPreview.CloseRequested += () =>
        {
            _live2DPreviewTimer?.Stop();
            Live2DPreviewImage.Source = null;
            _live2DDisplayBitmap?.Dispose();
            _live2DDisplayBitmap = null;
            PreviewLabel.IsVisible = true;
        };

        if (Live2DPreviewViewport != null)
        {
            Live2DPreviewViewport.PointerPressed += Live2DPreviewViewport_PointerPressed;
            Live2DPreviewViewport.PointerReleased += Live2DPreviewViewport_PointerReleased;
            Live2DPreviewViewport.PointerMoved += Live2DPreviewViewport_PointerMoved;
            Live2DPreviewViewport.PointerWheelChanged += Live2DPreviewViewport_PointerWheelChanged;
        }

        _live2DPreviewTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(33) // ~30 FPS
        };
        _live2DPreviewTimer.Tick += (_, _) =>
        {
            if (IsWindowClosingOrClosed || !ViewModel.Live2DPreview.IsActive)
            {
                _live2DPreviewTimer.Stop();
                return;
            }
            var now = DateTime.UtcNow;
            double dt = Math.Clamp((now - _live2DLastTickUtc).TotalSeconds, 0.0, 0.1);
            _live2DLastTickUtc = now;
            if (ViewModel.Live2DPreview.IsPlaying)
            {
                ViewModel.Live2DPreview.StepFrame(dt);
            }
        };
    }

    private void CancelPendingScene3DPreview()
    {
        var prev = Interlocked.Exchange(ref _scene3DPreviewCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
            prev.Dispose();
        }

        var prevMeshSync = Interlocked.Exchange(ref _scene3DGlMeshFallbackSyncCts, null);
        if (prevMeshSync != null)
        {
            try { prevMeshSync.Cancel(); } catch (ObjectDisposedException) { }
            prevMeshSync.Dispose();
        }
        var prevTexSync = Interlocked.Exchange(ref _scene3DGlTextureFallbackSyncCts, null);
        if (prevTexSync != null)
        {
            try { prevTexSync.Cancel(); } catch (ObjectDisposedException) { }
            prevTexSync.Dispose();
        }
    }

    internal void ClearScene3DAndLive2DPreviewState()
    {
        _activeScene3DTabState = null;
        _scene3DAnimWasPlayingBeforeTabSwitch = false;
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
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (!skipWorkspaceTabUpdate || (_scene3DSessionEdits.HasPendingEdits && !_scene3DLeavePromptActive))
        {
            if (!await ConfirmLeaveScene3DSessionAsync() || IsWindowClosingOrClosed)
            {
                return;
            }
        }

        // Resolve target node smartly: if user clicked Preview 3D while a placeholder row
        // ("Loading scene hierarchy..." / "Expand to load...") is selected, climb to its parent scene!
        var targetNode = selectedNode
            ?? (skipWorkspaceTabUpdate ? null : SceneTreeView?.SelectedItem as GameObjectNode)
            ?? (skipWorkspaceTabUpdate ? null : SceneHierarchy.SelectedNode);

        while (targetNode != null && targetNode.IsPlaceholder)
        {
            targetNode = targetNode.Parent;
        }

        if (targetNode == null && !skipWorkspaceTabUpdate)
        {
            var checkedNodes = GetSelectedParentNodes();
            if (checkedNodes.Count > 0)
            {
                targetNode = checkedNodes[0];
            }
        }

        var loadedFilesSnapshot = assetsManager.assetsFileList.ToList();
        if (targetNode == null && loadedFilesSnapshot.Count == 0 && string.IsNullOrWhiteSpace(restoreSceneState?.SceneCacheKey))
        {
            const string msg = "Select a scene or GameObject in Scene Hierarchy and click 'Preview 3D', or load a scene/bundle first.";
            StatusStripUpdate(msg);
            if (!skipWorkspaceTabUpdate)
            {
                await ViewModel.DialogService.ShowMessageAsync("Full-Scene 3D Preview", msg);
            }
            return;
        }

        GameObjectNode? sceneRoot = targetNode != null ? SceneGlbExportService.FindSceneRootNode(targetNode) : null;
        GameObjectNode? previewTargetNode = targetNode != null ? (entireScene ? sceneRoot : targetNode) : null;
        var descriptor = sceneRoot?.LazyScene;

        string title = previewTargetNode != null && !string.IsNullOrWhiteSpace(previewTargetNode.Name)
            ? previewTargetNode.Name
            : (!string.IsNullOrWhiteSpace(restoreSceneState?.SceneTitle)
                ? restoreSceneState!.SceneTitle
                : (loadedFilesSnapshot.Count == 1 ? loadedFilesSnapshot[0].fileName : $"Scene ({loadedFilesSnapshot.Count} files)"));

        // Cancel any previous in-flight 3D preview and IMMEDIATELY switch UI into live loading state!
        CancelPendingScene3DPreview();
        var cts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _scene3DPreviewCts, cts);
        if (prevCts != null)
        {
            try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
            prevCts.Dispose();
        }
        var token = cts.Token;

        var previewFinishedLoading = false;
        void ReportPreviewLoading(int percent, string status)
        {
            if (token.IsCancellationRequested || Volatile.Read(ref previewFinishedLoading)) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (IsWindowClosingOrClosed || token.IsCancellationRequested || Volatile.Read(ref previewFinishedLoading)) return;
                ViewModel.Scene3DPreview.UpdateLoadingProgress(percent, status);
                StatusStripUpdate(status);
            }, DispatcherPriority.Background);
        }

        // Dismiss competing inspector/preview panels immediately so the user sees live progress right away.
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
        if (SceneGpuPreviewHost != null)
        {
            SceneGpuPreviewHost.IsVisible = false;
        }
        if (SceneOverlayHost != null)
        {
            SceneOverlayHost.IsVisible = false;
        }
        TextPreviewBox.Text = string.Empty;
        TextPreviewBox.IsVisible = false;
        PreviewLabel.IsVisible = false;
        if (ImagePreviewBox != null)
        {
            ImagePreviewBox.Source = null;
            ImagePreviewBox.IsVisible = false;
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

        var initialCountHint = descriptor is { GameObjectCount: > 0 }
            ? $" ({descriptor.GameObjectCount:N0} objects, {Math.Max(0, descriptor.RendererCount):N0} renderers)"
            : string.Empty;
        ViewModel.Scene3DPreview.BeginLoading($"Loading 3D Preview: {title}", $"Preparing scene{initialCountHint}...");
        StatusStripUpdate($"Loading 3D preview for '{title}'{initialCountHint}...");

        var cacheFolder = GetCurrentCacheFolderPath();
        var scanResultForCache = currentScanResult;
        bool hasCacheFolder = !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder);
        string? cacheSignature = null;
        var projectRoot = !string.IsNullOrWhiteSpace(cacheFolder) ? cacheFolder : assetsManager.ProjectRoot;
        string? sceneCacheKey = descriptor != null
            ? SQLiteProjectIndexCache.BuildSceneCacheKey(descriptor)
            : (!string.IsNullOrWhiteSpace(restoreSceneState?.SceneCacheKey) ? restoreSceneState!.SceneCacheKey : null);
        bool canUseFullScene3DCache = entireScene
            && hasCacheFolder
            && scanResultForCache != null
            && !string.IsNullOrWhiteSpace(sceneCacheKey);

        var activeSceneState = BuildActiveScene3DTabState(
            title: title,
            descriptor: descriptor,
            previewTargetNode: previewTargetNode,
            sceneCacheKey: sceneCacheKey,
            entireScene: entireScene,
            loadedFilesSnapshot: loadedFilesSnapshot,
            restoreSceneState: restoreSceneState);
        _activeScene3DTabState = activeSceneState;
        if (!skipWorkspaceTabUpdate)
        {
            OnWorkspaceTabsScene3DOpened(activeSceneState, title);
        }

        int reportedRenderers = descriptor?.RendererCount ?? -1;

        try
        {
            Scene3DPreviewSnapshot? snapshot = null;
            bool loadedFromScene3DCache = false;
            bool useStreamingGpuUpload = false;

            // 1. Fast warm-cache path (memory-less): load ONLY the lightweight layout metadata from SQLite
            // with ZERO bundle loading into assetsManager; meshes and textures stream 1 bundle at a time to GPU!
            if (canUseFullScene3DCache)
            {
                snapshot = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    cacheSignature ??= _sqliteCache.GetFolderSignature(scanResultForCache!);
                    if (string.IsNullOrWhiteSpace(cacheSignature)
                        || !_sqliteCache.TryLoadCachedScene3DLayout(cacheFolder!, cacheSignature, sceneCacheKey!, out var cachedLayout)
                        || cachedLayout == null)
                    {
                        return null;
                    }

                    ReportPreviewLoading(50, $"Loaded cached 3D layout: {cachedLayout.Items.Count:N0} instances, {cachedLayout.UniqueMeshes.Count:N0} unique meshes...");
                    var metadataSnapshot = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(cachedLayout, token);
                    if (metadataSnapshot.CanPreview(entireScene, reportedRenderers))
                    {
                        loadedFromScene3DCache = true;
                        useStreamingGpuUpload = true;
                        _ = Scene3DCullingAccelerator.GetOrCreate(metadataSnapshot);
                        PrebuildColliderMeshesOffUiThread(metadataSnapshot, token);
                        return metadataSnapshot;
                    }

                    return null;
                }, token);
            }

            // 2. Memory-less lazy cold-build path: never loads whole bundles into assetsManager or calls
            // ResolveAndLoadSceneDependencies(2048); reads scene graph, materials, shaders, and mesh headers
            // ephemerally 1 bundle at a time and streams geometry + textures directly to GPU!
            if (snapshot == null && assetsManager.LazyLoading && (descriptor != null || previewTargetNode != null))
            {
                snapshot = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    if (cacheSignature == null && scanResultForCache != null && hasCacheFolder)
                    {
                        cacheSignature = _sqliteCache.GetFolderSignature(scanResultForCache);
                    }
                    List<GameObject>? alreadyLoadedRoots = null;
                    if (previewTargetNode != null && (!entireScene || descriptor == null))
                    {
                        var collected = CollectRootGameObjectsForPreview(previewTargetNode);
                        if (collected.Count > 0)
                        {
                            alreadyLoadedRoots = collected;
                        }
                    }

                    if (descriptor == null && alreadyLoadedRoots == null) return null;

                    long targetSubtreePathId = !entireScene && previewTargetNode != null
                        ? (previewTargetNode.GameObject?.m_PathID ?? previewTargetNode.CachedGameObjectPathId)
                        : 0L;

                    var lazyBuilt = Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(
                        mainAssetsManager: assetsManager,
                        descriptor: descriptor,
                        alreadyLoadedRoots: alreadyLoadedRoots,
                        sceneTitle: title,
                        entireScene: entireScene,
                        targetSubtreeGameObjectPathId: targetSubtreePathId,
                        resolveDiskPathByFileName: ResolveSceneDependencyDiskPath,
                        shouldPreserveMaterialTextureAlpha: ShouldPreserveMaterialTextureAlpha,
                        sqliteCache: _sqliteCache,
                        cacheFolder: cacheFolder,
                        cacheSignature: cacheSignature,
                        cancellationToken: token,
                        progressCallback: (pct, _, msg) => ReportPreviewLoading(pct, msg));

                    useStreamingGpuUpload = true;
                    if (lazyBuilt == null)
                    {
                        throw new InvalidDataException($"Could not read the scene graph for '{title}'.");
                    }

                    if (lazyBuilt.CanPreview(entireScene, reportedRenderers))
                    {
                        _ = Scene3DCullingAccelerator.GetOrCreate(lazyBuilt);
                        PrebuildColliderMeshesOffUiThread(lazyBuilt, token);
                    }
                    return lazyBuilt;
                }, token);
            }

            // Assemble from loaded objects when the project is eager or the selection exists only in memory.
            if (snapshot == null)
            {
                if (!assetsManager.LazyLoading && sceneRoot != null && sceneRoot.IsLazySceneRoot && !sceneRoot.IsSceneLoaded)
                {
                    ReportPreviewLoading(5, $"Loading scene hierarchy '{sceneRoot.Name}'{initialCountHint}...");
                    sceneRoot.IsExpanded = true;
                    await ExpandLazySceneNodeAsync(sceneRoot);
                    if (IsWindowClosingOrClosed || token.IsCancellationRequested)
                    {
                        return;
                    }
                }

                snapshot = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    if (cacheSignature == null && scanResultForCache != null && hasCacheFolder)
                    {
                        cacheSignature = _sqliteCache.GetFolderSignature(scanResultForCache);
                    }
                    using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                    var resolverContext = new SceneExportResolverContext();
                    var surfaceByMatPtrKey = new Dictionary<string, Scene3DResolvedSurface?>(StringComparer.Ordinal);
                    var surfaceByMatAssetId = new Dictionary<string, Scene3DResolvedSurface?>(StringComparer.Ordinal);
                    var resolvedSlotsByMeshRendererKey = new Dictionary<string, List<ResolvedMeshSubMeshMaterial>>(StringComparer.Ordinal);

                    // Reuse MaterialPbrApproximationResolver + full Material Variant (m_Parent) inheritance chain
                    // (identical to GLB export's ModelConverter.Materials and Asset List's PBR Material preview!).
                    Scene3DResolvedSurface? ResolveSurfaceFromLoadedMaterial(Material rootMat)
                    {
                        // 1. Materialize full m_Parent Material Variant chain (up to depth 8) so inherited
                        // BaseColor, Metallic, Roughness, Emission, AlphaMode, and _BaseMap/_MainTex resolve 100%!
                        var variantChain = new List<Material>(4);
                        var seenMats = new HashSet<Material>(ReferenceEqualityComparer.Instance);
                        Material? cursor = rootMat;
                        int depth = 0;
                        while (cursor != null && depth++ < 8 && seenMats.Add(cursor))
                        {
                            variantChain.Add(cursor);
                            if (cursor.m_Parent != null && !cursor.m_Parent.IsNull)
                            {
                                if (!cursor.m_Parent.TryGet(out var parentMat) && assetsManager.LazyLoading)
                                {
                                    var parentHandle = FindMaterialHandleForPPtr(cursor, cursor.m_Parent);
                                    parentMat = parentHandle != null
                                        ? ResolveSemanticRelationHandleForPreview(parentHandle) as Material
                                        : null;
                                }
                                cursor = parentMat;
                            }
                            else
                            {
                                break;
                            }
                        }

                        // 2. Resolve Shader across variant chain (including lazy cross-bundle shaders!) and inspect SubShader tags/passes
                        Shader? resolvedShader = null;
                        string resolvedShaderName = string.Empty;
                        for (int m = 0; m < variantChain.Count && string.IsNullOrEmpty(resolvedShaderName); m++)
                        {
                            var owner = variantChain[m];
                            var shaderPtr = owner.m_Shader;
                            if (shaderPtr == null || shaderPtr.IsNull) continue;
                            if (shaderPtr.TryGet(out var loadedShader) && loadedShader != null)
                            {
                                resolvedShader = loadedShader;
                                resolvedShaderName = !string.IsNullOrWhiteSpace(loadedShader.m_ParsedForm?.m_Name)
                                    ? loadedShader.m_ParsedForm!.m_Name.Trim()
                                    : (loadedShader.m_Name ?? string.Empty).Trim();
                                break;
                            }

                            if (assetsManager.LazyLoading && shaderPtr.TryGetAssetsFile(out var shaderSf) && shaderSf != null)
                            {
                                var shHandle = assetsManager.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(shaderSf, shaderPtr.m_PathID));
                                if (shHandle != null)
                                {
                                    if (ResolveSemanticRelationHandleForPreview(shHandle) is Shader lazyShader)
                                    {
                                        resolvedShader = lazyShader;
                                        resolvedShaderName = !string.IsNullOrWhiteSpace(lazyShader.m_ParsedForm?.m_Name)
                                            ? lazyShader.m_ParsedForm!.m_Name.Trim()
                                            : (lazyShader.m_Name ?? shHandle.Name ?? string.Empty).Trim();
                                        break;
                                    }
                                    if (!string.IsNullOrWhiteSpace(shHandle.Name))
                                    {
                                        resolvedShaderName = shHandle.Name.Trim();
                                        break;
                                    }
                                }
                            }
                        }

                        bool shaderHasCutoutTag = false;
                        bool shaderHasTransparentTag = false;
                        bool shaderForwardPassIsBlend = false;

                        // Check variant chain keywords and custom cutout floats (generic Unity/URP/ShaderGraph conventions)
                        for (int m = 0; m < variantChain.Count && !shaderHasCutoutTag; m++)
                        {
                            var vm = variantChain[m];
                            if (vm.m_ValidKeywords != null)
                            {
                                for (int ki = 0; ki < vm.m_ValidKeywords.Length; ki++)
                                {
                                    var kw = vm.m_ValidKeywords[ki];
                                    if (string.IsNullOrWhiteSpace(kw)) continue;
                                    if (kw.Contains("ALPHATEST", StringComparison.OrdinalIgnoreCase)
                                        || kw.Contains("ALPHACLIP", StringComparison.OrdinalIgnoreCase)
                                        || kw.Contains("ALPHA_TEST", StringComparison.OrdinalIgnoreCase)
                                        || kw.Contains("ALPHA_CLIP", StringComparison.OrdinalIgnoreCase)
                                        || kw.Contains("CUTOUT", StringComparison.OrdinalIgnoreCase))
                                    {
                                        shaderHasCutoutTag = true;
                                        break;
                                    }
                                }
                            }
                            var vmFloats = vm.m_SavedProperties?.m_Floats;
                            if (!shaderHasCutoutTag && vmFloats != null)
                            {
                                for (int fi = 0; fi < vmFloats.Length; fi++)
                                {
                                    var fk = vmFloats[fi].Key;
                                    if (string.IsNullOrWhiteSpace(fk)) continue;
                                    if ((string.Equals(fk, "_AlphaTest", StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(fk, "_AlphaClip", StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(fk, "_UseAlphaClip", StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(fk, "_EnableAlphaCutoff", StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(fk, "_AlphaClipping", StringComparison.OrdinalIgnoreCase))
                                        && vmFloats[fi].Value >= 0.5f)
                                    {
                                        shaderHasCutoutTag = true;
                                        break;
                                    }
                                }
                            }
                        }

                        var parsedSubShaders = resolvedShader?.m_ParsedForm?.m_SubShaders;
                        if (parsedSubShaders is { Length: > 0 } && parsedSubShaders[0] != null)
                        {
                            var sub0 = parsedSubShaders[0];
                            if (sub0.m_Tags?.tags != null)
                            {
                                for (int ti = 0; ti < sub0.m_Tags.tags.Length; ti++)
                                {
                                    var kv = sub0.m_Tags.tags[ti];
                                    if (string.Equals(kv.Key, "RenderType", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (string.Equals(kv.Value, "TransparentCutout", StringComparison.OrdinalIgnoreCase))
                                            shaderHasCutoutTag = true;
                                        else if (string.Equals(kv.Value, "Transparent", StringComparison.OrdinalIgnoreCase))
                                            shaderHasTransparentTag = true;
                                    }
                                    else if (string.Equals(kv.Key, "Queue", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                                    {
                                        if (kv.Value.Contains("AlphaTest", StringComparison.OrdinalIgnoreCase))
                                            shaderHasCutoutTag = true;
                                        else if (kv.Value.Contains("Transparent", StringComparison.OrdinalIgnoreCase)
                                            || kv.Value.Contains("Overlay", StringComparison.OrdinalIgnoreCase))
                                            shaderHasTransparentTag = true;
                                    }
                                }
                            }

                            if (sub0.m_Passes != null)
                            {
                                for (int pi = 0; pi < sub0.m_Passes.Length; pi++)
                                {
                                    var pass = sub0.m_Passes[pi];
                                    if (pass == null || pass.m_Type != PassType.Normal) continue;
                                    var rt0 = pass.m_State?.rtBlend is { Length: > 0 } ? pass.m_State.rtBlend[0] : null;
                                    if (rt0?.destBlend != null && string.IsNullOrEmpty(rt0.destBlend.name) && rt0.destBlend.val >= 0.5f)
                                    {
                                        shaderForwardPassIsBlend = true;
                                        break;
                                    }
                                }
                            }
                        }

                        // 3. Extract exact PBR material surface using Asset List's MaterialPbrApproximationResolver!
                        var pbr = MaterialPbrApproximationResolver.Resolve(
                            rootMat,
                            string.IsNullOrWhiteSpace(resolvedShaderName) ? null : resolvedShaderName);
                        var baseColor = pbr.BaseColor;
                        var alphaMode = Scene3DSceneBuilder.InferSceneAlphaMode(
                            pbr,
                            rootMat.m_Name,
                            string.IsNullOrWhiteSpace(resolvedShaderName) ? pbr.ShaderName : resolvedShaderName,
                            shaderHasCutoutTag: shaderHasCutoutTag,
                            shaderHasTransparentTag: shaderHasTransparentTag,
                            shaderForwardPassIsBlend: shaderForwardPassIsBlend);
                        bool preserveAlpha = alphaMode != MaterialPbrAlphaMode.Opaque
                            || ShouldPreserveMaterialTextureAlpha(rootMat, string.IsNullOrWhiteSpace(resolvedShaderName) ? pbr.ShaderName : resolvedShaderName);
                        if (preserveAlpha && alphaMode == MaterialPbrAlphaMode.Opaque)
                        {
                            alphaMode = MaterialPbrAlphaMode.Mask;
                        }
                        Scene3DSceneBuilder.ClampSceneInstancedPbrScalars(pbr, out float effectiveMetallic, out float effectiveRoughness);

                        string texAssetId = string.Empty;
                        Texture2D? directTex = null;
                        var uvScaleOffset = new System.Numerics.Vector4(
                            float.IsFinite(pbr.BaseColorScale.X) && MathF.Abs(pbr.BaseColorScale.X) > 1e-5f ? pbr.BaseColorScale.X : 1f,
                            float.IsFinite(pbr.BaseColorScale.Y) && MathF.Abs(pbr.BaseColorScale.Y) > 1e-5f ? pbr.BaseColorScale.Y : 1f,
                            float.IsFinite(pbr.BaseColorOffset.X) ? pbr.BaseColorOffset.X : 0f,
                            float.IsFinite(pbr.BaseColorOffset.Y) ? pbr.BaseColorOffset.Y : 0f);

                        void TryAcceptTexEnv(Material ownerMat, UnityTexEnv? env)
                        {
                            if (env?.m_Texture == null || env.m_Texture.IsNull) return;
                            if (env.m_Texture.TryGet(out var loaded) && loaded is Texture2D t2d)
                            {
                                directTex = t2d;
                                texAssetId = GetPreviewObjectKey(t2d);
                                uvScaleOffset = Scene3DSceneBuilder.ExtractUvScaleOffset(env);
                                return;
                            }
                            if (assetsManager.LazyLoading)
                            {
                                var texHandle = FindTextureHandleForPPtr(ownerMat, env.m_Texture);
                                if (texHandle != null && !string.IsNullOrWhiteSpace(texHandle.UniqueID))
                                {
                                    texAssetId = texHandle.UniqueID;
                                    uvScaleOffset = Scene3DSceneBuilder.ExtractUvScaleOffset(env);
                                    return;
                                }

                                // Fallback identical to GLB exporter's ResolveTextureForModelConverter
                                var fallbackTex = ResolveTexturePPtrForPreview(ownerMat, env.m_Texture);
                                if (fallbackTex != null)
                                {
                                    directTex = fallbackTex;
                                    texAssetId = GetPreviewObjectKey(fallbackTex);
                                    uvScaleOffset = Scene3DSceneBuilder.ExtractUvScaleOffset(env);
                                }
                            }
                        }

                        // 3. Resolve diffuse texture walking child -> parent -> grandparent:
                        // 3a. Exact BaseColorSlot chosen by MaterialPbrApproximationResolver first
                        if (!string.IsNullOrWhiteSpace(pbr.BaseColorSlot?.PropertyName))
                        {
                            var pbrSlotName = pbr.BaseColorSlot!.PropertyName;
                            for (int m = 0; m < variantChain.Count && string.IsNullOrEmpty(texAssetId) && directTex == null; m++)
                            {
                                var owner = variantChain[m];
                                var envs = owner.m_SavedProperties?.m_TexEnvs;
                                if (envs == null) continue;
                                for (int i = 0; i < envs.Length; i++)
                                {
                                    if (string.Equals(envs[i].Key, pbrSlotName, StringComparison.OrdinalIgnoreCase))
                                    {
                                        TryAcceptTexEnv(owner, envs[i].Value);
                                        if (!string.IsNullOrEmpty(texAssetId) || directTex != null) break;
                                    }
                                }
                            }
                        }

                        // 3b. Preferred diffuse slot order across the entire variant chain
                        if (string.IsNullOrEmpty(texAssetId) && directTex == null)
                        {
                            foreach (var preferredSlot in MaterialPreviewBuilder.PreferredTextureSlots)
                            {
                                for (int m = 0; m < variantChain.Count && string.IsNullOrEmpty(texAssetId) && directTex == null; m++)
                                {
                                    var owner = variantChain[m];
                                    var envs = owner.m_SavedProperties?.m_TexEnvs;
                                    if (envs == null) continue;
                                    for (int i = 0; i < envs.Length; i++)
                                    {
                                        if (string.Equals(envs[i].Key, preferredSlot, StringComparison.OrdinalIgnoreCase))
                                        {
                                            TryAcceptTexEnv(owner, envs[i].Value);
                                            if (!string.IsNullOrEmpty(texAssetId) || directTex != null) break;
                                        }
                                    }
                                }
                                if (!string.IsNullOrEmpty(texAssetId) || directTex != null) break;
                            }
                        }

                        // 3c. Any non-diffuse-filtered texture slot across the entire variant chain
                        if (string.IsNullOrEmpty(texAssetId) && directTex == null)
                        {
                            for (int m = 0; m < variantChain.Count && string.IsNullOrEmpty(texAssetId) && directTex == null; m++)
                            {
                                var owner = variantChain[m];
                                var envs = owner.m_SavedProperties?.m_TexEnvs;
                                if (envs == null) continue;
                                for (int i = 0; i < envs.Length; i++)
                                {
                                    if (string.IsNullOrWhiteSpace(envs[i].Key)
                                        || MaterialPreviewBuilder.IsNonDiffuseTextureSlot(envs[i].Key))
                                    {
                                        continue;
                                    }
                                    TryAcceptTexEnv(owner, envs[i].Value);
                                    if (!string.IsNullOrEmpty(texAssetId) || directTex != null) break;
                                }
                            }
                        }

                        // 3d. SQLite MaterialCache / MaterialTextures fallback across the variant chain
                        if (string.IsNullOrEmpty(texAssetId)
                            && directTex == null
                            && assetsManager.LazyLoading
                            && !string.IsNullOrWhiteSpace(cacheFolder)
                            && !string.IsNullOrWhiteSpace(cacheSignature))
                        {
                            for (int m = 0; m < variantChain.Count && string.IsNullOrEmpty(texAssetId); m++)
                            {
                                var owner = variantChain[m];
                                if (owner.assetsFile == null) continue;
                                var matUniqueId = AssetHandle.BuildUniqueID(owner.assetsFile, owner.m_PathID);
                                var cachedMat = _sqliteCache.LoadMaterialCacheEntry(cacheFolder, cacheSignature, matUniqueId);
                                if (cachedMat != null
                                    && !string.IsNullOrWhiteSpace(cachedMat.MainTextureAssetId)
                                    && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(cachedMat.MainTextureSlotName))
                                {
                                    texAssetId = cachedMat.MainTextureAssetId;
                                    break;
                                }
                                var texIds = _sqliteCache.LoadMaterialTextureAssetIds(cacheFolder, cacheSignature, matUniqueId, slotName: null);
                                if (texIds.Count > 0)
                                {
                                    texAssetId = texIds[0];
                                    break;
                                }
                            }
                        }

                        string rootMatSfName = rootMat.assetsFile?.fileName ?? string.Empty;
                        string rootMatAssetId = rootMat.assetsFile != null
                            ? AssetHandle.BuildUniqueID(rootMat.assetsFile, rootMat.m_PathID)
                            : string.Empty;
                        string effectiveShaderName = !string.IsNullOrWhiteSpace(resolvedShaderName)
                            ? resolvedShaderName
                            : (!string.IsNullOrWhiteSpace(pbr.ShaderName) ? pbr.ShaderName : string.Empty);
                        bool isUnlit = pbr.IsUnlit || pbr.Workflow == MaterialPbrWorkflow.Unlit;
                        bool isToon = !isUnlit && Scene3DSceneBuilder.InferIsToon(pbr, rootMat.m_Name ?? string.Empty, effectiveShaderName);
                        bool isDoubleSided = Scene3DSceneBuilder.InferIsDoubleSided(pbr, alphaMode, rootMat.m_Name ?? string.Empty, effectiveShaderName);
                        HashSet<string>? rootMatKeywords = rootMat.m_ValidKeywords is { Length: > 0 } validKeywords
                            ? new HashSet<string>(validKeywords, StringComparer.OrdinalIgnoreCase)
                            : null;
                        bool isVertexColorMaterial = Scene3DSceneBuilder.InferIsVertexColorMaterial(
                            effectiveShaderName,
                            keywords: rootMatKeywords);
                        var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
                            isUnlit: isUnlit,
                            isToon: isToon,
                            hasDiffuseTexture: !string.IsNullOrEmpty(texAssetId) || directTex != null,
                            hasSecondaryPbrMaps: false,
                            hasMaterialOrShaderIdentity: !string.IsNullOrWhiteSpace(effectiveShaderName) || !string.IsNullOrWhiteSpace(rootMat.m_Name));

                        return new Scene3DResolvedSurface(
                            BaseColor: baseColor,
                            TextureAssetId: texAssetId,
                            UvScaleOffset: uvScaleOffset,
                            PreserveAlpha: preserveAlpha,
                            MaterialName: rootMat.m_Name ?? string.Empty,
                            DirectTexture: directTex,
                            Metallic: effectiveMetallic,
                            Roughness: effectiveRoughness,
                            AlphaCutoff: pbr.AlphaCutoff,
                            AlphaMode: (int)alphaMode,
                            IsUnlit: isUnlit,
                            EmissionColor: pbr.EmissionColor,
                            NormalScale: float.IsFinite(pbr.NormalScale) ? Math.Clamp(pbr.NormalScale, 0f, 4f) : 1f,
                            IsDoubleSided: isDoubleSided,
                            IsToon: isToon,
                            ShadingMode: shadingMode,
                            ShaderName: effectiveShaderName,
                            MaterialAssetId: rootMatAssetId,
                            MaterialSourceFileName: rootMatSfName,
                            MaterialPathId: rootMat.m_PathID,
                            HdrpLit: pbr.HdrpLit?.ResolveMaps(map =>
                            {
                                foreach (var owner in variantChain)
                                {
                                    if (owner.m_SavedProperties?.m_TexEnvs is not { } slots) continue;
                                    foreach (var slot in slots)
                                    {
                                        if (slot.Key != map.Property || slot.Value?.m_Texture is not { IsNull: false } ptr) continue;
                                        if (ptr.TryGet(out var value) && value is Texture2D texture)
                                            return map with { AssetId = GetPreviewObjectKey(texture), Texture = texture };
                                        if (FindTextureHandleForPPtr(owner, ptr) is { } handle)
                                            return map with { AssetId = handle.UniqueID };
                                    }
                                }
                                throw new InvalidOperationException($"Cannot resolve HDRP texture {map.Property}.");
                            }),
                            IsVertexColorMaterial: isVertexColorMaterial);
                    }

                    Scene3DResolvedSurface? ResolveSurfaceByMaterialAssetId(string matAssetId)
                    {
                        if (string.IsNullOrWhiteSpace(matAssetId)) return null;
                        if (surfaceByMatAssetId.TryGetValue(matAssetId, out var cachedSurface))
                        {
                            return cachedSurface;
                        }

                        Scene3DResolvedSurface? resolved = null;

                        // Always prefer the real Material object (in memory or materialized once per unique material)
                        // so Material Variants (m_Parent), Shader tags, AlphaMode/Cutout, and PBR parameters resolve 100%!
                        var matHandle = ResolveMaterialHandleByAssetIdForPreview(matAssetId);
                        if (matHandle?.RealObject is Material inMemoryMat)
                        {
                            resolved = ResolveSurfaceFromLoadedMaterial(inMemoryMat);
                        }
                        else if (matHandle != null && ResolveSemanticRelationHandleForPreview(matHandle) is Material loadedMat)
                        {
                            resolved = ResolveSurfaceFromLoadedMaterial(loadedMat);
                        }

                        if (resolved == null && !string.IsNullOrWhiteSpace(cacheFolder) && !string.IsNullOrWhiteSpace(cacheSignature))
                        {
                            // Fallback when the Material's source bundle is missing or encrypted: follow SQLite MaterialCache chain
                            // (including textureless/procedural/water materials that have no diffuse MainTextureAssetId).
                            Scene3DSceneBuilder.TrySplitAssetUniqueId(matAssetId, out var cachedMatSfName, out var cachedMatPathId);
                            resolved = Scene3DStreamingSceneAssembler.ResolveSurfaceFromSqliteMaterialCacheById(
                                matAssetId,
                                cachedMatSfName,
                                cachedMatPathId,
                                ShouldPreserveMaterialTextureAlpha,
                                _sqliteCache,
                                cacheFolder,
                                cacheSignature);
                        }

                        surfaceByMatAssetId[matAssetId] = resolved;
                        return resolved;
                    }

                    Scene3DResolvedSurface? ResolveScene3DPreviewSurface(Renderer renderer, Mesh mesh, int slotIndex)
                    {
                        PPtr<Material>? matPtr = null;
                        if (renderer.m_Materials != null && renderer.m_Materials.Length > 0)
                        {
                            int idx = slotIndex;
                            if (idx < 0 || idx >= renderer.m_Materials.Length)
                            {
                                if (renderer.m_StaticBatchInfo is { subMeshCount: > 0 } sbi
                                    && slotIndex + sbi.firstSubMesh < renderer.m_Materials.Length)
                                {
                                    idx = slotIndex + sbi.firstSubMesh;
                                }
                                else
                                {
                                    idx = Math.Clamp(slotIndex, 0, renderer.m_Materials.Length - 1);
                                }
                            }
                            matPtr = renderer.m_Materials[idx];
                        }

                        if (matPtr != null && !matPtr.IsNull)
                        {
                            var ptrKey = $"{renderer.assetsFile?.fileName ?? string.Empty}|{matPtr.m_FileID}|{matPtr.m_PathID}";
                            if (surfaceByMatPtrKey.TryGetValue(ptrKey, out var cached))
                            {
                                return cached;
                            }

                            Scene3DResolvedSurface? resolved = null;

                            // 1. O(1) SQLite MaterialCache hit via FindMaterialHandleForPPtr (zero bundle I/O!)
                            if (assetsManager.LazyLoading)
                            {
                                var matHandle = FindMaterialHandleForPPtr(renderer, matPtr);
                                if (matHandle != null && !string.IsNullOrWhiteSpace(matHandle.UniqueID))
                                {
                                    resolved = ResolveSurfaceByMaterialAssetId(matHandle.UniqueID);
                                }
                            }

                            // 2. Direct in-memory Material PPtr (Eager mode or already materialized material)
                            if (resolved == null && matPtr.TryGet(out var directMat) && directMat != null)
                            {
                                resolved = ResolveSurfaceFromLoadedMaterial(directMat);
                            }

                            surfaceByMatPtrKey[ptrKey] = resolved;
                            if (resolved != null)
                            {
                                return resolved;
                            }
                        }

                        // 3. Fallback: existing v15 MeshMaterialResolvedCache lookup (same as single-mesh preview!)
                        if (assetsManager.LazyLoading && mesh.assetsFile != null)
                        {
                            var rendererId = GetPreviewObjectKey(renderer);
                            var meshKey = $"{mesh.assetsFile.fileName}|{mesh.m_PathID}|{rendererId}";
                            if (!resolvedSlotsByMeshRendererKey.TryGetValue(meshKey, out var resolvedSlots))
                            {
                                resolvedSlots = TryLoadResolvedMeshMaterialsForPreview(mesh, rendererId);
                                resolvedSlotsByMeshRendererKey[meshKey] = resolvedSlots;
                            }

                            if (resolvedSlots.Count > 0)
                            {
                                ResolvedMeshSubMeshMaterial? chosen = null;
                                for (int s = 0; s < resolvedSlots.Count; s++)
                                {
                                    if (resolvedSlots[s].SubMeshIndex == slotIndex)
                                    {
                                        chosen = resolvedSlots[s];
                                        break;
                                    }
                                }
                                chosen ??= resolvedSlots[0];

                                if (!string.IsNullOrWhiteSpace(chosen.MainTextureAssetId)
                                    && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(chosen.MainTextureSlotName))
                                {
                                    var baseColor = new System.Numerics.Vector4(
                                        Math.Clamp(float.IsFinite(chosen.BaseColorR) ? chosen.BaseColorR : 1f, 0.05f, 1f),
                                        Math.Clamp(float.IsFinite(chosen.BaseColorG) ? chosen.BaseColorG : 1f, 0.05f, 1f),
                                        Math.Clamp(float.IsFinite(chosen.BaseColorB) ? chosen.BaseColorB : 1f, 0.05f, 1f),
                                        Math.Clamp(float.IsFinite(chosen.BaseColorA) ? chosen.BaseColorA : 1f, 0.20f, 1f));
                                    bool preserveAlpha = ShouldPreserveResolvedSlotTextureAlphaForPreview(chosen, mesh.m_Name);
                                    Scene3DSceneBuilder.TrySplitAssetUniqueId(chosen.MaterialAssetId, out var chosenMatSfName, out var chosenMatPathId);
                                    return new Scene3DResolvedSurface(
                                        BaseColor: baseColor,
                                        TextureAssetId: chosen.MainTextureAssetId,
                                        UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                                        PreserveAlpha: preserveAlpha,
                                        MaterialName: chosen.MaterialName,
                                        MaterialAssetId: chosen.MaterialAssetId ?? string.Empty,
                                        MaterialSourceFileName: chosenMatSfName,
                                        MaterialPathId: chosenMatPathId);
                                }

                                if (!string.IsNullOrWhiteSpace(chosen.MaterialAssetId))
                                {
                                    return ResolveSurfaceByMaterialAssetId(chosen.MaterialAssetId);
                                }
                            }
                        }

                        return null;
                    }

                    Mesh? ResolveColliderMesh(PPtr<Mesh> meshPtr)
                    {
                        if (meshPtr == null || meshPtr.IsNull) return null;
                        if (meshPtr.TryGet(out var direct)) return direct;
                        if (!assetsManager.LazyLoading) return null;
                        if (meshPtr.TryGetAssetsFile(out var sf))
                        {
                            var handle = assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(sf, meshPtr.m_PathID));
                            if (handle != null && handle.Type == ClassIDType.Mesh)
                            {
                                return ResolveSemanticRelationHandleForPreview(handle) as Mesh;
                            }
                        }
                        return null;
                    }

                    if (previewTargetNode != null)
                    {
                        var roots = CollectRootGameObjectsForPreview(previewTargetNode);

                        // When the hierarchy came from lightweight SQLite SceneHierarchyCache,
                        // hydrate the scene's SerializedFiles on demand so 3D assembly always finds real GameObjects!
                        if (roots.Count == 0 && descriptor != null)
                        {
                            ReportPreviewLoading(12, $"Hydrating scene objects for '{title}'...");
                            var materializedFiles = SceneHierarchyBuilderService.EnsureSceneFilesMaterializedFor3D(
                                assetsManager,
                                descriptor,
                                resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                                beforeLoadFile: RemovePendingFileFromProgressiveQueue,
                                cancellationToken: token);

                            if (!entireScene && previewTargetNode.CachedGameObjectPathId != 0)
                            {
                                var targetGo = SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
                                    assetsManager,
                                    previewTargetNode,
                                    resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                                    beforeLoadFile: RemovePendingFileFromProgressiveQueue,
                                    cancellationToken: token);
                                if (targetGo != null)
                                {
                                    roots.Add(targetGo);
                                }
                            }

                            if (roots.Count == 0)
                            {
                                foreach (var sf in materializedFiles)
                                {
                                    var sfRoots = SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true);
                                    roots.AddRange(sfRoots);
                                }
                                if (roots.Count == 0 && entireScene)
                                {
                                    if (materializedFiles.Count == 0)
                                        throw new InvalidDataException($"Could not load the scene file for '{title}'.");
                                    return Scene3DSceneBuilder.BuildFromSerializedFiles(materializedFiles, title);
                                }
                            }
                        }

                        if (roots.Count > 0)
                        {
                            var sceneFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
                            foreach (var r in roots)
                            {
                                if (r.assetsFile != null) sceneFiles.Add(r.assetsFile);
                            }

                            if (sceneFiles.Count > 0)
                            {
                                ReportPreviewLoading(18, $"Resolving external mesh & material dependencies for '{title}'...");
                                var closure = SceneGlbExportService.ResolveAndLoadSceneDependencies(
                                    assetsManager: assetsManager,
                                    seedFiles: sceneFiles.ToList(),
                                    sqliteCache: _sqliteCache,
                                    cacheFolderPath: cacheFolder,
                                    cacheSignature: cacheSignature,
                                    projectRoot: projectRoot,
                                    resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                                    beforeLoadFile: RemovePendingFileFromProgressiveQueue,
                                    maxDepth: 4,
                                    maxAdditionalFiles: 2048,
                                    cancellationToken: token);

                                if (assetsManager.LazyLoading)
                                {
                                    ReportPreviewLoading(32, $"Materializing meshes, materials & shaders across {closure.AllLoadedFiles.Count} file(s)...");
                                    var previewTypes = new HashSet<ClassIDType>
                                    {
                                        ClassIDType.Mesh,
                                        ClassIDType.SpriteRenderer,
                                        ClassIDType.Material,
                                        ClassIDType.Shader,
                                        ClassIDType.LODGroup,
                                        ClassIDType.Light,
                                        ClassIDType.RenderSettings,
                                        ClassIDType.LightmapSettings,
                                        ClassIDType.ReflectionProbe,
                                        ClassIDType.BoxCollider,
                                        ClassIDType.SphereCollider,
                                        ClassIDType.CapsuleCollider,
                                        ClassIDType.MeshCollider
                                    };
                                    for (int fi = 0; fi < closure.AllLoadedFiles.Count; fi++)
                                    {
                                        token.ThrowIfCancellationRequested();
                                        SceneHierarchyBuilderService.MaterializeSceneHierarchyObjectsFast(
                                            assetsManager,
                                            closure.AllLoadedFiles[fi],
                                            previewTypes,
                                            token);
                                    }
                                }
                            }

                            var built = Scene3DSceneBuilder.BuildFromRootGameObjects(
                                roots,
                                title,
                                meshResolver: r => ResolveSceneMeshForRenderer(r, resolverContext),
                                materialResolver: null,
                                colliderMeshResolver: ResolveColliderMesh,
                                cancellationToken: token,
                                progressCallback: (pct, _, msg) => ReportPreviewLoading(35 + (int)(pct * 0.60), msg),
                                surfaceResolver: ResolveScene3DPreviewSurface);

                            if (built.CanPreview(entireScene, reportedRenderers))
                            {
                                _ = Scene3DCullingAccelerator.GetOrCreate(built);
                                PrebuildColliderMeshesOffUiThread(built, token);
                            }
                            return built;
                        }
                    }

                    ReportPreviewLoading(40, $"Scanning {loadedFilesSnapshot.Count} loaded file(s)...");
                    var scannedBuilt = Scene3DSceneBuilder.BuildFromSerializedFiles(loadedFilesSnapshot, title);
                    if (scannedBuilt.CanPreview(entireScene, reportedRenderers))
                    {
                        _ = Scene3DCullingAccelerator.GetOrCreate(scannedBuilt);
                        PrebuildColliderMeshesOffUiThread(scannedBuilt, token);
                    }
                    return scannedBuilt;
                }, token);
            }

            if (IsWindowClosingOrClosed || token.IsCancellationRequested)
            {
                return;
            }

            if (!snapshot.CanPreview(entireScene, reportedRenderers))
            {
                _activeScene3DTabState = null;
                StopScene3DShaderView();
                ViewModel.Scene3DPreview.EndLoading();
                GLPreviewControl.IsVisible = false;
                PreviewLabel.IsVisible = true;
                string detail = entireScene && reportedRenderers > snapshot.UnassignedMeshRendererCount
                    ? $"Could not load renderable geometry for '{title}'. The scene reports {reportedRenderers:N0} renderer(s), {snapshot.UnassignedMeshRendererCount:N0} with no mesh assigned."
                    : $"No renderable meshes or colliders were found in '{title}'.";
                StatusStripUpdate(detail);
                if (!skipWorkspaceTabUpdate)
                {
                    await ViewModel.DialogService.ShowMessageAsync("Full-Scene 3D Preview", detail);
                }
                return;
            }

            // Persist newly built full-scene 3D layout to SQLite in background so future previews open in milliseconds!
            if (!loadedFromScene3DCache && canUseFullScene3DCache && !string.IsNullOrWhiteSpace(cacheSignature))
            {
                var snapshotToCache = snapshot;
                var signatureToCache = cacheSignature!;
                _ = Task.Run(() =>
                {
                    _sqliteCache.SaveCachedScene3DLayout(cacheFolder!, signatureToCache, sceneCacheKey!, snapshotToCache);
                });
            }

            Volatile.Write(ref previewFinishedLoading, true);
            ResetScene3DSessionEdits(stopShaderView: false);
            BeginScene3DShaderViewSceneTransition();
            try
            {
                ViewModel.Scene3DPreview.LoadSnapshot(snapshot, projectRoot, raiseFiltersChanged: false);
                if (restoreSceneState != null)
                {
                    if (ViewModel.Scene3DPreview.IsWalkModeEnabled && !restoreSceneState.IsWalkModeEnabled)
                    {
                        ViewModel.Scene3DPreview.IsWalkModeEnabled = false;
                    }
                    ViewModel.ApplyScene3DViewSettingsFromState(restoreSceneState, includeWalkMode: false);
                }
                useStreamingGpuUpload |= ViewModel.Scene3DPreview.IsShaderViewEnabled;
                if (useStreamingGpuUpload)
                {
                    GLPreviewControl.LoadFullScene3DStreaming(snapshot, ViewModel.Scene3DPreview);
                }
                else
                {
                    GLPreviewControl.LoadFullScene3D(snapshot, ViewModel.Scene3DPreview);
                }

                if (restoreSceneState != null)
                {
                    ApplyRestoredScene3DCameraPoseAndWalkMode(restoreSceneState);
                }
            }
            finally
            {
                EndScene3DShaderViewSceneTransition();
            }
            GLPreviewControl.Focus();

            SyncActiveScene3DTabStateAfterLoad(activeSceneState, title, persist: !skipWorkspaceTabUpdate);

            var cacheSuffix = loadedFromScene3DCache ? " [cached layout]" : string.Empty;
            var streamPart = ViewModel.Scene3DPreview.IsShaderViewEnabled
                ? $", {snapshot.UniqueMeshCount:N0} unique mesh(es)"
                : useStreamingGpuUpload
                ? $", streaming {snapshot.UniqueMeshCount:N0} mesh(es)"
                : $" ({snapshot.UniqueMeshCount:N0} unique GPU mesh(es)";
            var texPart = snapshot.UniqueTextureCount > 0
                ? $", {snapshot.UniqueTextureCount:N0} texture(s)..."
                : (useStreamingGpuUpload ? "..." : ")");
            StatusStripUpdate(snapshot.Items.Count == 0 && snapshot.UnassignedMeshRendererCount > 0
                ? $"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.UnassignedMeshRendererCount:N0} renderer(s) with no mesh assigned, {snapshot.Environment?.Cameras.Length ?? 0:N0} camera(s)."
                : $"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s){streamPart}{texPart} {snapshot.ColliderItemCount:N0} collider(s), {snapshot.Layers.Count} layer(s). WASD/QE + drag (F/R reset).");

            // Stream GPU meshes and/or textures asynchronously 1 bundle at a time via ephemeral UnityFsBlockStream
            // (zero whole-bundle retention in assetsManager, bounded staging RAM, scene already interactive!).
            if ((useStreamingGpuUpload && snapshot.UniqueMeshCount > 0) || snapshot.UniqueTextureCount > 0)
            {
                _ = StreamScene3DPreviewAssetsAsync(snapshot, title, cacheSuffix, streamMeshes: useStreamingGpuUpload, token, cts);
                // Transfer CTS ownership to the streaming task so closing/cancelling aborts mesh & texture streaming too.
                cts = null!;
            }
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref previewFinishedLoading, true);
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsWindowClosingOrClosed && cts != null && ReferenceEquals(Volatile.Read(ref _scene3DPreviewCts), cts))
                {
                    ViewModel.Scene3DPreview.EndLoading();
                    ResumeScene3DShaderViewAfterAbortedTransition();
                    StatusStripUpdate($"3D Scene Preview cancelled for '{title}'.");
                }
            });
        }
        catch (Exception ex)
        {
            Volatile.Write(ref previewFinishedLoading, true);
            Logger.Error("Error opening full-scene 3D preview", ex);
            ViewModel.Scene3DPreview.EndLoading();
            ResumeScene3DShaderViewAfterAbortedTransition();
            StatusStripUpdate($"Full-Scene 3D Preview failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Full-Scene 3D Preview Failed", ex.Message);
        }
        finally
        {
            if (cts != null && ReferenceEquals(Interlocked.CompareExchange(ref _scene3DPreviewCts, null, cts), cts))
            {
                cts.Dispose();
            }
        }
    }

    private static void PrebuildColliderMeshesOffUiThread(Scene3DPreviewSnapshot snapshot, CancellationToken token)
    {
        var uniqueMeshes = snapshot.UniqueMeshes;
        for (int i = 0; i < uniqueMeshes.Count; i++)
        {
            if ((i & 63) == 0)
            {
                token.ThrowIfCancellationRequested();
            }

            var um = uniqueMeshes[i];
            if (um.PreparedGeometry is { IsValid: true } || um.ColliderGeometry == null)
            {
                continue;
            }

            var colPayload = Scene3DMeshGeometryBuilder.BuildFromCollider(um.ColliderGeometry);
            if (colPayload.IsValid)
            {
                um.PreparedGeometry = colPayload;
            }
        }
    }

    private async Task StreamScene3DPreviewAssetsAsync(
        Scene3DPreviewSnapshot snapshot,
        string title,
        string cacheSuffix,
        bool streamMeshes,
        CancellationToken token,
        CancellationTokenSource ownedCts)
    {
        Interlocked.Increment(ref _scene3DActiveStreamCount);
        try
        {
            int totalMeshes = snapshot.UniqueMeshCount;
            int totalTextures = snapshot.UniqueTextures.Count;
            int loadedTexCount = 0;
            var deferred = GLPreviewControl.DeferScene3DInspectionAssets(snapshot, streamMeshes);

            await Task.Run(() =>
            {
                // Stage 1: Stream unique GPU meshes 1 bundle at a time using UnityFsBlockStream (zero bundle retention!)
                if (streamMeshes && totalMeshes > 0 && !deferred.Meshes)
                {
                    Interlocked.Increment(ref _scene3DActiveMeshStreamCount);
                    try
                    {
                        Scene3DStreamingSceneAssembler.StreamUniqueMeshesToGpu(
                            mainAssetsManager: assetsManager,
                            snapshot: snapshot,
                            resolveDiskPathByFileName: ResolveSceneDependencyDiskPath,
                            onMeshBatch: batch => GLPreviewControl.ApplyScene3DMeshBatch(snapshot, batch),
                            getPendingUploadBytes: GLPreviewControl.GetPendingScene3DMeshUploadBytes,
                            onProgress: (done, total) =>
                            {
                                Dispatcher.UIThread.Post(() =>
                                {
                                    if (!IsWindowClosingOrClosed && !token.IsCancellationRequested && ViewModel.Scene3DPreview.IsSceneModeActive)
                                    {
                                        StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s), meshes {done:N0}/{total:N0}...");
                                    }
                                }, DispatcherPriority.Background);
                            },
                            cancellationToken: token);

                    }
                    finally
                    {
                        Interlocked.Decrement(ref _scene3DActiveMeshStreamCount);
                        OnScene3DMeshStreamingCompleted(snapshot);
                    }
                }

                // Stage 2: Stream unique textures (shared zero-retention streamer for Scene 3D & Asset List Mesh/ModelGroup)
                if (totalTextures == 0 || deferred.Textures)
                {
                    return;
                }

                loadedTexCount = StreamSnapshotTexturesToGpu(
                    snapshot,
                    shouldCancel: () => token.IsCancellationRequested,
                    cancellationToken: token,
                    onProgress: (done, total) =>
                    {
                        loadedTexCount = done;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!IsWindowClosingOrClosed && !token.IsCancellationRequested && ViewModel.Scene3DPreview.IsSceneModeActive)
                            {
                                StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s), {snapshot.UniqueMeshCount:N0} mesh(es), textures {done:N0}/{total:N0}...");
                            }
                        }, DispatcherPriority.Background);
                    });
            }, token);

            if (!IsWindowClosingOrClosed && !token.IsCancellationRequested && ViewModel.Scene3DPreview.IsSceneModeActive)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsWindowClosingOrClosed && !token.IsCancellationRequested && ViewModel.Scene3DPreview.IsSceneModeActive)
                    {
                        string textures = deferred.Textures ? "" : $", {loadedTexCount:N0}/{totalTextures:N0} texture(s)";
                        StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s) ({snapshot.UniqueMeshCount:N0} unique mesh(es){textures}), {snapshot.ColliderItemCount:N0} collider(s), {snapshot.Layers.Count} layer(s). WASD/QE + drag (F/R reset).");
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning($"Scene 3D preview streaming error for '{title}': {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _scene3DActiveStreamCount);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _scene3DPreviewCts, null, ownedCts), ownedCts))
            {
                ownedCts.Dispose();
            }
        }
    }

    private void OnScene3DGlFallbackSyncRequested(Scene3DPreviewSnapshot snapshot, bool needMeshes, bool needTextures)
    {
        if (snapshot == null || (!needMeshes && !needTextures) || IsWindowClosingOrClosed || GLPreviewControl == null)
        {
            return;
        }

        if (needMeshes)
        {
            var meshCts = new CancellationTokenSource();
            var prev = Interlocked.Exchange(ref _scene3DGlMeshFallbackSyncCts, meshCts);
            if (prev != null)
            {
                try { prev.Cancel(); } catch (ObjectDisposedException) { }
                prev.Dispose();
            }

            var meshToken = meshCts.Token;
            _ = Task.Run(() =>
            {
                bool completed = false;
                try
                {
                    if (snapshot.UniqueMeshCount > 0)
                    {
                        Scene3DStreamingSceneAssembler.StreamUniqueMeshesToGpu(
                            mainAssetsManager: assetsManager,
                            snapshot: snapshot,
                            resolveDiskPathByFileName: ResolveSceneDependencyDiskPath,
                            onMeshBatch: batch => GLPreviewControl.ApplyScene3DMeshBatch(snapshot, batch, forceGlUpload: true),
                            getPendingUploadBytes: GLPreviewControl.GetPendingScene3DMeshUploadBytes,
                            cancellationToken: meshToken);
                    }
                    completed = !meshToken.IsCancellationRequested;
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Scene 3D OpenGL fallback mesh sync error: {ex.Message}");
                }
                finally
                {
                    GLPreviewControl?.NotifyDeferredGlFallbackSyncCompleted(snapshot, syncedMeshes: true, syncedTextures: false, completedSuccessfully: completed);
                    if (ReferenceEquals(Interlocked.CompareExchange(ref _scene3DGlMeshFallbackSyncCts, null, meshCts), meshCts))
                    {
                        meshCts.Dispose();
                    }
                }
            }, meshToken);
        }

        if (needTextures)
        {
            var texCts = new CancellationTokenSource();
            var prev = Interlocked.Exchange(ref _scene3DGlTextureFallbackSyncCts, texCts);
            if (prev != null)
            {
                try { prev.Cancel(); } catch (ObjectDisposedException) { }
                prev.Dispose();
            }

            var texToken = texCts.Token;
            _ = Task.Run(() =>
            {
                bool completed = false;
                try
                {
                    if (snapshot.UniqueTextureCount > 0)
                    {
                        StreamSnapshotTexturesToGpu(
                            snapshot,
                            shouldCancel: () => texToken.IsCancellationRequested,
                            forceGlUpload: true, cancellationToken: texToken);
                    }
                    completed = !texToken.IsCancellationRequested;
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Scene 3D OpenGL fallback texture sync error: {ex.Message}");
                }
                finally
                {
                    GLPreviewControl?.NotifyDeferredGlFallbackSyncCompleted(snapshot, syncedMeshes: false, syncedTextures: true, completedSuccessfully: completed);
                    if (ReferenceEquals(Interlocked.CompareExchange(ref _scene3DGlTextureFallbackSyncCts, null, texCts), texCts))
                    {
                        texCts.Dispose();
                    }
                }
            }, texToken);
        }
    }

    /// <summary>
    /// Shared zero-retention texture streamer for BOTH Full-Scene 3D and Asset List single-asset
    /// (Mesh / ModelGroup) PBR previews. Streams Base, Normal, Mask, and Emission textures via
    /// SQLite cache -> direct in-memory Texture2D -> ephemeral single-bundle decoding.
    /// </summary>
    internal int StreamSnapshotTexturesToGpu(
        Scene3DPreviewSnapshot snapshot,
        Func<bool> shouldCancel,
        Action<int, int>? onProgress = null,
        bool forceGlUpload = false,
        Func<int, bool>? textureIndexFilter = null,
        Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>>? onTextureBatch = null,
        CancellationToken cancellationToken = default)
    {
        if (snapshot == null || snapshot.UniqueTextures.Count == 0 || GLPreviewControl == null)
        {
            return 0;
        }

        int totalTextures = snapshot.UniqueTextures.Count;
        int loadedTexCount = 0;
        var baseMapTextureIndices = new HashSet<int>();
        var maskTextureIndices = new HashSet<int>();
        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var renderItem = snapshot.Items[i];
            if (renderItem == null) continue;
            if (renderItem.TextureIndex >= 0) baseMapTextureIndices.Add(renderItem.TextureIndex);
            if (renderItem.MaskTextureIndex >= 0) maskTextureIndices.Add(renderItem.MaskTextureIndex);
            if (renderItem.HdrpLit is { } lit)
                foreach (var map in lit.Maps)
                    (map.Srgb ? baseMapTextureIndices : maskTextureIndices).Add(map.TextureIndex);
        }

        // Prioritize BaseMap textures before Normal/Mask/Emission maps so visible surfaces receive diffuse maps first.
        var prioritizedTextures = new List<Scene3DTextureRef>(totalTextures);
        for (int i = 0; i < totalTextures; i++)
        {
            var texRef = snapshot.UniqueTextures[i];
            if (textureIndexFilter != null && !textureIndexFilter(texRef.TextureIndex))
            {
                continue;
            }
            if (baseMapTextureIndices.Contains(texRef.TextureIndex))
            {
                prioritizedTextures.Add(texRef);
            }
        }
        for (int i = 0; i < totalTextures; i++)
        {
            var texRef = snapshot.UniqueTextures[i];
            if (textureIndexFilter != null && !textureIndexFilter(texRef.TextureIndex))
            {
                continue;
            }
            if (!baseMapTextureIndices.Contains(texRef.TextureIndex))
            {
                prioritizedTextures.Add(texRef);
            }
        }

        var pendingBatch = new List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>(24);
        var coldMissesByDiskPath = new Dictionary<string, List<(int TexIndex, string SfName, long PathId, bool PreserveAlpha, bool IsNormalMap, bool IsBaseMap, bool IsMaskMap)>>(StringComparer.OrdinalIgnoreCase);
        var coldMissDiskOrder = new List<string>(32);
        var coldMissesNoDisk = new List<(int TexIndex, string SfName, long PathId, bool PreserveAlpha, bool IsNormalMap, bool IsBaseMap, bool IsMaskMap)>();

        void WaitForTextureBackpressure()
        {
            int waits = 0;
            while (!shouldCancel()
                && GLPreviewControl.GetPendingScene3DTextureUploadCount() >= 24
                && waits++ < 250)
            {
                Thread.Sleep(10);
            }
        }

        void FlushBatch(bool force)
        {
            if (pendingBatch.Count == 0 || (!force && pendingBatch.Count < 16))
            {
                return;
            }

            WaitForTextureBackpressure();
            if (shouldCancel()) return;

            var batchCopy = pendingBatch.ToArray();
            pendingBatch.Clear();
            if (onTextureBatch != null)
                onTextureBatch(batchCopy);
            else
                GLPreviewControl.ApplyScene3DTextureBatch(snapshot, batchCopy, forceGlUpload);
            onProgress?.Invoke(loadedTexCount, totalTextures);
        }

        // Pass 1: warm SQLite thumbnail cache hits & direct already-loaded Texture2D objects
        for (int i = 0; i < prioritizedTextures.Count; i++)
        {
            if (shouldCancel()) return loadedTexCount;
            var texRef = prioritizedTextures[i];
            if (texRef.TerrainMeshIndex >= 0)
            {
                using var terrainAssets = new Scene3DShaderAssetSession(assetsManager, ResolveSceneDependencyDiskPath);
                var paint = terrainAssets.ReadTerrainAlbedo(snapshot.UniqueMeshes[texRef.TerrainMeshIndex],
                    TerrainMeshConverter.DefaultMaxBakedTextureSize, cancellationToken);
                ConvertBgraToPreviewRgbaInPlace(paint.Bgra, false);
                pendingBatch.Add((texRef.TextureIndex, paint.Bgra, paint.Width, paint.Height, false));
                loadedTexCount++;
                FlushBatch(force: false);
                continue;
            }
            if (string.IsNullOrWhiteSpace(texRef.AssetUniqueId)) continue;
            bool isBaseMap = baseMapTextureIndices.Contains(texRef.TextureIndex);
            bool isMaskMap = maskTextureIndices.Contains(texRef.TextureIndex);
            bool preserveRawAlpha = texRef.PreserveAlpha || isBaseMap || isMaskMap;

            if (assetsManager.LazyLoading)
            {
                try
                {
                    using var cachedThumb = TryLoadCachedTexturePreviewThumbnailByAssetId(
                        texRef.AssetUniqueId,
                        MaxCachedPreviewTextureDimension,
                        texRef.IsNormalMap);
                    var rgba = ConvertScene3DPreviewImageToRgbaBytes(
                        cachedThumb,
                        out var tw,
                        out var th,
                        texRef.PreserveAlpha,
                        preserveRawAlpha: preserveRawAlpha);
                    if (rgba != null)
                    {
                        pendingBatch.Add((texRef.TextureIndex, rgba, tw, th, texRef.PreserveAlpha));
                        loadedTexCount++;
                        FlushBatch(force: false);
                        continue;
                    }
                }
                catch
                {
                }
            }

            if (snapshot.DirectTexturesByIndex != null
                && snapshot.DirectTexturesByIndex.TryGetValue(texRef.TextureIndex, out var directTex)
                && directTex != null)
            {
                try
                {
                    using var previewImg = LoadTexturePreviewThumbnail(
                        directTex,
                        MaxCachedPreviewTextureDimension,
                        texRef.IsNormalMap);
                    var rgba = ConvertScene3DPreviewImageToRgbaBytes(
                        previewImg,
                        out var tw,
                        out var th,
                        texRef.PreserveAlpha,
                        preserveRawAlpha: preserveRawAlpha);
                    if (rgba != null)
                    {
                        pendingBatch.Add((texRef.TextureIndex, rgba, tw, th, texRef.PreserveAlpha));
                        loadedTexCount++;
                        FlushBatch(force: false);
                        continue;
                    }
                }
                catch
                {
                }
            }

            string? sfName = null;
            long pathId = 0;
            string? diskPath = null;

            var handle = assetsManager.ProjectIndex.GetHandle(texRef.AssetUniqueId);
            if (handle != null)
            {
                sfName = handle.SerializedFileName;
                pathId = handle.PathID;
                diskPath = ResolveLazyHandleSourcePath(handle)
                    ?? (!string.IsNullOrWhiteSpace(sfName) ? ResolveSceneDependencyDiskPath(sfName) : null);
            }
            else if (TryParseSceneAssetUniqueId(texRef.AssetUniqueId, out var parsedSf, out var parsedPid))
            {
                sfName = parsedSf;
                pathId = parsedPid;
                diskPath = ResolveSceneDependencyDiskPath(parsedSf);
            }

            if (!string.IsNullOrWhiteSpace(sfName) && pathId != 0)
            {
                if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                {
                    if (!coldMissesByDiskPath.TryGetValue(diskPath, out var list))
                    {
                        list = new List<(int, string, long, bool, bool, bool, bool)>(4);
                        coldMissesByDiskPath[diskPath] = list;
                        coldMissDiskOrder.Add(diskPath);
                    }
                    list.Add((texRef.TextureIndex, sfName, pathId, texRef.PreserveAlpha, texRef.IsNormalMap, isBaseMap, isMaskMap));
                }
                else
                {
                    coldMissesNoDisk.Add((texRef.TextureIndex, sfName, pathId, texRef.PreserveAlpha, texRef.IsNormalMap, isBaseMap, isMaskMap));
                }
            }
        }

        FlushBatch(force: true);

        // Pass 2: stream cold textures 1 physical bundle at a time using ephemeral reader (zero retention!)
        for (int g = 0; g < coldMissDiskOrder.Count; g++)
        {
            if (shouldCancel()) return loadedTexCount;
            string diskPath = coldMissDiskOrder[g];
            var items = coldMissesByDiskPath[diskPath];
            using var scope = Scene3DEphemeralBundleReader.Open(
                diskPath,
                projectRoot: assetsManager.ProjectRoot,
                specifyUnityVersion: assetsManager.SpecifyUnityVersion,
                externalTypeTreeStore: assetsManager.TypeTreeStore,
                serializedFilesOnly: false,
                lazyBlockDecompression: true);
            if (scope == null)
            {
                continue;
            }

            for (int i = 0; i < items.Count; i++)
            {
                if (shouldCancel()) return loadedTexCount;
                var item = items[i];
                try
                {
                    var tex = scope.MaterializeObject<Texture2D>(item.SfName, item.PathId, cacheInSerializedFile: false);
                    if (tex != null)
                    {
                        using var previewImg = LoadTexturePreviewThumbnail(
                            tex,
                            MaxCachedPreviewTextureDimension,
                            item.IsNormalMap);
                        var rgba = ConvertScene3DPreviewImageToRgbaBytes(
                            previewImg,
                            out var tw,
                            out var th,
                            item.PreserveAlpha,
                            preserveRawAlpha: item.PreserveAlpha || item.IsBaseMap || item.IsMaskMap);
                        if (rgba != null)
                        {
                            pendingBatch.Add((item.TexIndex, rgba, tw, th, item.PreserveAlpha));
                            loadedTexCount++;
                            FlushBatch(force: false);
                        }
                    }
                }
                catch
                {
                }
            }
        }

        // Pass 3: fallback for non-disk in-memory files
        for (int i = 0; i < coldMissesNoDisk.Count; i++)
        {
            if (shouldCancel()) return loadedTexCount;
            var item = coldMissesNoDisk[i];
            try
            {
                if (assetsManager.TryFindSerializedFile(item.SfName, null, out var sf) && sf != null)
                {
                    Texture2D? tex = null;
                    if (sf.TryGetObject(item.PathId, out var existing) && existing is Texture2D existingTex)
                    {
                        tex = existingTex;
                    }
                    else if (sf.reader != null && sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(item.PathId, out var info))
                    {
                        using var localReader = sf.reader.Clone();
                        tex = AssetsManager.CreateObjectFromReader(new ObjectReader(localReader, sf, info)) as Texture2D;
                    }

                    if (tex != null)
                    {
                        using var previewImg = LoadTexturePreviewThumbnail(
                            tex,
                            MaxCachedPreviewTextureDimension,
                            item.IsNormalMap);
                        var rgba = ConvertScene3DPreviewImageToRgbaBytes(
                            previewImg,
                            out var tw,
                            out var th,
                            item.PreserveAlpha,
                            preserveRawAlpha: item.PreserveAlpha || item.IsBaseMap || item.IsMaskMap);
                        if (rgba != null)
                        {
                            pendingBatch.Add((item.TexIndex, rgba, tw, th, item.PreserveAlpha));
                            loadedTexCount++;
                            FlushBatch(force: false);
                        }
                    }
                }
            }
            catch
            {
            }
        }

        FlushBatch(force: true);
        if (assetsManager.LazyLoading)
        {
            snapshot.ReleaseRetainedUnityAssets();
        }

        return loadedTexCount;
    }

    /// <summary>
    /// Shared unified PBR surface builder for single-asset Mesh / ModelGroup previews in the Asset List,
    /// reusing the exact same MaterialPbrApproximationResolver + Material Variant + Normal/Mask/Emission
    /// resolution pipeline as Full-Scene 3D.
    /// </summary>
    internal Scene3DResolvedSurface ResolveUnifiedPbrSurfaceForMaterial(
        Material rootMat,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null)
    {
        var displayMat = ResolveMaterialForPreview(rootMat) ?? rootMat;
        var pbr = MaterialPbrApproximationResolver.Resolve(displayMat);

        var baseTexId = string.Empty;
        Texture2D? directBaseTex = null;
        var normalTexId = string.Empty;
        Texture2D? directNormalTex = null;
        var maskTexId = string.Empty;
        Texture2D? directMaskTex = null;
        int maskPackingKind = 0;
        var emissionTexId = string.Empty;
        Texture2D? directEmissionTex = null;

        void TryResolveSlotTexture(
            string? slotName,
            ref string texId,
            ref Texture2D? directTex)
        {
            if (string.IsNullOrWhiteSpace(slotName) || (!string.IsNullOrEmpty(texId) || directTex != null))
            {
                return;
            }

            var envs = displayMat.m_SavedProperties?.m_TexEnvs;
            if (envs == null) return;
            for (int i = 0; i < envs.Length; i++)
            {
                if (!string.Equals(envs[i].Key, slotName, StringComparison.OrdinalIgnoreCase)) continue;
                var pptr = envs[i].Value?.m_Texture;
                if (pptr == null || pptr.IsNull) continue;

                var handle = FindTextureHandleForPPtr(displayMat, pptr);
                if (handle != null && !string.IsNullOrWhiteSpace(handle.UniqueID))
                {
                    texId = handle.UniqueID;
                    return;
                }

                var fallback = ResolveTexturePPtrForPreview(displayMat, pptr);
                if (fallback != null)
                {
                    directTex = fallback;
                    texId = GetPreviewObjectKey(fallback);
                    return;
                }
            }
        }

        TryResolveSlotTexture(pbr.BaseColorSlot?.PropertyName, ref baseTexId, ref directBaseTex);
        if (string.IsNullOrEmpty(baseTexId) && directBaseTex == null)
        {
            foreach (var pref in MaterialPreviewBuilder.PreferredTextureSlots)
            {
                TryResolveSlotTexture(pref, ref baseTexId, ref directBaseTex);
                if (!string.IsNullOrEmpty(baseTexId) || directBaseTex != null) break;
            }
        }
        if (string.IsNullOrEmpty(baseTexId) && directBaseTex == null)
        {
            var foundTex = FindTextureForMaterial(displayMat);
            if (foundTex != null)
            {
                directBaseTex = foundTex;
                baseTexId = GetPreviewObjectKey(foundTex);
            }
        }

        TryResolveSlotTexture(pbr.NormalSlot?.PropertyName, ref normalTexId, ref directNormalTex);
        if (string.IsNullOrEmpty(normalTexId) && directNormalTex == null)
        {
            foreach (var slot in Scene3DSceneBuilder.NormalTextureSlotOrder)
            {
                TryResolveSlotTexture(slot, ref normalTexId, ref directNormalTex);
                if (!string.IsNullOrEmpty(normalTexId) || directNormalTex != null) break;
            }
        }

        if (!string.IsNullOrWhiteSpace(pbr.MetallicRoughnessOrMaskSlot?.PropertyName))
        {
            TryResolveSlotTexture(pbr.MetallicRoughnessOrMaskSlot!.PropertyName, ref maskTexId, ref directMaskTex);
            if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null)
            {
                maskPackingKind = Scene3DSceneBuilder.MapMaskPackingKind(pbr.MaskPacking, pbr.MetallicRoughnessOrMaskSlot!.PropertyName);
            }
        }
        if (string.IsNullOrEmpty(maskTexId) && directMaskTex == null)
        {
            foreach (var slot in Scene3DSceneBuilder.HdrpMaskTextureSlotOrder)
            {
                TryResolveSlotTexture(slot, ref maskTexId, ref directMaskTex);
                if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null) { maskPackingKind = 2; break; }
            }
        }
        if (string.IsNullOrEmpty(maskTexId) && directMaskTex == null)
        {
            foreach (var slot in Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder)
            {
                TryResolveSlotTexture(slot, ref maskTexId, ref directMaskTex);
                if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null) { maskPackingKind = 3; break; }
            }
        }
        if (string.IsNullOrEmpty(maskTexId) && directMaskTex == null)
        {
            foreach (var slot in Scene3DSceneBuilder.UnityMetallicGlossSlotOrder)
            {
                TryResolveSlotTexture(slot, ref maskTexId, ref directMaskTex);
                if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null) { maskPackingKind = 1; break; }
            }
        }
        if (string.IsNullOrEmpty(maskTexId) && directMaskTex == null)
        {
            TryResolveSlotTexture(pbr.OcclusionSlot?.PropertyName, ref maskTexId, ref directMaskTex);
            if (string.IsNullOrEmpty(maskTexId) && directMaskTex == null)
            {
                foreach (var slot in Scene3DSceneBuilder.OcclusionTextureSlotOrder)
                {
                    TryResolveSlotTexture(slot, ref maskTexId, ref directMaskTex);
                    if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null) break;
                }
            }
            if (!string.IsNullOrEmpty(maskTexId) || directMaskTex != null) maskPackingKind = 4;
        }

        TryResolveSlotTexture(pbr.EmissionSlot?.PropertyName, ref emissionTexId, ref directEmissionTex);
        if (string.IsNullOrEmpty(emissionTexId) && directEmissionTex == null)
        {
            foreach (var slot in Scene3DSceneBuilder.EmissionTextureSlotOrder)
            {
                TryResolveSlotTexture(slot, ref emissionTexId, ref directEmissionTex);
                if (!string.IsNullOrEmpty(emissionTexId) || directEmissionTex != null) break;
            }
        }

        string matSfName = rootMat.assetsFile?.fileName ?? string.Empty;
        string matAssetId = rootMat.assetsFile != null
            ? AssetHandle.BuildUniqueID(rootMat.assetsFile, rootMat.m_PathID)
            : string.Empty;
        bool preserveAlpha = IsDecalMeshOrObjectName(meshOrObjectNameHint)
            || ShouldPreserveMaterialTextureAlpha(displayMat);

        var surface = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
            pbr: pbr,
            materialName: rootMat.m_Name ?? string.Empty,
            materialSourceFileName: matSfName,
            materialPathId: rootMat.m_PathID,
            materialAssetId: matAssetId,
            baseTexAssetId: baseTexId,
            normalTexAssetId: normalTexId,
            maskTexAssetId: maskTexId,
            maskPackingKind: maskPackingKind,
            emissionTexAssetId: emissionTexId,
            preserveAlpha: preserveAlpha);

        return surface with
        {
            DirectTexture = directBaseTex,
            DirectNormalTexture = directNormalTex,
            DirectMaskTexture = directMaskTex,
            HdrpLit = pbr.HdrpLit?.ResolveMaps(map =>
            {
                string textureId = string.Empty;
                Texture2D? texture = null;
                TryResolveSlotTexture(map.Property, ref textureId, ref texture);
                return map with { AssetId = textureId, Texture = texture };
            }),
            DirectEmissionTexture = directEmissionTex
        };
    }

    internal Scene3DResolvedSurface BuildUnifiedPbrSurfaceFromResolvedSlot(
        ResolvedMeshSubMeshMaterial slot,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint = null)
    {
        // Prefer full Material PBR resolution when available (ephemeral/cached handle) so Normal/Mask/Emission/Smoothness are 100%!
        if (!string.IsNullOrWhiteSpace(slot.MaterialAssetId))
        {
            var matHandle = ResolveMaterialHandleByAssetIdForPreview(slot.MaterialAssetId);
            if (matHandle?.RealObject is Material loadedInMem)
            {
                return ResolveUnifiedPbrSurfaceForMaterial(loadedInMem, cacheFolder, cacheSignature, meshOrObjectNameHint);
            }

            if (matHandle != null && ResolveSemanticRelationHandleForPreview(matHandle) is Material loadedMat)
            {
                return ResolveUnifiedPbrSurfaceForMaterial(loadedMat, cacheFolder, cacheSignature, meshOrObjectNameHint);
            }
        }

        // Fast zero-bundle-I/O fallback from SQLite MaterialCache + MaterialTextures
        Scene3DSceneBuilder.TrySplitAssetUniqueId(slot.MaterialAssetId, out var matSfName, out var matPathId);
        string normalTexId = string.Empty;
        string maskTexId = string.Empty;
        int maskPackingKind = 0;
        string emissionTexId = string.Empty;
        string shaderName = string.Empty;
        var uvScaleOffset = new System.Numerics.Vector4(1f, 1f, 0f, 0f);

        if (!string.IsNullOrWhiteSpace(slot.MaterialAssetId)
            && !string.IsNullOrWhiteSpace(cacheFolder)
            && !string.IsNullOrWhiteSpace(cacheSignature))
        {
            var cachedMat = _sqliteCache.LoadMaterialCacheEntry(cacheFolder, cacheSignature, slot.MaterialAssetId);
            if (cachedMat != null)
            {
                shaderName = cachedMat.ShaderName ?? string.Empty;
            }

            var texSlots = _sqliteCache.LoadMaterialTextureSlots(cacheFolder, cacheSignature, slot.MaterialAssetId);
            for (int i = 0; i < texSlots.Count; i++)
            {
                var ts = texSlots[i];
                if (string.IsNullOrWhiteSpace(ts.SlotName) || string.IsNullOrWhiteSpace(ts.TextureAssetId)) continue;
                if (string.Equals(ts.SlotName, slot.MainTextureSlotName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ts.TextureAssetId, slot.MainTextureAssetId, StringComparison.Ordinal))
                {
                    float sx = float.IsFinite(ts.ScaleX) && MathF.Abs(ts.ScaleX) > 1e-5f ? ts.ScaleX : 1f;
                    float sy = float.IsFinite(ts.ScaleY) && MathF.Abs(ts.ScaleY) > 1e-5f ? ts.ScaleY : 1f;
                    float ox = float.IsFinite(ts.OffsetX) ? ts.OffsetX : 0f;
                    float oy = float.IsFinite(ts.OffsetY) ? ts.OffsetY : 0f;
                    uvScaleOffset = new System.Numerics.Vector4(sx, sy, ox, oy);
                }
                else if (string.IsNullOrEmpty(normalTexId) && Scene3DSceneBuilder.NormalTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    normalTexId = ts.TextureAssetId;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.HdrpMaskTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = ts.TextureAssetId;
                    maskPackingKind = 2;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = ts.TextureAssetId;
                    maskPackingKind = 3;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.UnityMetallicGlossSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = ts.TextureAssetId;
                    maskPackingKind = 1;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.OcclusionTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = ts.TextureAssetId;
                    maskPackingKind = 4;
                }
                else if (string.IsNullOrEmpty(emissionTexId) && Scene3DSceneBuilder.EmissionTextureSlotOrder.Contains(ts.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    emissionTexId = ts.TextureAssetId;
                }
            }
        }

        string baseTexId = !string.IsNullOrWhiteSpace(slot.MainTextureAssetId)
            && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(slot.MainTextureSlotName)
            ? slot.MainTextureAssetId
            : string.Empty;
        string matName = !string.IsNullOrWhiteSpace(slot.MaterialName)
            ? slot.MaterialName
            : (!string.IsNullOrWhiteSpace(slot.MaterialAssetId) ? GetPreviewHandleName(slot.MaterialAssetId, "Material") : string.Empty);

        var inferredAlpha = Scene3DSceneBuilder.InferSceneAlphaMode(new MaterialPbrSurface(), matName, shaderName);
        bool preserveAlpha = ShouldPreserveResolvedSlotTextureAlphaForPreview(slot, meshOrObjectNameHint)
            || inferredAlpha != MaterialPbrAlphaMode.Opaque;
        var effectiveAlpha = preserveAlpha && inferredAlpha == MaterialPbrAlphaMode.Opaque
            ? MaterialPbrAlphaMode.Mask
            : inferredAlpha;
        bool isUnlit = !string.IsNullOrWhiteSpace(shaderName)
            && shaderName.Contains("unlit", StringComparison.OrdinalIgnoreCase);
        bool isToon = !isUnlit && Scene3DSceneBuilder.InferIsToon(null, matName, shaderName);
        bool isDoubleSided = Scene3DSceneBuilder.InferIsDoubleSided(null, effectiveAlpha, matName, shaderName);
        var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
            isUnlit,
            isToon,
            hasDiffuseTexture: !string.IsNullOrEmpty(baseTexId),
            hasSecondaryPbrMaps: !string.IsNullOrEmpty(normalTexId) || !string.IsNullOrEmpty(maskTexId) || !string.IsNullOrEmpty(emissionTexId),
            hasMaterialOrShaderIdentity: !string.IsNullOrWhiteSpace(shaderName) || !string.IsNullOrWhiteSpace(matName));

        var baseColor = new System.Numerics.Vector4(
            ClampPreviewColor(slot.BaseColorR),
            ClampPreviewColor(slot.BaseColorG),
            ClampPreviewColor(slot.BaseColorB),
            ClampPreviewColor(slot.BaseColorA));

        return new Scene3DResolvedSurface(
            BaseColor: baseColor,
            TextureAssetId: baseTexId,
            UvScaleOffset: uvScaleOffset,
            PreserveAlpha: preserveAlpha,
            MaterialName: matName,
            AlphaMode: (int)effectiveAlpha,
            IsUnlit: isUnlit,
            EmissionColor: !string.IsNullOrEmpty(emissionTexId) ? System.Numerics.Vector3.One : default,
            NormalTextureAssetId: normalTexId,
            MaskTextureAssetId: maskTexId,
            MaskPackingKind: maskPackingKind,
            EmissionTextureAssetId: emissionTexId,
            IsDoubleSided: isDoubleSided,
            IsToon: isToon,
            ShadingMode: shadingMode,
            ShaderName: shaderName,
            MaterialAssetId: slot.MaterialAssetId ?? string.Empty,
            MaterialSourceFileName: matSfName,
            MaterialPathId: matPathId);
    }

    private static bool TryParseSceneAssetUniqueId(string uniqueId, out string serializedFileName, out long pathId)
    {
        serializedFileName = string.Empty;
        pathId = 0;
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            return false;
        }

        int sep = uniqueId.LastIndexOf('#');
        if (sep <= 0 || sep >= uniqueId.Length - 1)
        {
            return false;
        }

        serializedFileName = uniqueId.Substring(0, sep);
        return long.TryParse(uniqueId.AsSpan(sep + 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out pathId)
            && pathId != 0;
    }

    private static List<GameObject> CollectRootGameObjectsForPreview(GameObjectNode node)
    {
        var roots = SceneGlbExportService.CollectRootGameObjectsFromSceneNode(node);
        if (roots.Count > 0)
        {
            return roots;
        }

        // Fallback for nested folder/group nodes whose direct children are container nodes
        var seen = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<GameObjectNode>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur.IsPlaceholder) continue;
            if (cur.GameObject != null)
            {
                if (seen.Add(cur.GameObject)) roots.Add(cur.GameObject);
                continue;
            }
            var children = cur.Children;
            for (int i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }
        return roots;
    }

    internal async Task OpenLive2DInteractivePreviewCommandHandlerAsync()
    {
        var loadedFiles = assetsManager.assetsFileList.ToList();
        if (loadedFiles.Count == 0)
        {
            const string msg = "No serialized files are currently loaded in memory. Load a Live2D bundle file or open the folder in Full/Eager mode first.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Interactive Live2D Preview", msg);
            return;
        }

        StatusStripUpdate("Discovering Live2D models for interactive preview...");
        try
        {
            var models = await Task.Run(() => Live2DPreviewDiscoveryService.DiscoverModels(loadedFiles));
            if (models.Count == 0)
            {
                const string msg = "No Live2D Cubism (.moc3 / CubismMoc) models were found in the loaded files.";
                StatusStripUpdate(msg);
                await ViewModel.DialogService.ShowMessageAsync("Interactive Live2D Preview", msg);
                return;
            }

            if (!await ConfirmLeaveScene3DSessionAsync())
            {
                return;
            }

            _lastPreviewedAssetUniqueId = null;
            _2dAnimWasPlayingBeforeTabSwitch = false;
            _scene3DAnimWasPlayingBeforeTabSwitch = false;
            CancelPendingPreview();
            CloseAllDockedEditors(restoreLivePreview: false);
            ResetScene3DSessionEdits(stopShaderView: false);
            CancelPendingScene3DPreview();
            ViewModel.Scene3DPreview.ClearScene();
            GLPreviewControl.ClearScene3DMode();
            GLPreviewControl.StopAnimation();
            ClearUiAndParticlePreviewState();
            VideoReset();
            AudioReset();
            Stop2DAnimation();
            HideAnimationPlayback();
            ClearTextAssetPreview();
            PreviewSession.ClearGameObjectInspector();
            PreviewSession.ClearMonoBehaviourTree();
            ClearPreviewOverlaysAndControls();
            ClearCurrentPreviewAssetPins();
            TextPreviewBox.Text = string.Empty;
            TextPreviewBox.IsVisible = false;
            GLPreviewControl.IsVisible = false;
            if (SceneGpuPreviewHost != null)
            {
                SceneGpuPreviewHost.IsVisible = false;
            }
            if (SceneOverlayHost != null)
            {
                SceneOverlayHost.IsVisible = false;
            }
            TextureGLPreview.IsVisible = false;
            if (ImagePreviewBox != null)
            {
                ImagePreviewBox.Source = null;
                ImagePreviewBox.IsVisible = false;
            }
            PreviewLabel.IsVisible = false;
            PreviewSession.ActivateSurface(PreviewSurfaceKind.None, asset: null, isLoading: false);

            ViewModel.Live2DPreview.LoadModels(models);
            if (RightTabControl != null && RightTabControl.SelectedIndex != 0)
            {
                _suppressNextRightTabSelectionPreview = true;
                RightTabControl.SelectedIndex = 0;
            }
            PreviewSession.ActiveRightTab = RightPanelTab.Preview;
            RenderLive2DPreviewFrame();

            _live2DLastTickUtc = DateTime.UtcNow;
            _live2DPreviewTimer?.Start();
            StatusStripUpdate($"Interactive Live2D Preview loaded: {models.Count} model(s). Move pointer to steer gaze or use parameter sliders.");
        }
        catch (Exception ex)
        {
            Logger.Error("Error opening interactive Live2D preview", ex);
            StatusStripUpdate($"Live2D preview failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Interactive Live2D Preview Failed", ex.Message);
        }
    }

    private void RenderLive2DPreviewFrame()
    {
        if (IsWindowClosingOrClosed || !ViewModel.Live2DPreview.IsActive || Live2DPreviewImage == null)
        {
            return;
        }

        int width = Math.Clamp((int)Math.Ceiling(Live2DPreviewViewport?.Bounds.Width ?? 640), 256, 1600);
        int height = Math.Clamp((int)Math.Ceiling(Live2DPreviewViewport?.Bounds.Height ?? 480), 256, 1600);

        using var skBitmap = ViewModel.Live2DPreview.RenderCurrentFrame(width, height);
        if (skBitmap == null)
        {
            return;
        }

        var pixelSize = new PixelSize(skBitmap.Width, skBitmap.Height);
        if (_live2DDisplayBitmap == null || _live2DDisplayBitmap.PixelSize != pixelSize)
        {
            _live2DDisplayBitmap?.Dispose();
            _live2DDisplayBitmap = new WriteableBitmap(
                pixelSize,
                new global::Avalonia.Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul);
            Live2DPreviewImage.Source = _live2DDisplayBitmap;
        }

        using (var fb = _live2DDisplayBitmap.Lock())
        {
            var srcSpan = skBitmap.GetPixelSpan();
            int rowBytes = Math.Min(skBitmap.RowBytes, fb.RowBytes);
            for (int y = 0; y < skBitmap.Height; y++)
            {
                var row = srcSpan.Slice(y * skBitmap.RowBytes, rowBytes).ToArray();
                Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, rowBytes);
            }
        }

        Live2DPreviewImage.InvalidateVisual();
    }

    private void Live2DPreviewViewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ViewModel.Live2DPreview.IsActive || Live2DPreviewViewport == null) return;
        var props = e.GetCurrentPoint(Live2DPreviewViewport).Properties;
        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            _live2DIsPanning = true;
            _live2DLastPanPoint = e.GetPosition(Live2DPreviewViewport);
            e.Pointer.Capture(Live2DPreviewViewport);
            e.Handled = true;
        }
    }

    private void Live2DPreviewViewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_live2DIsPanning)
        {
            _live2DIsPanning = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void Live2DPreviewViewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!ViewModel.Live2DPreview.IsActive || Live2DPreviewViewport == null) return;
        var pos = e.GetPosition(Live2DPreviewViewport);
        if (_live2DIsPanning)
        {
            float dx = (float)(pos.X - _live2DLastPanPoint.X);
            float dy = (float)(pos.Y - _live2DLastPanPoint.Y);
            _live2DLastPanPoint = pos;
            ViewModel.Live2DPreview.ApplyPanDelta(dx, dy);
            e.Handled = true;
            return;
        }

        if (ViewModel.Live2DPreview.EnableMouseGaze && Live2DPreviewViewport.Bounds.Width > 1 && Live2DPreviewViewport.Bounds.Height > 1)
        {
            float nx = (float)((pos.X / Live2DPreviewViewport.Bounds.Width) * 2.0 - 1.0);
            float ny = (float)(1.0 - (pos.Y / Live2DPreviewViewport.Bounds.Height) * 2.0);
            ViewModel.Live2DPreview.SetGazeNormalized(nx, ny);
        }
    }

    private void Live2DPreviewViewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!ViewModel.Live2DPreview.IsActive) return;
        double factor = e.Delta.Y > 0 ? 1.12 : 0.89;
        ViewModel.Live2DPreview.Zoom *= factor;
        e.Handled = true;
    }

    internal async Task EditSelectedMeshCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.Mesh);
        if (item == null)
        {
            const string msg = "Select a single Mesh in the Asset List to reimport an edited .glb / .gltf into a verified copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Reimport .glb / .gltf into Mesh Copy", msg);
            return;
        }

        await EditMeshCopyForItemAsync(item);
    }

    private async Task EditMeshCopyForItemAsync(AssetItem item)
    {
        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            string? fallbackSfName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
            string? diskPath = !string.IsNullOrWhiteSpace(fallbackSfName) ? ResolveSceneDependencyDiskPath(fallbackSfName) : null;
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                sourcePath = diskPath;
            }
        }
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected Mesh.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Reimport .glb / .gltf into Mesh Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        if (!await PrecheckAssetEditCapabilityAsync(
                item,
                sourcePath,
                ClassIDType.Mesh,
                commandKind: null,
                dialogTitle: "Reimport .glb / .gltf into Mesh Copy"))
        {
            return;
        }

        if (IsVisible)
        {
            Mesh? resolvedMesh = item.Asset as Mesh
                ?? await Task.Run(() => ResolveAssetForPreview(item)) as Mesh;
            OpenDockedMeshEditor(item, resolvedMesh, sourcePath, serializedEntryName);
            return;
        }

        var replacementFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select edited .glb / .gltf mesh for '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("glTF 2.0 Models", "*.glb", "*.gltf"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (replacementFiles.Count == 0 || string.IsNullOrWhiteSpace(replacementFiles[0]))
        {
            return;
        }

        var meshChoice = await AskSaveNowOrQueueAsync(
            "Reimport .glb / .gltf into Mesh Copy",
            $"Mesh '{item.Name}' (PathID {item.PathID})",
            $"Reimport mesh from '{Path.GetFileName(replacementFiles[0])}'");
        if (meshChoice == AssetEditDispatchChoice.Cancel)
        {
            return;
        }

        if (meshChoice == AssetEditDispatchChoice.AddToBatchQueue)
        {
            try
            {
                var spec = await Task.Run(() => GltfMeshImporter.LoadFromFile(
                    replacementFiles[0],
                    meshIndex: 0,
                    mergeAllMeshes: false,
                    writeToStreamedResS: null));
                string meshSummary = string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{spec.VertexCount:N0} verts, {spec.Indices.Length / 3:N0} tris, {spec.SubMeshes.Length} submesh(es) ({Path.GetFileName(replacementFiles[0])})");
                await EnqueueBatchEditAndNotifyAsync(
                    sourcePath,
                    serializedEntryName,
                    assetType: "Mesh",
                    assetName: item.Name,
                    pathId: item.PathID,
                    summary: meshSummary,
                    operation: new BatchMeshEdit(serializedEntryName, item.PathID, spec));
            }
            catch (Exception ex)
            {
                Logger.Error("Error staging Mesh replacement in batch queue", ex);
                StatusStripUpdate($"Mesh batch staging failed: {ex.Message}");
                await ViewModel.DialogService.ShowErrorAsync("Reimport .glb / .gltf into Mesh Copy Failed", ex.Message);
            }
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified Mesh edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Reimporting edited glTF/GLB into Mesh '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveCurrentProjectRootForHistory();
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedMeshEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementFiles[0],
                outputRoot,
                meshIndex: 0,
                mergeAllMeshes: false,
                writeToStreamedResS: null,
                compression: null,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                projectRoot: projectRoot,
                assetName: item.Name));

            string kind = FormatEditedContainerKindLabel(result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);
            StatusStripUpdate($"Created verified Mesh {kind} copy: {result.EditedFilePath}");

            string sidecarLine = !string.IsNullOrWhiteSpace(result.SidecarResSPath)
                ? $"\nStreamed .resS: {result.SidecarResSPath}"
                : string.Empty;
            string reEncryptLine = !string.IsNullOrWhiteSpace(result.ReEncryptedProfileId)
                ? $"\nRe-encrypted with profile: {result.ReEncryptedProfileId}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            string summary =
                $"Verified Mesh {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}{sidecarLine}\n" +
                $"PathID: {result.PathId} ({result.VertexCount:N0} vertices, {result.TriangleCount:N0} triangles, {result.SubMeshCount} submesh(es), {(result.IsStreamed ? "streamed .resS" : "inline")})" +
                reEncryptLine +
                catalogLine;
            await ViewModel.DialogService.ShowMessageAsync("Reimport .glb / .gltf into Mesh Copy", summary);

            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified Mesh edited copy", ex);
            StatusStripUpdate($"Mesh GLB reimport failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Reimport .glb / .gltf into Mesh Copy Failed", ex.Message);
        }
    }
    internal async Task ExportLive2DModelsCommandHandlerAsync()
    {
        var loadedFiles = assetsManager.assetsFileList.ToList();
        if (loadedFiles.Count == 0)
        {
            const string msg = "No serialized files are currently loaded in memory. Load a Live2D bundle file or open the folder in Full/Eager mode first.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Export Live2D Models", msg);
            return;
        }

        var savePath = await PickExportFolderDialogAsync("Select folder to export Live2D models (Cubism 3/4/5)");
        if (string.IsNullOrWhiteSpace(savePath))
        {
            return;
        }

        SaveExportFolder(savePath);
        StatusStripUpdate("Exporting Live2D models...");

        try
        {
            var summary = await Task.Run(() =>
                Live2DExportUseCases.ExportModels(loadedFiles, savePath, CancellationToken.None));

            StatusStripUpdate(summary.StatusMessage);

            if (summary.ModelCount == 0 || summary.Status != ExportOutcomeStatus.Completed)
            {
                var detail = string.IsNullOrWhiteSpace(summary.ReportPath)
                    ? summary.StatusMessage
                    : $"{summary.StatusMessage}\n\nReport: {summary.ReportPath}";
                await ViewModel.DialogService.ShowMessageAsync("Export Live2D Models", detail);
            }

            if (exportOptions.OpenAfterExport && summary.ModelCount > 0)
            {
                OpenFolder(savePath);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error exporting Live2D models", ex);
            StatusStripUpdate($"Live2D export failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Export Live2D Models Failed", ex.Message);
        }
    }

    internal async Task EditSelectedTextAssetCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.TextAsset);
        if (item == null)
        {
            const string msg = "Select a single TextAsset in the Asset List to create a verified edited copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack TextAsset Copy", msg);
            return;
        }

        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected TextAsset.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack TextAsset Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        if (!await PrecheckAssetEditCapabilityAsync(
                item,
                sourcePath,
                ClassIDType.TextAsset,
                AssetEditCommandKind.ReplaceTextAsset,
                "Edit & Repack TextAsset Copy"))
        {
            return;
        }

        var replacementFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select replacement file for TextAsset '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Text / Data Files", "*.txt", "*.json", "*.xml", "*.bytes", "*.csv", "*.yaml", "*.yml"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (replacementFiles.Count == 0 || string.IsNullOrWhiteSpace(replacementFiles[0]))
        {
            return;
        }

        var textChoice = await AskSaveNowOrQueueAsync(
            "Edit & Repack TextAsset Copy",
            $"TextAsset '{item.Name}' (PathID {item.PathID})",
            $"Replace payload from '{Path.GetFileName(replacementFiles[0])}'");
        if (textChoice == AssetEditDispatchChoice.Cancel)
        {
            return;
        }

        if (textChoice == AssetEditDispatchChoice.AddToBatchQueue)
        {
            try
            {
                string fullReplacementPath = Path.GetFullPath(replacementFiles[0]);
                long replacementLength = await Task.Run(() =>
                {
                    if (!File.Exists(fullReplacementPath))
                    {
                        throw new FileNotFoundException($"Replacement TextAsset file not found: '{fullReplacementPath}'.", fullReplacementPath);
                    }
                    long length = new FileInfo(fullReplacementPath).Length;
                    if (length > int.MaxValue)
                    {
                        throw new NotSupportedException("Queued TextAsset content length must fit in a signed 32-bit field.");
                    }
                    return length;
                });

                string textSummary = string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{replacementLength:N0} byte(s) ({Path.GetFileName(fullReplacementPath)})");
                await EnqueueBatchEditAndNotifyAsync(
                    sourcePath,
                    serializedEntryName,
                    assetType: "TextAsset",
                    assetName: item.Name,
                    pathId: item.PathID,
                    summary: textSummary,
                    operation: BatchTextAssetEdit.FromFile(serializedEntryName, item.PathID, fullReplacementPath));
            }
            catch (Exception ex)
            {
                Logger.Error("Error staging TextAsset replacement in batch queue", ex);
                StatusStripUpdate($"TextAsset batch staging failed: {ex.Message}");
                await ViewModel.DialogService.ShowErrorAsync("Edit & Repack TextAsset Copy Failed", ex.Message);
            }
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Creating verified edited copy for TextAsset '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveCurrentProjectRootForHistory();
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedTextAssetEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementFiles[0],
                outputRoot,
                CancellationToken.None,
                compression: null,
                catalogPath: catalogPath,
                projectRoot: projectRoot,
                assetName: item.Name));

            string kind = FormatEditedContainerKindLabel(result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);
            StatusStripUpdate($"Created verified {kind} copy: {result.EditedFilePath}");

            string reEncryptLine = !string.IsNullOrWhiteSpace(result.ReEncryptedProfileId)
                ? $"\nRe-encrypted with profile: {result.ReEncryptedProfileId}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : "\nNote: No matching adjacent Addressables catalog was updated.";

            string summary =
                $"Verified {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.ReplacementByteCount:N0} replacement bytes)" +
                reEncryptLine +
                catalogLine;
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack TextAsset Copy", summary);

            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified TextAsset edited copy", ex);
            StatusStripUpdate($"TextAsset copy edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack TextAsset Copy Failed", ex.Message);
        }
    }

    internal async Task EditSelectedTexture2DCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.Texture2D);
        if (item == null)
        {
            const string msg = "Select a single Texture2D in the Asset List to create a verified edited copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack Texture2D Copy", msg);
            return;
        }

        await EditTexture2DCopyForItemAsync(item);
    }

    private async Task EditTexture2DCopyForItemAsync(AssetItem item)
    {
        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            string? fallbackSfName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
            string? diskPath = !string.IsNullOrWhiteSpace(fallbackSfName) ? ResolveSceneDependencyDiskPath(fallbackSfName) : null;
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                sourcePath = diskPath;
            }
        }
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected Texture2D.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Texture2D Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        if (!await PrecheckAssetEditCapabilityAsync(
                item,
                sourcePath,
                ClassIDType.Texture2D,
                AssetEditCommandKind.ReplaceTexture2D,
                "Edit & Repack Texture2D Copy"))
        {
            return;
        }

        if (IsVisible)
        {
            Texture2D? resolvedTex = item.Asset as Texture2D
                ?? await Task.Run(() => ResolveAssetForPreview(item)) as Texture2D;
            OpenDockedTexture2DEditor(item, resolvedTex, sourcePath, serializedEntryName);
            return;
        }

        var replacementFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select replacement image for Texture2D '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Image Files", "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.tga", "*.webp"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (replacementFiles.Count == 0 || string.IsNullOrWhiteSpace(replacementFiles[0]))
        {
            return;
        }

        var texChoice = await AskSaveNowOrQueueAsync(
            "Edit & Repack Texture2D Copy",
            $"Texture2D '{item.Name}' (PathID {item.PathID})",
            $"Replace image from '{Path.GetFileName(replacementFiles[0])}'");
        if (texChoice == AssetEditDispatchChoice.Cancel)
        {
            return;
        }

        if (texChoice == AssetEditDispatchChoice.AddToBatchQueue)
        {
            try
            {
                var spec = await Task.Run(() => Texture2DImageLoader.LoadFromImageFile(
                    replacementFiles[0],
                    generateMipmaps: true,
                    writeToStreamedResS: null));
                string texSummary = string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{spec.Width}x{spec.Height} {spec.Format}, {spec.MipCount} mip(s) ({Path.GetFileName(replacementFiles[0])})");
                await EnqueueBatchEditAndNotifyAsync(
                    sourcePath,
                    serializedEntryName,
                    assetType: "Texture2D",
                    assetName: item.Name,
                    pathId: item.PathID,
                    summary: texSummary,
                    operation: new BatchTexture2DEdit(serializedEntryName, item.PathID, spec));
            }
            catch (Exception ex)
            {
                Logger.Error("Error staging Texture2D replacement in batch queue", ex);
                StatusStripUpdate($"Texture2D batch staging failed: {ex.Message}");
                await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Texture2D Copy Failed", ex.Message);
            }
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified Texture2D edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Creating verified Texture2D edited copy for '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveCurrentProjectRootForHistory();
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedTexture2DEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementFiles[0],
                outputRoot,
                generateMipmaps: true,
                writeToStreamedResS: null,
                compression: null,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                projectRoot: projectRoot,
                assetName: item.Name));

            string kind = FormatEditedContainerKindLabel(result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);
            StatusStripUpdate($"Created verified Texture2D {kind} copy: {result.EditedFilePath}");

            string sidecarLine = !string.IsNullOrWhiteSpace(result.SidecarResSPath)
                ? $"\nStreamed .resS: {result.SidecarResSPath}"
                : string.Empty;
            string reEncryptLine = !string.IsNullOrWhiteSpace(result.ReEncryptedProfileId)
                ? $"\nRe-encrypted with profile: {result.ReEncryptedProfileId}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            string summary =
                $"Verified Texture2D {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}{sidecarLine}\n" +
                $"PathID: {result.PathId} ({result.Width}x{result.Height}, {result.Format}, {result.MipCount} mip(s), {(result.IsStreamed ? "streamed .resS" : "inline")})" +
                reEncryptLine +
                catalogLine;
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack Texture2D Copy", summary);

            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified Texture2D edited copy", ex);
            StatusStripUpdate($"Texture2D copy edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Texture2D Copy Failed", ex.Message);
        }
    }

    internal async Task EditSelectedMonoBehaviourCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.MonoBehaviour);
        if (item == null)
        {
            const string msg = "Select a single MonoBehaviour in the Asset List to patch serialized fields into a verified copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack MonoBehaviour Fields", msg);
            return;
        }

        await EditMonoBehaviourCopyForItemAsync(item);
    }

    private async Task EditMonoBehaviourCopyForItemAsync(AssetItem item)
    {
        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            string? fallbackSfName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
            string? diskPath = !string.IsNullOrWhiteSpace(fallbackSfName) ? ResolveSceneDependencyDiskPath(fallbackSfName) : null;
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                sourcePath = diskPath;
            }
        }
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected MonoBehaviour.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack MonoBehaviour Fields", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        if (!await PrecheckAssetEditCapabilityAsync(
                item,
                sourcePath,
                ClassIDType.MonoBehaviour,
                AssetEditCommandKind.ModifyMonoBehaviourField,
                "Edit & Repack MonoBehaviour Fields"))
        {
            return;
        }

        IReadOnlyList<MonoBehaviourFieldPatch>? patches = null;
        TypeTree? externalTypeTreeForBatch = null;
        MonoBehaviour? resolvedMb = item.Asset as MonoBehaviour;
        if (resolvedMb == null)
        {
            resolvedMb = await Task.Run(() => ResolveAssetForPreview(item)) as MonoBehaviour;
        }

        if (resolvedMb != null)
        {
            bool hasEmbeddedTypeTree = resolvedMb.serializedType?.m_Type?.m_Nodes is { Count: > 0 };
            var (typeTree, parsedValues) = await Task.Run(() => ResolveMonoBehaviourTypeTreeAndValuesForEditor(resolvedMb));
            if (typeTree != null && !hasEmbeddedTypeTree)
            {
                externalTypeTreeForBatch = typeTree;
            }

            if (typeTree != null && parsedValues != null)
            {
                string scriptTitle = ResolveMonoBehaviourScriptTitle(resolvedMb, item, resolvedMb.assetsFile);
                if (IsVisible)
                {
                    OpenDockedMonoBehaviourEditor(
                        item,
                        scriptTitle,
                        typeTree,
                        parsedValues,
                        sourcePath,
                        serializedEntryName,
                        externalTypeTreeForBatch);
                    return;
                }

                var editorVm = new ViewModels.MonoBehaviourEditorViewModel(
                    item.Name,
                    scriptTitle,
                    item.PathID,
                    typeTree,
                    parsedValues);
                var dialog = new MonoBehaviourEditorDialog(editorVm);
                dialog.Show();
                return;
            }
            else if (typeTree == null)
            {
                const string missingTreeMsg =
                    "This MonoBehaviour does not have an embedded TypeTree schema, so its fields cannot be opened in the visual editor.\n\n" +
                    "Load a matching .tpk or .json schema via Modding -> Load External TypeTree Schema (.tpk / .json)... and try again.";
                StatusStripUpdate("MonoBehaviour TypeTree schema missing.");
                await ViewModel.DialogService.ShowMessageAsync("Edit & Repack MonoBehaviour Fields", missingTreeMsg);
                return;
            }
        }

        if (patches == null)
        {
            var patchFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
                title: $"Select field patch file (.json or field=value .txt) for MonoBehaviour '{item.Name}' (PathID {item.PathID})",
                allowMultiple: false,
                fileTypeFilters: new[]
                {
                    new FileTypeFilterSpec("Patch Files (JSON / key=value)", "*.json", "*.txt", "*.cfg", "*.ini"),
                    new FileTypeFilterSpec("All Files", "*")
                }));
            if (patchFiles.Count == 0 || string.IsNullOrWhiteSpace(patchFiles[0]))
            {
                return;
            }

            try
            {
                patches = EditPatchFiles.ParseMonoBehaviourPatchesFromFile(patchFiles[0]);
            }
            catch (Exception ex)
            {
                Logger.Error("Error parsing MonoBehaviour patch file", ex);
                StatusStripUpdate($"MonoBehaviour patch parse failed: {ex.Message}");
                await ViewModel.DialogService.ShowErrorAsync("Edit & Repack MonoBehaviour Fields Failed", ex.Message);
                return;
            }

            var mbChoice = await AskSaveNowOrQueueAsync(
                "Edit & Repack MonoBehaviour Fields",
                $"MonoBehaviour '{item.Name}' (PathID {item.PathID})",
                $"{patches.Count} field patch(es) from '{Path.GetFileName(patchFiles[0])}'");
            if (mbChoice == AssetEditDispatchChoice.Cancel)
            {
                return;
            }
            if (mbChoice == AssetEditDispatchChoice.AddToBatchQueue)
            {
                string mbSummary = string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{patches.Count} field patch(es)");
                await EnqueueBatchEditAndNotifyAsync(
                    sourcePath,
                    serializedEntryName,
                    assetType: "MonoBehaviour",
                    assetName: item.Name,
                    pathId: item.PathID,
                    summary: mbSummary,
                    operation: new BatchMonoBehaviourEdit(serializedEntryName, item.PathID, patches, externalTypeTreeForBatch));
                return;
            }
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified MonoBehaviour edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Patching MonoBehaviour fields for '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveCurrentProjectRootForHistory();
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedMonoBehaviourEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                patches,
                outputRoot,
                compression: null,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                projectRoot: projectRoot,
                assetName: item.Name));

            string kind = FormatEditedContainerKindLabel(result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);
            StatusStripUpdate($"Created verified MonoBehaviour {kind} copy: {result.EditedFilePath}");

            string reEncryptLine = !string.IsNullOrWhiteSpace(result.ReEncryptedProfileId)
                ? $"\nRe-encrypted with profile: {result.ReEncryptedProfileId}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            string summary =
                $"Verified MonoBehaviour {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.PatchedFieldCount} field(s) patched)" +
                reEncryptLine +
                catalogLine;
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack MonoBehaviour Fields", summary);

            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified MonoBehaviour edited copy", ex);
            StatusStripUpdate($"MonoBehaviour field edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack MonoBehaviour Fields Failed", ex.Message);
        }
    }

    private (TypeTree? TypeTree, System.Collections.Specialized.OrderedDictionary? ParsedValues)
        ResolveMonoBehaviourTypeTreeAndValuesForEditor(MonoBehaviour monoBehaviour)
    {
        TypeTree? typeTree = monoBehaviour.serializedType?.m_Type;
        if (typeTree == null || typeTree.m_Nodes == null || typeTree.m_Nodes.Count == 0)
        {
            typeTree = null;
            byte[]? typeHash = monoBehaviour.serializedType?.m_OldTypeHash ?? monoBehaviour.serializedType?.m_TypeTreeHash;
            byte[]? scriptHash = monoBehaviour.serializedType?.m_ScriptID;
            if (assetsManager.TypeTreeStore.TryGetForType(
                (int)ClassIDType.MonoBehaviour,
                monoBehaviour.version,
                typeHash,
                scriptHash,
                out var externalTree)
                && externalTree.m_Nodes != null
                && externalTree.m_Nodes.Count > 0)
            {
                typeTree = externalTree;
            }
        }

        if (typeTree == null)
        {
            return (null, null);
        }

        try
        {
            var parsed = monoBehaviour.ToType(typeTree);
            return (typeTree, parsed);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to parse MonoBehaviour PathID {monoBehaviour.m_PathID} for visual editor: {ex.Message}");
            return (typeTree, null);
        }
    }

    private AssetItem? ResolveSingleSelectedAsset(ClassIDType expectedType)
    {
        var selectedAssets = GetSelectedAssets();
        var item = selectedAssets.Count == 1
            ? selectedAssets[0]
            : (assetContextItem ?? AssetListDataGrid.SelectedItem as AssetItem);
        return item != null && item.Type == expectedType ? item : null;
    }

    private string? ResolveEditableSourceFilePath(AssetItem item)
    {
        string? candidate = !string.IsNullOrWhiteSpace(item.SourceFile?.originalPath)
            ? item.SourceFile!.originalPath
            : item.SourceFile?.fullName;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = item.Handle?.OriginalPath;
        }

        if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
        {
            return candidate;
        }

        if (item.Handle != null)
        {
            var resolved = ResolveLazyHandleSourcePath(item.Handle);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return resolved;
            }
        }

        return candidate;
    }

    private static string? TryFindMatchingAddressablesCatalog(string sourceFilePath)
    {
        try
        {
            string bundleName = Path.GetFileName(sourceFilePath);
            if (string.IsNullOrWhiteSpace(bundleName))
            {
                return null;
            }

            string? dir = Path.GetDirectoryName(Path.GetFullPath(sourceFilePath));
            for (int depth = 0; depth < 3 && !string.IsNullOrWhiteSpace(dir); depth++)
            {
                foreach (var candidateName in new[] { "catalog.bin", "catalog.json" })
                {
                    string candidate = Path.Combine(dir, candidateName);
                    if (!File.Exists(candidate))
                    {
                        continue;
                    }

                    bool parsed = candidateName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                        ? AddressablesCatalogDependencyResolver.TryParseBinaryCatalog(candidate, out var info)
                            && info != null
                            && info.Bundles.Any(b => string.Equals(b.BundleFileName, bundleName, StringComparison.OrdinalIgnoreCase))
                        : AddressablesCatalogDependencyResolver.TryParseJsonCatalog(candidate, out var jsonInfo)
                            && jsonInfo != null
                            && jsonInfo.Bundles.Any(b => string.Equals(b.BundleFileName, bundleName, StringComparison.OrdinalIgnoreCase));
                    if (parsed)
                    {
                        return candidate;
                    }
                }

                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        catch
        {
            // Best-effort auto-discovery only.
        }

        return null;
    }
}
