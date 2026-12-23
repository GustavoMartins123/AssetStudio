using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal const int DefaultCurrentExportWriteIntervalMs = AssetExportService.DefaultCurrentExportWriteIntervalMs;
    internal const int DefaultExportUiProgressIntervalMs = AssetExportService.DefaultExportUiProgressIntervalMs;

    private ExportCoordinator? _exportCoordinator;

    internal ExportViewModel ExportState => ViewModel.Export;

    private ExportCoordinator ExportCoordinator => Volatile.Read(ref _exportCoordinator) ?? Interlocked.CompareExchange(ref _exportCoordinator, CreateExportCoordinator(), null) ?? _exportCoordinator!;

    private ExportCoordinator CreateExportCoordinator()
    {
        var presets = new ExportPresetCoordinator();
        var validation = new ExportValidationCoordinator();
        ExportCoordinator? createdCoordinator = null;

        bool IsExportSessionCurrent()
        {
            if (IsWindowClosingOrClosed || (_projectSessionScope?.IsTearingDownOrDisposed ?? false))
            {
                return false;
            }

            var activeToken = createdCoordinator?.CurrentExportExecutionToken ?? ExecutionContextToken.Empty;
            return activeToken.IsEmpty
                || ExecutionContextValidator.IsSessionCurrent(
                    activeToken,
                    CaptureCurrentExecutionToken(includeActiveTab: false));
        }

        var host = new ExportHostContext
        {
            GetAssetsManager = () => assetsManager,
            GetExportOptions = () => exportOptions ?? new ExportOptionsState(),
            GetLastSceneExportOptions = () => _lastSceneExportOptions ?? new SceneExportOptions(),
            GetAssemblyLoader = () => assemblyLoader,
            GetExportState = () => ExportState,
            GetSqliteCache = () => _sqliteCache,
            GetCurrentScanResult = () => currentScanResult,
            GetCurrentCacheFolderPath = GetCurrentCacheFolderPath,
            GetIsArenaAssetListMode = () => _isArenaAssetListMode,
            SnapshotExportableArenaIndices = SnapshotExportableArenaIndices,
            SnapshotVisibleArenaIndices = SnapshotVisibleArenaIndices,
            GetEagerExportableAssets = () => _eagerExportableAssets,
            GetEagerVisibleAssets = () => _eagerVisibleAssets,
            GetSceneTreeNodes = () => sceneTreeNodes,
            GetHierarchyNodes = () => ViewModel?.SceneHierarchy?.Nodes,
            GetSelectedSceneTreeNode = () => SceneTreeView?.SelectedItem as GameObjectNode ?? ViewModel?.SceneHierarchy?.SelectedNode,
            GetIsSceneHierarchyTabActive = () => LeftTabControl?.SelectedIndex == 0,
            GetSelectedAssets = GetSelectedAssets,
            GetSelectedAssetItem = () => AssetListDataGrid?.SelectedItem as AssetItem,
            HasActiveScene3DSelection = () => ViewModel?.Scene3DPreview?.IsSceneModeActive == true && ViewModel.Scene3DPreview.SelectedItem != null,
            ExportActiveScene3DSelectionAsync = () => ExportScene3DSelectedItemAsync(ViewModel.Scene3DPreview.SelectedItem!),
            GetShowInactiveObjectsInScenePreview = () => ViewModel?.Scene3DPreview?.IsSceneModeActive == true && ViewModel.Scene3DPreview.ShowInactiveObjects,
            GetIsSessionClosingOrClosed = () => IsWindowClosingOrClosed,
            GetActivePreviewSurfaceKind = () => PreviewSession.ActiveKind,
            GetSelectedPreviewCandidate = () => SelectedPreviewCandidate,
            GetCurrentPreviewMesh = () => currentPreviewMesh,
            GetCurrentPreviewAvatar = () => currentPreviewAvatar,
            GetCurrentPreviewAnimationClip = () => currentPreviewAnimationClip,
            GetShowFullModelGroup = () => MeshPreview.ShowFullModelGroup,
            GetLoggedErrors = () => logger?.GetMessages(LoggerEvent.Error) ?? Array.Empty<string>(),
            SnapshotFileObjects = static sf => sf.SnapshotObjects(),
            GetLoadedFilesSnapshot = GetLoadedFilesSnapshot,
            EnsureAssemblyLoaderReadyAsync = () => EnsureAssemblyLoaderReadyAsync(),
            ResolveLazyExportSourceKey = ResolveLazyExportSourceKey,
            EnsureLazyBatchLoadedForExport = EnsureLazyBatchLoadedForExport,
            ReleaseLazyExportBatch = ReleaseLazyExportBatch,
            EnsureLazyAssetsLoadedForExport = EnsureLazyAssetsLoadedForExport,
            ResolveLazyHandleSourcePath = ResolveLazyHandleSourcePath,
            ResolveSemanticRelationHandleForPreview = ResolveSemanticRelationHandleForPreview,
            FormatPrefab = FormatPrefab,
            GetPreviewObjectKey = GetPreviewObjectKey,
            GetPreviewHandleName = GetPreviewHandleName,
            AreSamePreviewObject = AreSamePreviewObject,
            ResolvePreviewCandidateAsset = ResolvePreviewCandidateAsset,
            ResolveMeshPreviewCandidate = ResolveMeshPreviewCandidate,
            ResolveAvatarPreviewCandidate = ResolveAvatarPreviewCandidate,
            LoadModelGroupByIdForPreview = LoadModelGroupByIdForPreview,
            LoadModelGroupMeshesForPreview = LoadModelGroupMeshesForPreview,
            LoadModelGroupCandidatesForMeshAssetIdForPreview = LoadModelGroupCandidatesForMeshAssetIdForPreview,
            LoadModelGroupsByAvatarIdsForPreview = LoadModelGroupsByAvatarIdsForPreview,
            FindMaterialHandleForPPtr = FindMaterialHandleForPPtr,
            TryLoadResolvedMeshMaterialsForPreview = TryLoadResolvedMeshMaterialsForPreview,
            FindMaterialsForMesh = FindMaterialsForMesh,
            ResolveTexturePPtrForPreview = ResolveTexturePPtrForPreview,
            TryLoadTextureForMaterialFromSemanticCache = TryLoadTextureForMaterialFromSemanticCache,
            TryGetCachedMaterialMainTexture = m => materialMainTextureCache != null && materialMainTextureCache.TryGetValue(m, out var tex) ? tex : null,
            CacheMaterialMainTexture = (m, t) =>
            {
                lock (previewCacheLock ?? RelationCaches.SyncRoot)
                {
                    materialMainTextureCache ??= new WeakPreviewObjectCache<Material, Texture2D>();
                    materialMainTextureCache[m] = t;
                }
            },
            EnsureLocalHierarchyObjectsLoadedForFile = EnsureLocalHierarchyObjectsLoadedForFile,
            EnsureIndexedExternalSourcesLoaded = EnsureIndexedExternalSourcesLoaded,
            MaterializeReferenceObjects = (sf, types) => MaterializeReferenceObjects(sf, types),
            GetDetectedProjectRenderPipelineHint = GetDetectedProjectRenderPipelineHint,
            FindBestAvatarForMesh = FindBestAvatarForMesh,
            FindSkinnedRendererForAvatarMesh = FindSkinnedRendererForAvatarMesh,
            FindMeshesForAvatar = FindMeshesForAvatar,
            FindCandidateAvatarsForAnimationClip = FindCandidateAvatarsForAnimationClip,
            TryLoadMeshesForAnimationClipFromSemanticCache = TryLoadMeshesForAnimationClipFromSemanticCache,
            BuildAnimationClipPreviewCandidates = (clip, av, mesh) => BuildAnimationClipPreviewCandidates(clip, av, mesh),
            IsAnimationClipCompatibleWithAvatar = IsAnimationClipCompatibleWithAvatar,
            IsAnimationClipCompatibleWithMesh = IsAnimationClipCompatibleWithMesh,
            ResolveAnimationClipPreviewCandidate = ResolveAnimationClipPreviewCandidate,
            ResolveModelGroupMeshesForPreview = ResolveModelGroupMeshesForPreview,
            ResolveModelGroupTransformsForPreview = ResolveModelGroupTransformsForPreview,
            HydrateSceneNodeForExport = HydrateSceneNodeForExport,
            NodeSubtreeHasUnhydratedCachedNodes = NodeSubtreeHasUnhydratedCachedNodes,
            BeginSceneExportMemoryScope = () =>
            {
                var scope = BeginSceneExportMemoryScope();
                return new SceneExportMemoryScopeHandle(scope, scope.ReleaseExportOnlyDependencyFiles);
            },
            CreateSceneExportResolverHandle = () =>
            {
                var ctx = new SceneExportResolverContext();
                return new SceneExportResolverHandle
                {
                    ResolveMesh = r => ResolveSceneMeshForRenderer(r, ctx),
                    ResolveMaterial = (r, m, slot) => ResolveSceneMaterialForSubmesh(r, m, slot, ctx),
                    Clear = ctx.Clear
                };
            },
            StatusUpdate = text =>
            {
                if (IsExportSessionCurrent())
                {
                    StatusStripUpdate(text);
                }
            },
            PostLoadingProgress = p =>
            {
                if (!IsExportSessionCurrent())
                {
                    return;
                }

                Volatile.Write(ref _uiVirtualizationState.PendingExportLoadingProgress, p);
                var isTerminal = p >= 100 || p <= 0;
                if (isTerminal || Interlocked.CompareExchange(ref _uiVirtualizationState.ExportLoadingProgressDispatchPending, 1, 0) == 0)
                {
                    if (isTerminal)
                    {
                        Interlocked.Exchange(ref _uiVirtualizationState.ExportLoadingProgressDispatchPending, 1);
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        Interlocked.Exchange(ref _uiVirtualizationState.ExportLoadingProgressDispatchPending, 0);
                        if (IsExportSessionCurrent())
                        {
                            ViewModel.LoadingProgress = Volatile.Read(ref _uiVirtualizationState.PendingExportLoadingProgress);
                        }
                    }, isTerminal ? DispatcherPriority.Normal : DispatcherPriority.Background);
                }
            },
            PostProgressBarValue = p =>
            {
                if (!IsExportSessionCurrent())
                {
                    return;
                }

                Volatile.Write(ref _uiVirtualizationState.PendingExportProgressBarValue, p);
                var isTerminal = p >= 100 || p <= 0;
                if (isTerminal || Interlocked.CompareExchange(ref _uiVirtualizationState.ExportProgressBarDispatchPending, 1, 0) == 0)
                {
                    if (isTerminal)
                    {
                        Interlocked.Exchange(ref _uiVirtualizationState.ExportProgressBarDispatchPending, 1);
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        Interlocked.Exchange(ref _uiVirtualizationState.ExportProgressBarDispatchPending, 0);
                        if (IsExportSessionCurrent() && progressBar != null)
                        {
                            progressBar.Value = Volatile.Read(ref _uiVirtualizationState.PendingExportProgressBarValue);
                        }
                    }, isTerminal ? DispatcherPriority.Normal : DispatcherPriority.Background);
                }
            },
            SetProgressBarValue = v =>
            {
                if (IsExportSessionCurrent() && progressBar != null)
                {
                    progressBar.Value = v;
                }
            },
            DispatchToUi = a =>
            {
                if (!IsExportSessionCurrent())
                {
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (IsExportSessionCurrent())
                    {
                        a();
                    }
                });
            },
            PickExportFolderAsync = PickExportFolderDialogAsync,
            PickLoadFolderAsync = PickLoadFolderDialogAsync,
            PickOpenFilesAsync = PickOpenFilesDialogAsync,
            PickSaveModelAsync = PickSaveModelDialogAsync,
            PickSaveFileAsync = req => ViewModel.DialogService.PickSaveFileAsync(req),
            SaveExportFolder = SaveExportFolder,
            SaveLoadFolder = SaveLoadFolder,
            ShowMessageAsync = (t, m) => ViewModel.DialogService.ShowMessageAsync(t, m),
            ShowErrorAsync = (t, m) => ViewModel.DialogService.ShowErrorAsync(t, m),
            ShowObjectExportDialogAsync = (items, files) => new ObjectExportDialog(items, files).ShowDialog<ObjectExportDialogResult?>(this),
            ShowBatchAnimationExportDialogAsync = (name, clips, opts) => new BatchAnimationExportWindow(new BatchAnimationExportViewModel(name, clips, opts)).ShowDialog<BatchAnimationExportDialogResult?>(this)
        };

        var preparation = new ExportPreparationService(host, presets);
        createdCoordinator = new ExportCoordinator(host, preparation, presets, validation)
        {
            CaptureExportExecutionToken = () => CaptureCurrentExecutionToken(
                requestGeneration: _projectSessionScope?.ExportState.ExportGeneration ?? 0L,
                operationId: string.Empty,
                includeActiveTab: false),
            BeginOperationScope = descriptor =>
            {
                var sessionScope = _projectSessionScope;
                if (sessionScope == null || sessionScope.IsTearingDownOrDisposed)
                {
                    return null;
                }

                try
                {
                    return sessionScope.CreateOperationScope(descriptor);
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }
            },
            SessionCancellationTokenProvider = () => _projectSessionScope?.CancellationToken ?? CancellationToken.None,
            GetLoggedErrorCount = () => logger?.ErrorCount ?? 0
        };
        return createdCoordinator;
    }

    internal sealed class ExportProgressTracker : Services.Export.ExportProgressTracker
    {
        public ExportProgressTracker(string currentExportPath, int totalCount, Action<int>? uiProgressCallback = null, int fileWriteIntervalMs = DefaultCurrentExportWriteIntervalMs, int uiProgressIntervalMs = DefaultExportUiProgressIntervalMs)
            : base(currentExportPath, totalCount, uiProgressCallback, fileWriteIntervalMs, uiProgressIntervalMs) { }
    }

    internal sealed class ExportConversionContext : Services.Export.ExportConversionContext
    {
        public ExportConversionContext(List<SerializedFile> assetsFiles, object? filesLock = null)
            : base(assetsFiles, filesLock) { }
    }

    internal static int GetExportThreadCount(int requestedDegreeOfParallelism = 0) => ExportPresetCoordinator.GetExportThreadCount(requestedDegreeOfParallelism);
    internal static int WriteArenaAssetsXml(AssetIndexArena arena, IReadOnlyList<int> arenaIndices, string filename, CancellationToken cancellationToken = default) => ExportPreparationService.WriteArenaAssetsXml(arena, arenaIndices, filename, cancellationToken);
    internal static bool ArenaIndicesContainType(AssetIndexArena arena, IReadOnlyList<int> arenaIndices, ClassIDType targetType) => ExportPreparationService.ArenaIndicesContainType(arena, arenaIndices, targetType);
    internal static List<AssetItem> MaterializeArenaItemsForExport(AssetIndexArena arena, IReadOnlyList<int> arenaIndices, ExportMode mode) => ExportPreparationService.MaterializeArenaItemsForExport(arena, arenaIndices, mode);
    internal static string ReserveUniqueDirectoryPath(string directoryPath, ConcurrentDictionary<string, byte> reservedPaths) => ExportPreparationService.ReserveUniqueDirectoryPath(directoryPath, reservedPaths);
    internal static string ReserveUniqueFilePath(string filePath, ConcurrentDictionary<string, byte> reservedPaths) => ExportPreparationService.ReserveUniqueFilePath(filePath, reservedPaths);
    internal static string GetSafeRelativeExportDirectory(string? container) => ExportPreparationService.GetSafeRelativeExportDirectory(container);
    internal static string FormatCurrentExportContent(string? typeString, string? name, long pathId, string? source, int index, int count) => ExportPreparationService.FormatCurrentExportContent(typeString, name, pathId, source, index, count);
    internal static void TryDeletePartialExport(string filePath) => ExportValidationCoordinator.TryDeletePartialExport(filePath);
    internal static bool ShouldSkipConvertedAsset(AssetItem item) => ExportPreparationService.ShouldSkipConvertedAsset(item);
    internal static Dictionary<Mesh, EagerModelGroupEntry> BuildEagerModelGroupLookup(IReadOnlyList<SerializedFile> filesSnapshot) => ExportPreparationService.BuildEagerModelGroupLookup(filesSnapshot);
    internal static string FixFileName(string? name) => ExportPreparationService.FixFileName(name);
    private static string GetAssetSourcePath(AssetItem asset) => ExportPreparationService.GetAssetSourcePath(asset);
    private static void WriteTextExport(string filePath, string text) => ExportPreparationService.WriteTextExport(filePath, text);
    private static string SanitizeExtension(string? extension, string fallback) => ExportPreparationService.SanitizeExtension(extension, fallback);
    private static void OpenFolder(string path) => ExportCoordinator.OpenFolder(path);

    private List<AssetItem> GetSelectedAssets()
    {
        var selected = new List<AssetItem>();
        var selectedItems = AssetListDataGrid?.SelectedItems;
        if (selectedItems == null) return selected;
        foreach (var item in selectedItems)
        {
            if (item is AssetItem assetItem) selected.Add(assetItem);
        }
        return selected;
    }

    private Task ExportAllAssetsAsync(ExportMode mode) => ExportCoordinator.ExportAllAssetsAsync(mode);
    private Task ExportFilteredAssetsAsync(ExportMode mode) => ExportCoordinator.ExportFilteredAssetsAsync(mode);
    private Task ExportAllAssetsListAsync() => ExportCoordinator.ExportAllAssetsListAsync();
    private Task ExportFilteredAssetsListAsync() => ExportCoordinator.ExportFilteredAssetsListAsync();
    private Task ExportErrorLogCommandHandlerAsync() => ExportCoordinator.ExportErrorLogAsync();
    private Task ExportAssetsList(List<AssetItem> toExport) => ExportCoordinator.ExportAssetsListAsync(toExport);
    private Task ExportSelectedAssetsCommandHandlerAsync() => ExportCoordinator.ExportSelectedAssetsAsync();
    private Task ExportSelectedAssetsRawCommandHandlerAsync() => ExportCoordinator.ExportSelectedAssetsRawAsync();
    private Task ExportSelectedAssetsDumpCommandHandlerAsync() => ExportCoordinator.ExportSelectedAssetsDumpAsync();
    private Task ExportSelectedAssetsXmlCommandHandlerAsync() => ExportCoordinator.ExportSelectedAssetsXmlAsync();
    private Task ExportAssets(List<AssetItem> toExport, ExportMode mode) => ExportCoordinator.ExportAssetsAsync(toExport, mode);
    private Task ExportAnimatorWithSelectedAnimationClips(List<AssetItem> selectedAssets) => ExportCoordinator.ExportAnimatorWithSelectedAnimationClipsAsync(selectedAssets);
    private Task ExportAllObjectsSplitCommandHandlerAsync() => ExportCoordinator.ExportAllObjectsSplitAsync();
    private Task ExportSelectedObjectsSplit(bool includeAnimations) => ExportCoordinator.ExportSelectedObjectsSplitAsync(includeAnimations);
    private Task ExportSelectedObjectsMerge(bool includeAnimations) => ExportCoordinator.ExportSelectedObjectsMergeAsync(includeAnimations);
    internal Task ExportPreviewModelCommandHandlerAsync() => ExportCoordinator.ExportPreviewModelAsync();
    internal Task BatchExportPreviewAnimationsCommandHandlerAsync() => ExportCoordinator.BatchExportPreviewAnimationsAsync();
    internal Task ExportSelectedModelGroupFbxAsync() => ExportCoordinator.ExportSelectedModelGroupFbxAsync();
    private void ShowOriginalFile(AssetItem item) => ExportCoordinator.ShowOriginalFile(item);
    private void ExportFbx(IImported convert, string exportFile, ConcurrentDictionary<string, byte>? reservedPaths = null) => ExportCoordinator.ExportFbx(convert, exportFile, reservedPaths);
    private IDisposable PushCompositeAlbedoBakerScope(CancellationToken token = default) => ExportCoordinator.Preparation.PushCompositeAlbedoBakerScope(token);
    private Texture2D? ResolveTextureForModelConverter(Material? material, string? propertyName, PPtr<Texture>? textureRef) => ExportCoordinator.Preparation.ResolveTextureForModelConverter(material, propertyName, textureRef);
    private void EnsureMaterialTexturesLoadedForExport(IReadOnlyList<Material?> materials, HashSet<Material>? visitedMaterials = null, HashSet<string>? visitedTextures = null) => ExportCoordinator.Preparation.EnsureMaterialTexturesLoadedForExport(materials, visitedMaterials, visitedTextures);
    private List<Material?> ResolveExportMaterialsForPart(Mesh mesh, Renderer? renderer, HashSet<Material> visitedMaterials, HashSet<string> visitedTextures, string? rendererAssetId = null) => ExportCoordinator.Preparation.ResolveExportMaterialsForPart(mesh, renderer, visitedMaterials, visitedTextures, rendererAssetId);
    internal List<GameObjectNode> GetSelectedParentNodes() => ExportCoordinator.Preparation.GetSelectedParentNodes();
    internal List<GameObjectNode> ResolveSelectedSceneHierarchyNodes() => ExportCoordinator.Preparation.ResolveSelectedSceneHierarchyNodes();
    internal List<GameObject> HydrateSelectedGameObjectNodesForExport(IReadOnlyList<GameObjectNode> selectedNodes, CancellationToken cancellationToken = default) => ExportCoordinator.Preparation.HydrateSelectedGameObjectNodesForExport(selectedNodes, cancellationToken);

    internal BulkExportSummary ExportAssetsBatchCore(IReadOnlyList<AssetItem> toExport, ExportMode mode, string savePath, Action<int>? uiProgressCallback = null, int maxDegreeOfParallelism = 0, int maxSourceFilesPerBatch = DefaultLazyExportBatchSourceFileLimit, long maxAssetBytesPerBatch = DefaultLazyExportBatchByteLimit, Action<LazyExportSourceBatch, int>? onBatchLoaded = null, CancellationToken cancellationToken = default)
        => ExportCoordinator.ExportAssetsBatchCore(toExport, mode, savePath, uiProgressCallback, maxDegreeOfParallelism, maxSourceFilesPerBatch, maxAssetBytesPerBatch, onBatchLoaded, cancellationToken);

    internal bool ExportSelectionWithAnimationClipsCore(IReadOnlyList<AssetItem> selectedAssets, string exportDirectoryOrFilePath, ExportOptionsState? optionsOverride, Action<int, string>? reportStage, out string? exportedPrimaryFilePath, out string? errorMessage, List<string>? exportedFilePaths = null)
        => ExportCoordinator.ExportSelectionWithAnimationClipsCore(selectedAssets, exportDirectoryOrFilePath, optionsOverride, reportStage, out exportedPrimaryFilePath, out errorMessage, exportedFilePaths);

    internal bool ExportPreviewModelTargetCore(PreviewModelExportTarget target, AnimationClip[]? clipArg, bool preferFullModelGroup, string exportFile, out string actualExportFile, Action<int, string>? reportStage = null, ExportOptionsState? optionsOverride = null, List<string>? exportedFilePaths = null)
        => ExportCoordinator.ExportPreviewModelTargetCore(target, clipArg, preferFullModelGroup, exportFile, out actualExportFile, reportStage, optionsOverride, exportedFilePaths);

    private bool ExportPreviewSingleMeshCore(Mesh mesh, Avatar? avatar, AnimationClip[]? clipArg, string exportFile, out string actualExportFile, Action<int, string>? reportStage = null, ExportOptionsState? optionsOverride = null, List<string>? exportedFilePaths = null, Renderer? explicitRenderer = null)
        => ExportCoordinator.ExportPreviewSingleMeshCore(mesh, avatar, clipArg, exportFile, out actualExportFile, reportStage, optionsOverride, exportedFilePaths, explicitRenderer);

    internal AnimationClip[] MaterializeSelectedBatchAnimationClips(IReadOnlyList<BatchAnimationClipItemViewModel> selectedItems, Action<int, string>? reportStage = null)
        => ExportCoordinator.MaterializeSelectedBatchAnimationClips(selectedItems, reportStage);

    internal List<BatchAnimationClipItemViewModel> DiscoverCompatibleAnimationClipsForTarget(PreviewModelExportTarget target)
        => ExportCoordinator.DiscoverCompatibleAnimationClipsForTarget(target);

    internal bool ExportModelGroupFbx(ModelGroupInfo group, IReadOnlyList<ModelGroupMeshInfo> groupMeshes, string exportFile, AnimationClip[]? animationClips = null)
        => ExportCoordinator.ExportModelGroupFbx(group, groupMeshes, exportFile, animationClips);

    internal bool ExportModelGroupFbx(string groupName, GameObject? rootGameObject, IReadOnlyList<Mesh> meshes, IReadOnlyList<Renderer>? renderers, Avatar? avatar, AnimationClip[]? animationClips, string exportFile, IReadOnlyList<float[]?>? partTransforms = null, IReadOnlyList<IReadOnlyList<Material>>? partMaterials = null, IReadOnlyList<string>? partNames = null)
        => ExportCoordinator.ExportModelGroupFbx(groupName, rootGameObject, meshes, renderers, avatar, animationClips, exportFile, partTransforms, partMaterials, partNames);

    internal ModelConverter BuildMergedObjectsSceneModelConverter(string rootName, IReadOnlyList<GameObject> gameObjects, CancellationToken cancellationToken = default, SceneExportResolverContext? resolverContext = null)
    {
        var ctx = resolverContext ?? new SceneExportResolverContext();
        return ExportCoordinator.Preparation.BuildMergedObjectsSceneModelConverter(rootName, gameObjects, r => ResolveSceneMeshForRenderer(r, ctx), (r, m, slot) => ResolveSceneMaterialForSubmesh(r, m, slot, ctx), cancellationToken);
    }

    internal ModelConverter BuildSplitObjectModelConverter(GameObject gameObject, AnimationClip[]? clips, SceneExportResolverContext resolverContext, object? resolverLock = null)
        => ExportCoordinator.Preparation.BuildSplitObjectModelConverter(gameObject, clips, r => ResolveSceneMeshForRenderer(r, resolverContext), (r, m, slot) => ResolveSceneMaterialForSubmesh(r, m, slot, resolverContext), resolverLock);
}
