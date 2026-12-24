#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Object = AssetStudio.Object;

namespace AssetStudio.Avalonia.Services.Workspace
{
    internal interface IAssetNavigationHost
    {
        bool IsClosingOrClosed { get; }
        bool IsReturningToProjectManager { get; }
        AssetsManager AssetsManager { get; }
        SQLiteProjectIndexCache SqliteCache { get; }
        AssemblyLoader AssemblyLoader { get; }
        SceneHierarchyViewModel SceneHierarchy { get; }
        PreviewSessionViewModel PreviewSession { get; }
        Scene3DPreviewViewModel Scene3DPreview { get; }
        AssetListViewModel AssetList { get; }
        IDialogService DialogService { get; }
        long LazyIndexingSessionId { get; }
        ProjectScanResult? CurrentScanResult { get; }
        bool DisplayAllOption { get; }
        bool EnablePreviewOption { get; }
        bool IsArenaAssetListMode { get; }
        List<AssetItem> EagerExportableAssets { get; }
        List<AssetItem> EagerVisibleAssets { get; }
        VirtualAssetList VisibleAssetItems { get; }
        List<GameObjectNode> SceneTreeNodes { get; }
        bool IsLeftTabSceneHierarchySelected { get; }
        GameObjectNode? SelectedSceneTreeNode { get; }
        ContainerTreeNode? SelectedContainerTreeNode { get; }
        string? CurrentlySelectedUniqueId { get; set; }
        Scene3DPreviewSnapshot? Scene3DShaderSnapshot { get; }

        string? GetCurrentCacheFolderPath();
        bool IsFilePinnedByCurrentPreview(SerializedFile sf);
        void SetSceneTreeItemsSourceToVisibleNodes(bool onlyIfChanged);
        void SelectSceneTreeNode(GameObjectNode? node, bool scrollIntoView = false, bool focus = false);
        void ActivateLeftSceneHierarchyTab();
        void ActivateRightPreviewTabSuppressingSelectionPreview();
        void SelectAssetListItemAndEnsurePreview(AssetItem item);
        void CancelPendingPreview();
        void PrioritizeUserInteraction();
        void IncrementForegroundLazyLoadCount();
        void DecrementForegroundLazyLoadCount();
        void StatusStripUpdate(string text);
        void LogWarning(string message);
        string? ResolveSceneDependencyDiskPath(string serializedFileName);
        void RemovePendingFileFromProgressiveQueue(string sourcePath);
        bool IsLazyExportableType(ClassIDType type);
        void ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad();
        List<GameObjectNode> GetSelectedParentNodes();
        List<GameObject> HydrateSelectedGameObjectNodesForExport(IReadOnlyList<GameObjectNode> selectedNodes);
        List<GameObject> HydrateSceneNodeForExport(GameObjectNode? targetNode);
        bool NodeSubtreeHasUnhydratedCachedNodes(GameObjectNode? node);
        Task ExportSceneGlbAsync(GameObjectNode? preselectedSceneNode);
        Task ExportSceneToUnityProjectAsync(GameObjectNode? preselectedSceneNode);
        Task ExportSceneToUnityPackageAsync(GameObjectNode? preselectedSceneNode);
        Task ExportSelectedSubtreeGlbAsync(List<GameObject>? preResolvedRoots, GameObjectNode? explicitTargetNode);
        Task ExportAssetsConvertAsync(List<AssetItem> items);
        Task NavigateToReferencedAssetAsync(AssetReferenceItem reference);
        Object? ResolveAssetForPreview(AssetItem item);
        void PreviewResolvedAsset(AssetItem item, Object? resolvedAsset);
        void InspectSceneHierarchyNode(GameObjectNode node, bool updateWorkspaceTab = true);
        void OnWorkspaceTabsSceneHierarchyNodeSelected(GameObjectNode node);
        Dictionary<string, AssetReferenceItem>? BuildSemanticOutgoingLookupBackground(
            SerializedFile? sourceFile,
            long pathId,
            ProjectScanResult? scanResultSnapshot,
            string? folderPath);
        AssetReferenceItem? ResolvePPtrMetadataForInspector(
            SerializedFile? sourceFile,
            int fileId,
            long pathId,
            ClassIDType fallbackType,
            string relation,
            Dictionary<string, AssetReferenceItem>? semanticLookup);
    }

    internal sealed class AssetNavigationCoordinator : IDisposable
    {
        private static readonly FrozenSet<ClassIDType> GameObjectTypeFilter = new[] { ClassIDType.GameObject }.ToFrozenSet();
        private readonly IAssetNavigationHost _host;
        private readonly object _searchCacheSignatureLock = new();
        private string? _cachedSearchCacheFolder;
        private ProjectScanResult? _cachedSearchScanResult;
        private int _cachedSearchScanFileCount = -1;
        private long _cachedSearchSessionId = -1;
        private int _cachedSearchIndexCount = -1;
        private string? _cachedSearchFolderSignature;
        private readonly Func<GameObjectNode, string, CancellationToken, IReadOnlyList<NonResidentSceneSearchMatch>> _nonResidentSceneSearchResolver;
        private readonly Func<NonResidentSceneSearchMatch, CancellationToken, Task<GameObjectNode?>> _resolveNonResidentMatchForSelectionAsync;
        private readonly Action<GameObjectNode, NonResidentSceneSearchMatch> _nonResidentMatchSelectedHandler;
        private readonly IUiDispatcher _uiDispatcher;
        private readonly HydratedLazySceneLru _hydratedLazySceneLru;
        private readonly SemaphoreSlim _lazySceneLoadGate = new(1, 1);
        private readonly object _inFlightLazySceneLoadsLock = new();
        private readonly Dictionary<GameObjectNode, Task> _inFlightLazySceneLoads = new(ReferenceEqualityComparer.Instance);
        private readonly List<Task> _inFlightRefreshTasks = new();
        private CancellationTokenSource? _lazySceneHierarchyCts;
        private long _containersIndexSessionId = -1;
        private int _containersIndexAssetCount = -1;
        private bool _containersIndexDisplayAll;
        private bool _containersIndexIsLazy;
        private bool _isBuildingContainersIndex;
        private long _containerPreviewRequestId;
        private bool _lazySceneHierarchyPendingRefresh;
        private long _lazySceneHierarchyLoadedSessionId = -1;
        private int _lazySceneHierarchyFullScanIndexCount = -1;
        private int _disposed;

        public AssetNavigationCoordinator(
            IAssetNavigationHost host,
            HydratedLazySceneLru? hydratedLazySceneLru = null,
            IUiDispatcher? uiDispatcher = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _hydratedLazySceneLru = hydratedLazySceneLru ?? new HydratedLazySceneLru(HydratedLazySceneLru.DefaultMaxHydratedScenes);
            _uiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance;
            _nonResidentSceneSearchResolver = ResolveNonResidentSceneSearchMatches;
            _resolveNonResidentMatchForSelectionAsync = HydrateLightweightCachedSceneForMatchAsync;
            _nonResidentMatchSelectedHandler = HandleNonResidentMatchSelected;
            _host.SceneHierarchy.NonResidentSceneSearchResolver = _nonResidentSceneSearchResolver;
            _host.SceneHierarchy.ResolveNonResidentMatchForSelectionAsync = _resolveNonResidentMatchForSelectionAsync;
            _host.SceneHierarchy.NonResidentMatchSelectedHandler = _nonResidentMatchSelectedHandler;
        }

        internal HydratedLazySceneLru HydratedLazySceneLru => _hydratedLazySceneLru;

        public void HandleLeftTabSelected(int selectedIndex)
        {
            if (selectedIndex == 0
                && _host.AssetsManager.LazyLoading
                && (_lazySceneHierarchyPendingRefresh || _lazySceneHierarchyLoadedSessionId != _host.LazyIndexingSessionId))
            {
                RefreshLazySceneHierarchyNowAsync(_host.LazyIndexingSessionId, forceFullScan: false);
            }
        }

        public IReadOnlyList<Task> GetInFlightTasksSnapshot()
        {
            lock (_inFlightLazySceneLoadsLock)
            {
                if (_inFlightLazySceneLoads.Count == 0 && _inFlightRefreshTasks.Count == 0)
                {
                    return Array.Empty<Task>();
                }

                var tasks = new List<Task>(_inFlightLazySceneLoads.Count + _inFlightRefreshTasks.Count);
                foreach (var task in _inFlightLazySceneLoads.Values)
                {
                    if (!task.IsCompleted)
                    {
                        tasks.Add(task);
                    }
                }

                for (var i = _inFlightRefreshTasks.Count - 1; i >= 0; i--)
                {
                    if (_inFlightRefreshTasks[i].IsCompleted)
                    {
                        _inFlightRefreshTasks.RemoveAt(i);
                    }
                    else
                    {
                        tasks.Add(_inFlightRefreshTasks[i]);
                    }
                }

                return tasks;
            }
        }

        public void CancelLazySceneHierarchyOperations()
        {
            var previous = Interlocked.Exchange(ref _lazySceneHierarchyCts, null);
            if (previous != null)
            {
                try
                {
                    previous.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            _containersIndexSessionId = -1;
            _containersIndexAssetCount = -1;
            _lazySceneHierarchyPendingRefresh = false;
            _lazySceneHierarchyLoadedSessionId = -1;
            _lazySceneHierarchyFullScanIndexCount = -1;
            lock (_searchCacheSignatureLock)
            {
                _cachedSearchCacheFolder = null;
                _cachedSearchScanResult = null;
                _cachedSearchScanFileCount = -1;
                _cachedSearchSessionId = -1;
                _cachedSearchIndexCount = -1;
                _cachedSearchFolderSignature = null;
            }
            _hydratedLazySceneLru.Clear();
            Interlocked.Increment(ref _containerPreviewRequestId);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (ReferenceEquals(_host.SceneHierarchy.NonResidentSceneSearchResolver, _nonResidentSceneSearchResolver))
            {
                _host.SceneHierarchy.NonResidentSceneSearchResolver = null;
            }
            if (ReferenceEquals(_host.SceneHierarchy.ResolveNonResidentMatchForSelectionAsync, _resolveNonResidentMatchForSelectionAsync))
            {
                _host.SceneHierarchy.ResolveNonResidentMatchForSelectionAsync = null;
            }
            if (ReferenceEquals(_host.SceneHierarchy.NonResidentMatchSelectedHandler, _nonResidentMatchSelectedHandler))
            {
                _host.SceneHierarchy.NonResidentMatchSelectedHandler = null;
            }

            CancelLazySceneHierarchyOperations();
            // Leave the managed SemaphoreSlim to GC because in-flight expansions may still await or release it.
        }

        public CancellationToken GetOrCreateLazySceneHierarchyToken()
        {
            var existing = Volatile.Read(ref _lazySceneHierarchyCts);
            if (existing != null && !existing.IsCancellationRequested)
            {
                try
                {
                    return existing.Token;
                }
                catch (ObjectDisposedException)
                {
                }
            }

            var created = new CancellationTokenSource();
            var old = Interlocked.Exchange(ref _lazySceneHierarchyCts, created);
            if (old != null)
            {
                try
                {
                    old.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            return created.Token;
        }

        public void ApplyEagerSceneHierarchy(List<GameObjectNode> eagerRoots)
        {
            _containersIndexSessionId = -1;
            _containersIndexAssetCount = -1;
            _host.SceneHierarchy.SetEagerSceneRoots(eagerRoots);
            _host.SceneHierarchy.CanRefresh = eagerRoots.Count > 0 || _host.EagerExportableAssets.Count > 0;
            _host.SetSceneTreeItemsSourceToVisibleNodes(onlyIfChanged: false);

            if (_host.SceneHierarchy.IsContainersMode)
            {
                AsyncTaskObserver.Observe(EnsureContainersIndexBuiltAsync(forceRebuild: true), "containers-index-rebuild");
            }

            _host.ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad();
        }

        public void RefreshLazySceneHierarchyAsync(long expectedSessionId)
        {
            if (_host.IsClosingOrClosed || _host.IsReturningToProjectManager || !_host.AssetsManager.LazyLoading)
            {
                return;
            }

            _containersIndexSessionId = -1;
            _containersIndexAssetCount = -1;

            // Defer scene discovery while the user is browsing Asset List / Asset Classes so project loading
            // pays zero scene-discovery cost until Scene Hierarchy is actually viewed.
            if (!_host.IsLeftTabSceneHierarchySelected)
            {
                _lazySceneHierarchyPendingRefresh = true;
                return;
            }

            RefreshLazySceneHierarchyNowAsync(expectedSessionId, forceFullScan: true);
        }

        public void RefreshLazySceneHierarchyNowAsync(long expectedSessionId, bool forceFullScan)
        {
            if (_host.IsClosingOrClosed || _host.IsReturningToProjectManager || !_host.AssetsManager.LazyLoading)
            {
                return;
            }

            _lazySceneHierarchyPendingRefresh = false;
            var currentIndexCount = _host.AssetsManager.ProjectIndex.Count;
            var cacheFolder = _host.GetCurrentCacheFolderPath();
            var scanResultSnapshot = _host.CurrentScanResult;
            var projectRoot = !string.IsNullOrWhiteSpace(cacheFolder) ? cacheFolder : _host.AssetsManager.ProjectRoot;
            var token = GetOrCreateLazySceneHierarchyToken();

            void ApplyDescriptorsOnUiThread(List<LazySceneDescriptor> descriptors, bool markSessionLoaded)
            {
                var realGeometryCount = 0;
                for (var i = 0; i < descriptors.Count; i++)
                {
                    if (descriptors[i].RendererCount > 0)
                    {
                        realGeometryCount++;
                    }
                }

                var lazyRoots = SceneHierarchyBuilderService.BuildLazySceneRootNodes(
                    descriptors,
                    onExpanded: OnLazySceneRootExpanded);

                _uiDispatcher.Post(() =>
                {
                    if (_host.IsClosingOrClosed
                        || _host.IsReturningToProjectManager
                        || !_host.AssetsManager.LazyLoading
                        || expectedSessionId != _host.LazyIndexingSessionId
                        || token.IsCancellationRequested)
                    {
                        return;
                    }

                    // Preserve any already-expanded lazy scene nodes for the same session so refreshes
                    // don't collapse user work.
                    if (_host.SceneHierarchy.Nodes.Count > 0 && _host.SceneHierarchy.IsLazyMode)
                    {
                        var existingLoadedById = new Dictionary<string, GameObjectNode>(StringComparer.OrdinalIgnoreCase);
                        for (var i = 0; i < _host.SceneHierarchy.Nodes.Count; i++)
                        {
                            var existing = _host.SceneHierarchy.Nodes[i];
                            if (existing.IsLazySceneRoot && existing.IsSceneLoaded && existing.LazyScene != null)
                            {
                                var key = !string.IsNullOrWhiteSpace(existing.LazyScene.ScenePath)
                                    ? existing.LazyScene.ScenePath
                                    : existing.LazyScene.SerializedFileName;
                                if (!string.IsNullOrWhiteSpace(key))
                                {
                                    existingLoadedById.TryAdd(key, existing);
                                }
                            }
                        }

                        if (existingLoadedById.Count > 0)
                        {
                            for (var i = 0; i < lazyRoots.Count; i++)
                            {
                                var desc = lazyRoots[i].LazyScene;
                                if (desc == null) continue;
                                var key = !string.IsNullOrWhiteSpace(desc.ScenePath) ? desc.ScenePath : desc.SerializedFileName;
                                if (!string.IsNullOrWhiteSpace(key) && existingLoadedById.TryGetValue(key, out var loadedNode))
                                {
                                    lazyRoots[i] = loadedNode;
                                }
                            }
                        }
                    }

                    _host.SceneHierarchy.SetLazySceneRoots(lazyRoots, realGeometryCount);
                    _hydratedLazySceneLru.RetainOnly(new HashSet<GameObjectNode>(lazyRoots, ReferenceEqualityComparer.Instance));
                    _host.SceneHierarchy.CanRefresh = _host.AssetsManager.ProjectIndex.Count > 0 || lazyRoots.Count > 0;
                    _host.SetSceneTreeItemsSourceToVisibleNodes(onlyIfChanged: true);

                    if (markSessionLoaded)
                    {
                        _lazySceneHierarchyLoadedSessionId = expectedSessionId;
                    }

                    if (_host.SceneHierarchy.IsContainersMode)
                    {
                        AsyncTaskObserver.Observe(EnsureContainersIndexBuiltAsync(forceRebuild: false), "containers-index-build");
                    }

                    _host.ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad();
                });
            }

            var refreshTask = Task.Run(() =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();

                    // Fast SQLite first pass (<5 ms): show persisted scenes and cached object/renderer counts immediately without scanning handles.
                    List<IndexedSceneRecord>? sqliteScenes = null;
                    string? folderSignature = null;
                    if (scanResultSnapshot != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder))
                    {
                        folderSignature = _host.SqliteCache.GetFolderSignature(scanResultSnapshot);
                        sqliteScenes = _host.SqliteCache.GetIndexedScenes(cacheFolder, folderSignature);
                    }

                    bool hasCachedSceneCounts = sqliteScenes is { Count: > 0 }
                        && sqliteScenes.Any(static s => s.GameObjectCount >= 0 && s.RendererCount >= 0);

                    if (sqliteScenes is { Count: > 0 } && (_host.SceneHierarchy.Nodes.Count == 0 || (hasCachedSceneCounts && !forceFullScan)))
                    {
                        var quickDescriptors = SceneHierarchyBuilderService.BuildLazySceneDescriptors(
                            discoveredScenes: null,
                            sqliteIndexedScenes: sqliteScenes);
                        ApplyDescriptorsOnUiThread(quickDescriptors, markSessionLoaded: hasCachedSceneCounts && !forceFullScan);
                    }

                    if (!forceFullScan && hasCachedSceneCounts)
                    {
                        _lazySceneHierarchyFullScanIndexCount = currentIndexCount;
                        return;
                    }

                    if (!forceFullScan
                        && _lazySceneHierarchyLoadedSessionId == expectedSessionId
                        && _lazySceneHierarchyFullScanIndexCount == currentIndexCount)
                    {
                        return;
                    }

                    token.ThrowIfCancellationRequested();
                    var discovered = ProjectLoadingService.DiscoverScenesAndExternals(_host.AssetsManager, projectRoot);
                    token.ThrowIfCancellationRequested();

                    // Persist computed object/renderer counts back to SQLite so subsequent opens skip the handle scan completely.
                    if (discovered.Scenes.Count > 0
                        && !string.IsNullOrWhiteSpace(cacheFolder)
                        && !string.IsNullOrWhiteSpace(folderSignature))
                    {
                        try
                        {
                            _host.SqliteCache.SaveScenes(cacheFolder, folderSignature, discovered.Scenes, replaceExisting: true);
                        }
                        catch
                        {
                        }
                    }

                    var descriptors = SceneHierarchyBuilderService.BuildLazySceneDescriptors(
                        discovered.Scenes,
                        sqliteScenes,
                        discovered.SceneFileStats,
                        discovered.CompanionStageFilesBySceneSf);

                    _lazySceneHierarchyFullScanIndexCount = currentIndexCount;
                    ApplyDescriptorsOnUiThread(descriptors, markSessionLoaded: true);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _host.LogWarning($"Failed to populate lazy Scene Hierarchy: {ex.Message}");
                }
            }, token);
            lock (_inFlightLazySceneLoadsLock)
            {
                for (var i = _inFlightRefreshTasks.Count - 1; i >= 0; i--)
                {
                    if (_inFlightRefreshTasks[i].IsCompleted)
                    {
                        _inFlightRefreshTasks.RemoveAt(i);
                    }
                }
                _inFlightRefreshTasks.Add(refreshTask);
            }
            AsyncTaskObserver.Observe(refreshTask, "refresh-lazy-scene-hierarchy");
        }

        public void OnLazySceneRootExpanded(GameObjectNode sceneRootNode)
        {
            if (_host.IsClosingOrClosed || sceneRootNode == null || !sceneRootNode.IsLazySceneRoot)
            {
                return;
            }

            if (sceneRootNode.IsSceneLoaded || sceneRootNode.IsSceneLoading)
            {
                return;
            }

            AsyncTaskObserver.Observe(ExpandLazySceneNodeAsync(sceneRootNode), "expand-lazy-scene-node");
        }

        public Task ExpandLazySceneNodeAsync(GameObjectNode sceneRootNode)
        {
            if (_host.IsClosingOrClosed
                || _host.IsReturningToProjectManager
                || sceneRootNode == null
                || !sceneRootNode.IsLazySceneRoot
                || sceneRootNode.IsSceneLoaded
                || sceneRootNode.LazyScene == null)
            {
                return Task.CompletedTask;
            }

            lock (_inFlightLazySceneLoadsLock)
            {
                if (_inFlightLazySceneLoads.TryGetValue(sceneRootNode, out var existingTask))
                {
                    return existingTask;
                }

                if (sceneRootNode.IsSceneLoaded)
                {
                    return Task.CompletedTask;
                }

                var createdTask = ExpandLazySceneNodeCoreAsync(sceneRootNode);
                _inFlightLazySceneLoads[sceneRootNode] = createdTask;
                return createdTask;
            }
        }

        private async Task ExpandLazySceneNodeCoreAsync(GameObjectNode sceneRootNode)
        {
            var descriptor = sceneRootNode.LazyScene!;
            var sessionId = _host.LazyIndexingSessionId;
            var token = GetOrCreateLazySceneHierarchyToken();
            var cacheFolder = _host.GetCurrentCacheFolderPath();
            var scanResultSnapshot = _host.CurrentScanResult;
            string? cacheSignature = scanResultSnapshot != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder)
                ? _host.SqliteCache.GetFolderSignature(scanResultSnapshot)
                : null;
            var sceneCacheKey = SQLiteProjectIndexCache.BuildSceneCacheKey(descriptor);

            _host.PrioritizeUserInteraction();
            sceneRootNode.IsSceneLoading = true;
            UpdateOrReplaceSinglePlaceholder(sceneRootNode, SceneHierarchyBuilderService.LazyLoadingPlaceholderText);
            _host.SceneHierarchy.NotifySceneNodeStateChanged();
            _host.StatusStripUpdate($"Loading scene hierarchy '{descriptor.Name}'...");

            var gateAcquired = false;
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                await _lazySceneLoadGate.WaitAsync(token);
                gateAcquired = true;

                if (_host.IsClosingOrClosed || sessionId != _host.LazyIndexingSessionId || token.IsCancellationRequested)
                {
                    return;
                }

                _host.IncrementForegroundLazyLoadCount();
                LazySceneExpansionResult expansionResult;
                bool loadedFromSqliteCache = false;
                try
                {
                    expansionResult = await Task.Run(() =>
                    {
                        // Fast warm-cache path: reconstruct entire scene hierarchy from SQLite in ~15-30 ms
                        // with zero bundle I/O and zero binary Unity object deserialization.
                        if (!string.IsNullOrWhiteSpace(cacheFolder)
                            && !string.IsNullOrWhiteSpace(cacheSignature)
                            && _host.SqliteCache.TryLoadCachedSceneHierarchy(cacheFolder, cacheSignature, sceneCacheKey, out var cached)
                            && cached != null
                            && cached.RootChildren.Count > 0)
                        {
                            loadedFromSqliteCache = true;
                            return new LazySceneExpansionResult
                            {
                                Success = true,
                                RootChildren = cached.RootChildren,
                                TotalGameObjectCount = cached.TotalGameObjects,
                                RendererCount = cached.RendererCount,
                                CompanionAttachmentCount = cached.CompanionAttachmentCount
                            };
                        }

                        return SceneHierarchyBuilderService.LoadLazySceneHierarchy(
                            assetsManager: _host.AssetsManager,
                            descriptor: descriptor,
                            assemblyLoader: _host.AssemblyLoader,
                            resolveSourcePathByFileName: _host.ResolveSceneDependencyDiskPath,
                            beforeLoadFile: _host.RemovePendingFileFromProgressiveQueue,
                            cancellationToken: token);
                    }, token);
                }
                finally
                {
                    _host.DecrementForegroundLazyLoadCount();
                }

                if (_host.IsClosingOrClosed || sessionId != _host.LazyIndexingSessionId || token.IsCancellationRequested)
                {
                    return;
                }

                // Persist newly built scene hierarchy to SQLite in the background so future opens are nearly instant.
                if (!loadedFromSqliteCache
                    && expansionResult.Success
                    && expansionResult.RootChildren.Count > 0
                    && !string.IsNullOrWhiteSpace(cacheFolder)
                    && !string.IsNullOrWhiteSpace(cacheSignature))
                {
                    var rootsToCache = expansionResult.RootChildren;
                    var totalGoToCache = expansionResult.TotalGameObjectCount;
                    var renderersToCache = expansionResult.RendererCount;
                    var companionsToCache = expansionResult.CompanionAttachmentCount;
                    var sfNameToCache = descriptor.SerializedFileName;
                    var cacheFolderToSave = cacheFolder;
                    var cacheSignatureToSave = cacheSignature;
                    AsyncTaskObserver.Observe(
                        Task.Run(() =>
                        {
                            _host.SqliteCache.SaveCachedSceneHierarchy(
                                cacheFolderToSave,
                                cacheSignatureToSave,
                                sceneCacheKey,
                                sfNameToCache,
                                rootsToCache,
                                totalGoToCache,
                                renderersToCache,
                                companionsToCache);
                        }),
                        "sqlite-save-cached-scene-hierarchy");
                }

                await _uiDispatcher.InvokeAsync(() =>
                {
                    if (_host.IsClosingOrClosed || sessionId != _host.LazyIndexingSessionId || token.IsCancellationRequested)
                    {
                        return;
                    }

                    sceneRootNode.IsSceneLoading = false;
                    if (expansionResult.Success && expansionResult.RootChildren.Count > 0)
                    {
                        sceneRootNode.ReplaceChildren(expansionResult.RootChildren);
                        sceneRootNode.IsSceneLoaded = true;

                        var goLabel = expansionResult.TotalGameObjectCount == 1 ? "object" : "objects";
                        var rendLabel = expansionResult.RendererCount == 1 ? "renderer" : "renderers";
                        var companionPart = expansionResult.CompanionAttachmentCount > 0
                            ? string.Create(CultureInfo.InvariantCulture, $" +{expansionResult.CompanionAttachmentCount:N0} preset(s)")
                            : string.Empty;
                        var cacheTag = loadedFromSqliteCache ? " [cached]" : string.Empty;
                        sceneRootNode.Subtitle = string.Create(
                            CultureInfo.InvariantCulture,
                            $"({expansionResult.TotalGameObjectCount:N0} {goLabel}, {expansionResult.RendererCount:N0} {rendLabel}{companionPart})");

                        if (!_host.SceneTreeNodes.Contains(sceneRootNode))
                        {
                            _host.SceneTreeNodes.Add(sceneRootNode);
                        }

                        TrackAndEnforceHydratedLazySceneCap(sceneRootNode, expansionResult.LoadedSceneFiles);

                        _host.SceneHierarchy.InvalidateSearchCache();
                        _host.StatusStripUpdate(string.Create(
                            CultureInfo.InvariantCulture,
                            $"Loaded scene '{descriptor.Name}'{cacheTag}: {expansionResult.TotalGameObjectCount:N0} {goLabel}, {expansionResult.RootChildren.Count:N0} root(s){companionPart}."));
                    }
                    else
                    {
                        var message = !string.IsNullOrWhiteSpace(expansionResult.ErrorMessage)
                            ? $"({expansionResult.ErrorMessage})"
                            : "(No GameObjects in scene)";
                        UpdateOrReplaceSinglePlaceholder(sceneRootNode, message);
                        sceneRootNode.IsSceneLoaded = true;
                        TrackAndEnforceHydratedLazySceneCap(sceneRootNode, expansionResult.LoadedSceneFiles);
                        _host.StatusStripUpdate($"Scene '{descriptor.Name}': {expansionResult.ErrorMessage}");
                    }

                    _host.SceneHierarchy.NotifySceneNodeStateChanged();
                });
            }
            catch (OperationCanceledException)
            {
                _uiDispatcher.Post(() =>
                {
                    if (!_host.IsClosingOrClosed && !sceneRootNode.IsSceneLoaded)
                    {
                        sceneRootNode.IsSceneLoading = false;
                        UpdateOrReplaceSinglePlaceholder(sceneRootNode, SceneHierarchyBuilderService.LazyExpandPlaceholderText);
                        _host.SceneHierarchy.NotifySceneNodeStateChanged();
                    }
                });
            }
            catch (Exception ex)
            {
                _host.LogWarning($"Failed to expand lazy scene '{descriptor.Name}': {ex.Message}");
                _uiDispatcher.Post(() =>
                {
                    if (!_host.IsClosingOrClosed)
                    {
                        sceneRootNode.IsSceneLoading = false;
                        sceneRootNode.IsSceneLoaded = true;
                        UpdateOrReplaceSinglePlaceholder(sceneRootNode, $"(Failed to load: {ex.Message})");
                        _host.SceneHierarchy.NotifySceneNodeStateChanged();
                        _host.StatusStripUpdate($"Failed to load scene '{descriptor.Name}': {ex.Message}");
                    }
                });
            }
            finally
            {
                lock (_inFlightLazySceneLoadsLock)
                {
                    _inFlightLazySceneLoads.Remove(sceneRootNode);
                }

                if (gateAcquired)
                {
                    _lazySceneLoadGate.Release();
                }
            }
        }

        public async Task OnSceneHierarchyModeActivatedAsync(SceneHierarchyViewMode mode, string? currentSearchQuery)
        {
            if (_host.IsClosingOrClosed)
            {
                return;
            }

            if (mode == SceneHierarchyViewMode.Containers)
            {
                await EnsureContainersIndexBuiltAsync(forceRebuild: false);
                var query = currentSearchQuery?.Trim();
                if (!string.IsNullOrEmpty(query))
                {
                    await _host.SceneHierarchy.FilterContainersAsync(query);
                }
            }
            else
            {
                _host.SetSceneTreeItemsSourceToVisibleNodes(onlyIfChanged: false);
                _host.SceneHierarchy.UpdateModeSummaryText();
            }
        }

        public async Task RefreshActiveSceneHierarchyModeAsync(string? currentSearchQuery)
        {
            if (_host.IsClosingOrClosed)
            {
                return;
            }

            if (_host.SceneHierarchy.IsContainersMode)
            {
                await EnsureContainersIndexBuiltAsync(forceRebuild: true);
                var query = currentSearchQuery?.Trim();
                if (!string.IsNullOrEmpty(query))
                {
                    await _host.SceneHierarchy.FilterContainersAsync(query);
                }
            }
            else if (_host.AssetsManager.LazyLoading)
            {
                RefreshLazySceneHierarchyAsync(_host.LazyIndexingSessionId);
            }
            else
            {
                ApplyEagerSceneHierarchy(_host.SceneTreeNodes);
            }
        }

        public async Task EnsureContainersIndexBuiltAsync(bool forceRebuild)
        {
            if (_host.IsClosingOrClosed || _isBuildingContainersIndex)
            {
                return;
            }

            var isLazy = _host.AssetsManager.LazyLoading;
            var currentAssetCount = isLazy ? _host.AssetsManager.ProjectIndex.Count : _host.EagerExportableAssets.Count;
            var displayAll = _host.DisplayAllOption;
            var sessionId = _host.LazyIndexingSessionId;

            if (!forceRebuild
                && _host.SceneHierarchy.ContainerIndex != null
                && _containersIndexSessionId == sessionId
                && _containersIndexAssetCount == currentAssetCount
                && _containersIndexDisplayAll == displayAll
                && _containersIndexIsLazy == isLazy)
            {
                return;
            }

            if (currentAssetCount == 0)
            {
                _host.SceneHierarchy.SetContainerIndex(VirtualContainerTreeIndex.CreateEmpty());
                _containersIndexSessionId = sessionId;
                _containersIndexAssetCount = 0;
                _containersIndexDisplayAll = displayAll;
                _containersIndexIsLazy = isLazy;
                return;
            }

            _isBuildingContainersIndex = true;
            var token = GetOrCreateLazySceneHierarchyToken();
            try
            {
                var eagerSnapshot = !isLazy ? _host.EagerExportableAssets.ToList() : null;
                var builtIndex = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    return isLazy
                        ? VirtualContainerTreeIndex.BuildFromProjectIndex(
                            _host.AssetsManager.ProjectIndex,
                            includeAllTypes: displayAll,
                            exportableFilter: _host.IsLazyExportableType,
                            cancellationToken: token)
                        : VirtualContainerTreeIndex.BuildFromAssetItems(
                            eagerSnapshot,
                            cancellationToken: token);
                }, token);

                if (_host.IsClosingOrClosed || sessionId != _host.LazyIndexingSessionId || token.IsCancellationRequested)
                {
                    return;
                }

                _host.SceneHierarchy.SetContainerIndex(builtIndex);
                _containersIndexSessionId = sessionId;
                _containersIndexAssetCount = currentAssetCount;
                _containersIndexDisplayAll = displayAll;
                _containersIndexIsLazy = isLazy;
                _host.SceneHierarchy.CanRefresh = true;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _host.LogWarning($"Failed to build Containers virtual tree: {ex.Message}");
                _host.StatusStripUpdate($"Failed to build Containers tree: {ex.Message}");
            }
            finally
            {
                _isBuildingContainersIndex = false;
            }
        }

        public async Task ExportSelectedSceneFromHierarchyAsync(GameObjectNode? selectedNode)
        {
            if (_host.IsClosingOrClosed)
            {
                return;
            }

            var targetNode = ResolveTargetSceneNodeForExport(selectedNode);
            await _host.ExportSceneGlbAsync(targetNode);
        }

        public async Task ExportSelectedSceneUnityProjectFromHierarchyAsync(GameObjectNode? selectedNode)
        {
            if (_host.IsClosingOrClosed)
            {
                return;
            }

            var targetNode = ResolveTargetSceneNodeForExport(selectedNode);
            await _host.ExportSceneToUnityProjectAsync(targetNode);
        }

        public async Task ExportSelectedSceneUnityPackageFromHierarchyAsync(GameObjectNode? selectedNode)
        {
            if (_host.IsClosingOrClosed)
            {
                return;
            }

            var targetNode = ResolveTargetSceneNodeForExport(selectedNode);
            await _host.ExportSceneToUnityPackageAsync(targetNode);
        }

        public GameObjectNode? ResolveTargetSceneNodeForExport(GameObjectNode? selectedNode)
        {
            var targetNode = selectedNode
                ?? _host.SelectedSceneTreeNode
                ?? _host.SceneHierarchy.SelectedNode;
            while (targetNode != null && targetNode.IsPlaceholder)
            {
                targetNode = targetNode.Parent;
            }

            if (targetNode != null && !ReferenceEquals(_host.SelectedSceneTreeNode, targetNode))
            {
                _host.SelectSceneTreeNode(targetNode);
            }

            return targetNode;
        }

        public async Task ExportSelectedSubtreeGlbWithLazySupportAsync()
        {
            if (_host.IsClosingOrClosed)
            {
                return;
            }

            // Prefer checked checkboxes in Scene Hierarchy so selecting multiple models (e.g. character + weapon)
            // exports ALL checked objects together; fall back to the highlighted tree item if none are checked.
            var checkedNodes = _host.GetSelectedParentNodes();
            if (checkedNodes.Count > 1)
            {
                _host.StatusStripUpdate($"Hydrating {checkedNodes.Count} selected objects for .glb export...");
                var hydratedCheckedRoots = await Task.Run(() => _host.HydrateSelectedGameObjectNodesForExport(checkedNodes));
                if (_host.IsClosingOrClosed)
                {
                    return;
                }

                if (hydratedCheckedRoots.Count == 0)
                {
                    _host.StatusStripUpdate("Selected nodes contain no GameObjects to export.");
                    return;
                }

                await _host.ExportSelectedSubtreeGlbAsync(hydratedCheckedRoots, checkedNodes[0]);
                return;
            }

            GameObjectNode? selectedNode = checkedNodes.Count == 1
                ? checkedNodes[0]
                : (_host.SelectedSceneTreeNode ?? _host.SceneHierarchy.SelectedNode);
            while (selectedNode != null && selectedNode.IsPlaceholder)
            {
                selectedNode = selectedNode.Parent;
            }

            // Full lazy scene root: route directly to unified scene export without expanding 49k+ UI nodes.
            if (selectedNode != null && selectedNode.GameObject == null && selectedNode.IsLazySceneRoot)
            {
                await _host.ExportSceneGlbAsync(selectedNode);
                return;
            }

            List<GameObject>? hydratedRoots = null;
            if (selectedNode != null)
            {
                var sceneRoot = SceneGlbExportService.FindSceneRootNode(selectedNode);
                if (sceneRoot.IsLazySceneRoot && !sceneRoot.IsSceneLoaded)
                {
                    sceneRoot.IsExpanded = true;
                    await ExpandLazySceneNodeAsync(sceneRoot);
                    if (_host.IsClosingOrClosed)
                    {
                        return;
                    }
                }

                if (_host.NodeSubtreeHasUnhydratedCachedNodes(selectedNode)
                    || (selectedNode.GameObject == null && SceneGlbExportService.CollectRootGameObjectsFromSceneNode(selectedNode).Count == 0))
                {
                    var nodeToHydrate = selectedNode;
                    _host.StatusStripUpdate($"Hydrating '{nodeToHydrate.Name}' for scene export...");
                    hydratedRoots = await Task.Run(() => _host.HydrateSceneNodeForExport(nodeToHydrate));
                    if (_host.IsClosingOrClosed)
                    {
                        return;
                    }
                }
            }

            await _host.ExportSelectedSubtreeGlbAsync(hydratedRoots, selectedNode);
        }

        public void HandleSceneTreeSelectionChanged(GameObjectNode? selectedNode)
        {
            _host.SceneHierarchy.SelectedNode = selectedNode;

            if (selectedNode == null || selectedNode.IsPlaceholder)
            {
                if (_host.PreviewSession.IsGameObjectInspectorVisible)
                {
                    _host.PreviewSession.ClearGameObjectInspector();
                }
                return;
            }

            if (_host.AssetsManager.LazyLoading)
            {
                var selectedSceneRoot = SceneGlbExportService.FindSceneRootNode(selectedNode);
                if (selectedSceneRoot.IsLazySceneRoot && selectedSceneRoot.IsSceneLoaded)
                {
                    _hydratedLazySceneLru.Touch(selectedSceneRoot);
                }
            }

            if (selectedNode.IsLazySceneRoot && !selectedNode.IsSceneLoaded)
            {
                var hint = selectedNode.IsSceneLoading
                    ? $"Loading scene '{selectedNode.Name}'..."
                    : $"Scene '{selectedNode.Name}' {selectedNode.Subtitle} — expand to load hierarchy on demand.";
                _host.StatusStripUpdate(hint);
                if (!_host.EnablePreviewOption)
                {
                    return;
                }
            }

            if (!_host.EnablePreviewOption)
            {
                if (!_host.Scene3DPreview.IsSceneModeActive && !_host.Scene3DPreview.IsLoading)
                {
                    _host.OnWorkspaceTabsSceneHierarchyNodeSelected(selectedNode);
                }
                return;
            }

            _host.InspectSceneHierarchyNode(selectedNode);
        }

        public void HandleContainersTreeSelectionChanged(ContainerTreeNode? selectedNode)
        {
            _host.SceneHierarchy.SelectedContainerNode = selectedNode;

            if (selectedNode == null || selectedNode.IsPlaceholder)
            {
                return;
            }

            if (selectedNode.IsLoadMoreNode)
            {
                if (_host.SceneHierarchy.PreferAsyncContainerMaterialization)
                {
                    AsyncTaskObserver.Observe(
                        _host.SceneHierarchy.TryLoadMoreContainerNodesAsync(selectedNode),
                        "load-more-container-nodes");
                }
                else
                {
                    _host.SceneHierarchy.TryLoadMoreContainerNodes(selectedNode);
                }
                return;
            }

            if (selectedNode.IsFolder)
            {
                var assetWord = selectedNode.TotalAssetCount == 1 ? "asset" : "assets";
                _host.StatusStripUpdate(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Container: {selectedNode.FullPath} ({selectedNode.TotalAssetCount:N0} {assetWord})"));
                return;
            }

            PreviewContainerLeafAsset(selectedNode);
        }

        public void PreviewContainerLeafAsset(ContainerTreeNode node)
        {
            if (_host.IsClosingOrClosed || !node.IsAssetLeaf)
            {
                return;
            }

            _host.PrioritizeUserInteraction();
            _host.PreviewSession.ClearGameObjectInspector();

            // First try selecting the matching row in AssetListDataGrid (without switching LeftTabControl!)
            // so Preview, Dump, References, Script, and Navigation History all synchronize seamlessly.
            var existingListItem = TryLocateExistingAssetItemForContainerNode(node);
            if (existingListItem != null)
            {
                _host.SelectAssetListItemAndEnsurePreview(existingListItem);
                _host.StatusStripUpdate($"Container asset: {node.FullPath} [{node.TypeBadge}]");
                return;
            }

            // Fallback when the asset is currently filtered out of AssetListDataGrid (or DisplayAll is off):
            // materialize a lightweight AssetItem and preview it directly in the Preview panel.
            var directItem = MaterializeAssetItemForContainerNode(node);
            if (directItem == null)
            {
                _host.StatusStripUpdate($"Could not resolve container asset '{node.Name}'.");
                return;
            }

            if (!_host.EnablePreviewOption)
            {
                _host.StatusStripUpdate($"Selected {directItem.DisplayType}: {directItem.Name} (preview disabled)");
                return;
            }

            var requestId = Interlocked.Increment(ref _containerPreviewRequestId);
            var uniqueId = directItem.Handle != null ? directItem.Handle.UniqueID : directItem.UniqueID;
            if (!string.Equals(_host.CurrentlySelectedUniqueId, uniqueId, StringComparison.Ordinal))
            {
                _host.PreviewSession.ShaderPreview.Clear();
            }
            _host.CurrentlySelectedUniqueId = uniqueId;
            _host.CancelPendingPreview();
            _host.ActivateRightPreviewTabSuppressingSelectionPreview();

            _host.StatusStripUpdate($"Loading container asset: {directItem.Name}...");
            AsyncTaskObserver.Observe(
                Task.Run(() =>
                {
                    try
                    {
                        var resolved = _host.ResolveAssetForPreview(directItem);
                        _uiDispatcher.Post(() =>
                        {
                            if (_host.IsClosingOrClosed
                                || requestId != Volatile.Read(ref _containerPreviewRequestId)
                                || !ReferenceEquals(_host.SelectedContainerTreeNode, node))
                            {
                                return;
                            }

                            _host.PreviewResolvedAsset(directItem, resolved);
                            _host.StatusStripUpdate($"Container asset: {node.FullPath} [{node.TypeBadge}]");
                        });
                    }
                    catch (Exception ex)
                    {
                        _host.LogWarning($"Failed to preview container asset '{node.Name}': {ex.Message}");
                        _uiDispatcher.Post(() =>
                        {
                            if (!_host.IsClosingOrClosed && requestId == Volatile.Read(ref _containerPreviewRequestId))
                            {
                                _host.StatusStripUpdate($"Preview error: {ex.Message}");
                            }
                        });
                    }
                }),
                "container-asset-preview");
        }

        public AssetItem? TryLocateExistingAssetItemForContainerNode(ContainerTreeNode node)
        {
            if (node.EagerAssetItem != null && _host.EagerVisibleAssets.Contains(node.EagerAssetItem))
            {
                return node.EagerAssetItem;
            }

            if (_host.IsArenaAssetListMode && node.ArenaIndex >= 0)
            {
                var row = _host.AssetList.LocateVisibleArenaRowByArenaIndex(node.ArenaIndex);
                if (row >= 0 && row < _host.VisibleAssetItems.Count)
                {
                    return _host.VisibleAssetItems[row];
                }
            }

            return null;
        }

        public AssetItem? MaterializeAssetItemForContainerNode(ContainerTreeNode node)
        {
            if (node.EagerAssetItem != null)
            {
                return node.EagerAssetItem;
            }

            if (node.ArenaIndex >= 0 && node.ArenaIndex < _host.AssetsManager.ProjectIndex.Count)
            {
                var handle = _host.AssetsManager.ProjectIndex.MaterializeHandle(node.ArenaIndex);
                return new AssetItem(handle, node.ArenaIndex);
            }

            if (node.Handle != null)
            {
                return new AssetItem(node.Handle);
            }

            if (!string.IsNullOrWhiteSpace(node.UniqueId))
            {
                var handle = _host.AssetsManager.ProjectIndex.GetHandle(node.UniqueId);
                if (handle != null)
                {
                    return new AssetItem(handle);
                }
            }

            return null;
        }

        public async Task ShowContainerLeafInAssetListAsync(ContainerTreeNode? node)
        {
            if (_host.IsClosingOrClosed || node == null || !node.IsAssetLeaf)
            {
                return;
            }

            var reference = CreateContainerReference(node);
            await _host.NavigateToReferencedAssetAsync(reference);
        }

        public async Task CopyContainerNodePathAsync(ContainerTreeNode? node)
        {
            if (_host.IsClosingOrClosed || node == null || string.IsNullOrWhiteSpace(node.FullPath))
            {
                return;
            }

            if (await _host.DialogService.CopyTextToClipboardAsync(node.FullPath))
            {
                _host.StatusStripUpdate($"Copied container path: {node.FullPath}");
            }
        }

        public async Task ExportContainerLeafAssetAsync(ContainerTreeNode? node)
        {
            if (_host.IsClosingOrClosed || node == null || !node.IsAssetLeaf)
            {
                return;
            }

            var item = TryLocateExistingAssetItemForContainerNode(node) ?? MaterializeAssetItemForContainerNode(node);
            if (item == null)
            {
                _host.StatusStripUpdate($"Could not resolve container asset '{node.Name}' for export.");
                return;
            }

            await _host.ExportAssetsConvertAsync(new List<AssetItem> { item });
        }

        public void StartInspectSceneHierarchyNode(
            GameObjectNode node,
            Action<long, GameObjectInspectorSnapshot> applyOnUiThread)
        {
            ArgumentNullException.ThrowIfNull(node);
            ArgumentNullException.ThrowIfNull(applyOnUiThread);

            _host.PrioritizeUserInteraction();
            var token = _host.PreviewSession.BeginGameObjectInspectorRequest(out var requestId);
            var scanResultSnapshot = _host.CurrentScanResult;
            var folderPath = _host.GetCurrentCacheFolderPath();

            var refreshTask = Task.Run(() =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    // Transparently hydrate lightweight SQLite-cached GameObjectNode on demand when clicked.
                    if (node.GameObject == null && node.CachedGameObjectPathId != 0)
                    {
                        var hydratedGo = SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
                            _host.AssetsManager,
                            node,
                            resolveSourcePathByFileName: _host.ResolveSceneDependencyDiskPath,
                            beforeLoadFile: _host.RemovePendingFileFromProgressiveQueue,
                            cancellationToken: token);
                        if (hydratedGo?.assetsFile != null)
                        {
                            var hydratedSceneRoot = SceneGlbExportService.FindSceneRootNode(node);
                            if (hydratedSceneRoot.IsLazySceneRoot && hydratedSceneRoot.IsSceneLoaded)
                            {
                                _hydratedLazySceneLru.AttachFiles(hydratedSceneRoot, new[] { hydratedGo.assetsFile });
                            }
                        }
                    }

                    Dictionary<string, AssetReferenceItem>? semanticLookup = null;
                    if (node.GameObject != null)
                    {
                        semanticLookup = _host.BuildSemanticOutgoingLookupBackground(
                            node.GameObject.assetsFile,
                            node.GameObject.m_PathID,
                            scanResultSnapshot,
                            folderPath);
                    }

                    var snapshot = GameObjectInspectorService.BuildFromNode(
                        node,
                        pptrResolver: (srcFile, fileId, pathId, fallbackType, relation) =>
                            _host.ResolvePPtrMetadataForInspector(srcFile, fileId, pathId, fallbackType, relation, semanticLookup),
                        projectIndex: _host.AssetsManager.ProjectIndex,
                        cancellationToken: token);

                    token.ThrowIfCancellationRequested();

                    _uiDispatcher.Post(() =>
                    {
                        var isSelectedTreeNode = ReferenceEquals(_host.SelectedSceneTreeNode, node);
                        var isSelectedNonResidentMatch =
                            ReferenceEquals(_host.SceneHierarchy.SelectedNode, node)
                            && ReferenceEquals(_host.SceneHierarchy.CurrentMatchNode, node)
                            && !_host.SceneHierarchy.ContainsVisibleNode(node);
                        if (_host.IsClosingOrClosed
                            || !_host.PreviewSession.IsGameObjectInspectorRequestCurrent(requestId, token)
                            || (!isSelectedTreeNode && !isSelectedNonResidentMatch))
                        {
                            return;
                        }

                        applyOnUiThread(requestId, snapshot);
                    });
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _host.LogWarning($"Failed to inspect scene node '{node.Name}': {ex.Message}");
                    _uiDispatcher.Post(() =>
                    {
                        if (!_host.IsClosingOrClosed && _host.PreviewSession.IsGameObjectInspectorRequestCurrent(requestId, token))
                        {
                            _host.PreviewSession.IsGameObjectInspectorLoading = false;
                            _host.StatusStripUpdate($"GameObject inspection error: {ex.Message}");
                        }
                    });
                }
            }, token);
            AsyncTaskObserver.Observe(refreshTask, "inspect-scene-hierarchy-node");
        }

        public void ExecuteGoToSceneHierarchy(AssetItem? item)
        {
            if (!_host.SceneHierarchy.TryNavigateToAssetNode(item))
            {
                _host.StatusStripUpdate(_host.SceneHierarchy.SearchStatusText);
                return;
            }

            _host.SceneHierarchy.SetActiveMode(SceneHierarchyViewMode.Scenes);
            _host.ActivateLeftSceneHierarchyTab();
            _host.SelectSceneTreeNode(_host.SceneHierarchy.SelectedNode, scrollIntoView: true, focus: true);
        }

        public void TrackAndEnforceHydratedLazySceneCap(GameObjectNode sceneRootNode, IReadOnlyList<SerializedFile>? loadedFiles)
        {
            if (!_host.AssetsManager.LazyLoading || sceneRootNode == null || !sceneRootNode.IsLazySceneRoot)
            {
                return;
            }

            var associatedFiles = CollectLoadedSerializedFilesForDescriptor(sceneRootNode.LazyScene, loadedFiles);
            _hydratedLazySceneLru.RecordHydrated(sceneRootNode, associatedFiles);

            if (_hydratedLazySceneLru.Count <= _hydratedLazySceneLru.MaxHydratedScenes)
            {
                return;
            }

            var protectedFiles = BuildProtectedSceneHierarchyFileNames();
            var protectedRoot = GetSelectedSceneRootForProtection();
            var activePreviewTitle = _host.Scene3DPreview.IsSceneModeActive || _host.Scene3DPreview.IsLoading
                ? (_host.Scene3DPreview.CurrentSnapshot?.SceneTitle ?? _host.Scene3DShaderSnapshot?.SceneTitle)
                : null;

            bool IsSceneProtected(GameObjectNode candidateRoot)
            {
                if (ReferenceEquals(candidateRoot, sceneRootNode) || ReferenceEquals(candidateRoot, protectedRoot))
                {
                    return true;
                }

                lock (_inFlightLazySceneLoadsLock)
                {
                    if (_inFlightLazySceneLoads.ContainsKey(candidateRoot))
                    {
                        return true;
                    }
                }

                var desc = candidateRoot.LazyScene;
                if (desc != null)
                {
                    if (!string.IsNullOrWhiteSpace(activePreviewTitle)
                        && string.Equals(desc.Name, activePreviewTitle, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (!string.IsNullOrWhiteSpace(desc.SerializedFileName)
                        && protectedFiles.Contains(desc.SerializedFileName))
                    {
                        return true;
                    }
                }

                return false;
            }

            var evicted = _hydratedLazySceneLru.EvictExcess(IsSceneProtected, out var filesHeldByKeptScenes);
            if (evicted.Count == 0)
            {
                return;
            }

            // Enrich evicted scene entries with any SerializedFiles hydrated lazily after initial SQLite expansion.
            var enrichedEvicted = new List<HydratedLazySceneLru.EvictedLazyScene>(evicted.Count);
            for (int i = 0; i < evicted.Count; i++)
            {
                var entry = evicted[i];
                _host.SceneHierarchy.PrepareLazySceneDehydration(entry.SceneRoot);
                var allFiles = CollectLoadedSerializedFilesForDescriptor(entry.SceneRoot.LazyScene, entry.AssociatedFiles);
                enrichedEvicted.Add(new HydratedLazySceneLru.EvictedLazyScene(entry.SceneRoot, allFiles));
            }

            bool IsFileProtected(SerializedFile sf)
            {
                if (!string.IsNullOrWhiteSpace(sf.fileName) && protectedFiles.Contains(sf.fileName))
                {
                    return true;
                }

                return _host.IsFilePinnedByCurrentPreview(sf);
            }

            HydratedLazySceneLru.DehydrateEvictedScenes(
                enrichedEvicted,
                _host.AssetsManager,
                filesHeldByKeptScenes,
                IsFileProtected,
                onNodeDehydrated: root =>
                {
                    _host.SceneTreeNodes.Remove(root);
                    _host.SceneHierarchy.NotifyLazySceneDehydrated(root);
                });
        }

        private string? GetCachedSearchFolderSignature(string? cacheFolder)
        {
            var scanResult = _host.CurrentScanResult;
            if (scanResult == null || string.IsNullOrWhiteSpace(cacheFolder) || !Directory.Exists(cacheFolder))
            {
                return null;
            }

            var scanFileCount = scanResult.Files.Count;
            var sessionId = _host.LazyIndexingSessionId;
            var indexCount = _host.AssetsManager.ProjectIndex.Count;
            lock (_searchCacheSignatureLock)
            {
                if (ReferenceEquals(_cachedSearchScanResult, scanResult)
                    && string.Equals(_cachedSearchCacheFolder, cacheFolder, StringComparison.OrdinalIgnoreCase)
                    && _cachedSearchScanFileCount == scanFileCount
                    && _cachedSearchSessionId == sessionId
                    && _cachedSearchIndexCount == indexCount
                    && _cachedSearchFolderSignature != null)
                {
                    return _cachedSearchFolderSignature;
                }

                var sig = _host.SqliteCache.GetFolderSignature(scanResult);
                _cachedSearchCacheFolder = cacheFolder;
                _cachedSearchScanResult = scanResult;
                _cachedSearchScanFileCount = scanFileCount;
                _cachedSearchSessionId = sessionId;
                _cachedSearchIndexCount = indexCount;
                _cachedSearchFolderSignature = sig;
                return sig;
            }
        }

        private IReadOnlyList<NonResidentSceneSearchMatch> ResolveNonResidentSceneSearchMatches(
            GameObjectNode sceneRoot,
            string query,
            CancellationToken cancellationToken)
        {
            if (_host.IsClosingOrClosed
                || _host.IsReturningToProjectManager
                || !_host.AssetsManager.LazyLoading
                || sceneRoot?.LazyScene == null
                || string.IsNullOrWhiteSpace(query))
            {
                return Array.Empty<NonResidentSceneSearchMatch>();
            }

            cancellationToken.ThrowIfCancellationRequested();
            var descriptor = sceneRoot.LazyScene;
            var cacheFolder = _host.GetCurrentCacheFolderPath();
            var cacheSignature = GetCachedSearchFolderSignature(cacheFolder);
            if (!string.IsNullOrWhiteSpace(cacheFolder) && !string.IsNullOrWhiteSpace(cacheSignature))
            {
                var sceneCacheKey = SQLiteProjectIndexCache.BuildSceneCacheKey(descriptor);
                if (_host.SqliteCache.TryLoadCachedSceneHierarchy(cacheFolder, cacheSignature, sceneCacheKey, out var cached)
                    && cached != null
                    && cached.RootChildren.Count > 0)
                {
                    return SceneTreeSearch.FindMatchesInCachedHierarchy(sceneRoot, cached.RootChildren, query, cancellationToken);
                }
            }

            // Fallback to persistent AssetList / ProjectIndex metadata without bundle I/O or GPU loading.
            var arena = _host.AssetsManager.ProjectIndex.Arena;
            if (arena.Count == 0)
            {
                return Array.Empty<NonResidentSceneSearchMatch>();
            }

            var candidateFiles = new List<string>(1 + (descriptor.CompanionStageFiles?.Count ?? 0));
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(descriptor.SerializedFileName) && seenFiles.Add(descriptor.SerializedFileName))
            {
                candidateFiles.Add(descriptor.SerializedFileName);
            }
            if (descriptor.CompanionStageFiles != null)
            {
                for (var i = 0; i < descriptor.CompanionStageFiles.Count; i++)
                {
                    var compName = descriptor.CompanionStageFiles[i].SerializedFileName;
                    if (!string.IsNullOrWhiteSpace(compName) && seenFiles.Add(compName))
                    {
                        candidateFiles.Add(compName);
                    }
                }
            }

            if (candidateFiles.Count == 0)
            {
                return Array.Empty<NonResidentSceneSearchMatch>();
            }

            var sceneName = sceneRoot.Name ?? string.Empty;
            List<NonResidentSceneSearchMatch>? matches = null;
            var seenPathIds = new HashSet<(string FileName, long PathId)>(SceneNodeKeyComparer.Instance);
            for (var f = 0; f < candidateFiles.Count; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sfName = candidateFiles[f];
                var indices = arena.GetIndicesForFile(sfName, GameObjectTypeFilter, int.MaxValue);
                for (var i = 0; i < indices.Length; i++)
                {
                    if ((i & 1023) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var idx = indices[i];
                    var name = arena.GetName(idx);
                    if (string.IsNullOrEmpty(name) || !name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var pathId = arena.GetPathId(idx);
                    var resolvedFileName = arena.GetSerializedFileName(idx);
                    if (!seenPathIds.Add((resolvedFileName, pathId)))
                    {
                        continue;
                    }

                    var detached = new GameObjectNode
                    {
                        Name = name,
                        Subtitle = $"[{sceneName} • index]",
                        LazyScene = descriptor,
                        CachedGameObjectPathId = pathId,
                        CachedSerializedFileName = resolvedFileName
                    };

                    matches ??= new List<NonResidentSceneSearchMatch>();
                    matches.Add(new NonResidentSceneSearchMatch(
                        sceneRoot,
                        detached,
                        string.IsNullOrEmpty(sceneName) ? name : $"{sceneName}/{name}",
                        FromSqliteCache: false));
                }
            }

            return matches ?? (IReadOnlyList<NonResidentSceneSearchMatch>)Array.Empty<NonResidentSceneSearchMatch>();
        }

        private async Task<GameObjectNode?> HydrateLightweightCachedSceneForMatchAsync(
            NonResidentSceneSearchMatch match,
            CancellationToken cancellationToken)
        {
            if (_host.IsClosingOrClosed
                || _host.IsReturningToProjectManager
                || match?.SceneRoot?.LazyScene == null
                || match.MatchNode == null)
            {
                return null;
            }

            var sceneRoot = match.SceneRoot;
            var descriptor = sceneRoot.LazyScene;
            var targetPathId = match.MatchNode.GameObject?.m_PathID ?? match.MatchNode.CachedGameObjectPathId;
            var targetFileName = match.MatchNode.GameObject?.assetsFile?.fileName
                ?? match.MatchNode.CachedSerializedFileName
                ?? descriptor.SerializedFileName
                ?? string.Empty;

            if (!SceneTreeSearch.IsNonResidentLazySceneRoot(sceneRoot))
            {
                return FindLiveNodeInSubtree(sceneRoot, targetFileName, targetPathId, match.MatchNode.Name);
            }

            var cacheFolder = _host.GetCurrentCacheFolderPath();
            var cacheSignature = GetCachedSearchFolderSignature(cacheFolder);
            if (string.IsNullOrWhiteSpace(cacheFolder) || string.IsNullOrWhiteSpace(cacheSignature))
            {
                return null;
            }

            var sessionId = _host.LazyIndexingSessionId;
            var sceneCacheKey = SQLiteProjectIndexCache.BuildSceneCacheKey(descriptor);
            var cached = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return _host.SqliteCache.TryLoadCachedSceneHierarchy(cacheFolder, cacheSignature, sceneCacheKey, out var data)
                    ? data
                    : null;
            }, cancellationToken).ConfigureAwait(false);

            if (cached == null || cached.RootChildren.Count == 0 || cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            GameObjectNode? resolvedNode = null;
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (_host.IsClosingOrClosed
                    || _host.IsReturningToProjectManager
                    || sessionId != _host.LazyIndexingSessionId
                    || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                if (!SceneTreeSearch.IsNonResidentLazySceneRoot(sceneRoot))
                {
                    resolvedNode = FindLiveNodeInSubtree(sceneRoot, targetFileName, targetPathId, match.MatchNode.Name);
                    return;
                }

                using (_host.SceneHierarchy.SuppressSearchInvalidationScope())
                {
                    sceneRoot.ReplaceChildren(cached.RootChildren);
                    sceneRoot.IsSceneLoading = false;
                    sceneRoot.IsSceneLoaded = true;

                    var goLabel = cached.TotalGameObjects == 1 ? "object" : "objects";
                    var rendLabel = cached.RendererCount == 1 ? "renderer" : "renderers";
                    var companionPart = cached.CompanionAttachmentCount > 0
                        ? string.Create(CultureInfo.InvariantCulture, $" +{cached.CompanionAttachmentCount:N0} preset(s)")
                        : string.Empty;
                    sceneRoot.Subtitle = string.Create(
                        CultureInfo.InvariantCulture,
                        $"({cached.TotalGameObjects:N0} {goLabel}, {cached.RendererCount:N0} {rendLabel}{companionPart} [cached])");

                    if (!_host.SceneTreeNodes.Contains(sceneRoot))
                    {
                        _host.SceneTreeNodes.Add(sceneRoot);
                    }

                    var liveNodesByKey = BuildLiveNodeKeyMap(cached.RootChildren, descriptor.SerializedFileName);
                    _host.SceneHierarchy.RemapMatchesForHydratedScene(sceneRoot, liveNodesByKey);

                    if (targetPathId != 0 && liveNodesByKey.TryGetValue((targetFileName, targetPathId), out var exactMatch))
                    {
                        resolvedNode = exactMatch;
                    }
                    else
                    {
                        resolvedNode = FindLiveNodeInSubtree(sceneRoot, targetFileName, targetPathId, match.MatchNode.Name);
                    }

                    TrackAndEnforceHydratedLazySceneCap(sceneRoot, Array.Empty<SerializedFile>());
                }

                _host.SceneHierarchy.NotifySceneNodeStateChanged();
            });

            return resolvedNode;
        }

        private void HandleNonResidentMatchSelected(GameObjectNode matchNode, NonResidentSceneSearchMatch info)
        {
            if (_host.IsClosingOrClosed || matchNode == null || info?.SceneRoot == null)
            {
                return;
            }

            if (!_host.EnablePreviewOption)
            {
                _host.OnWorkspaceTabsSceneHierarchyNodeSelected(matchNode);
                return;
            }

            _host.InspectSceneHierarchyNode(matchNode, updateWorkspaceTab: true);
        }

        private static Dictionary<(string FileName, long PathId), GameObjectNode> BuildLiveNodeKeyMap(
            IReadOnlyList<GameObjectNode> roots,
            string? defaultFileName)
        {
            var map = new Dictionary<(string FileName, long PathId), GameObjectNode>(SceneNodeKeyComparer.Instance);
            var stack = new Stack<GameObjectNode>(Math.Min(roots.Count, 256));
            for (var r = roots.Count - 1; r >= 0; r--)
            {
                if (roots[r] != null && !roots[r].IsPlaceholder)
                {
                    stack.Push(roots[r]);
                }
            }

            while (stack.Count > 0)
            {
                var node = stack.Pop();
                var pathId = node.GameObject?.m_PathID ?? node.CachedGameObjectPathId;
                if (pathId != 0)
                {
                    var fileName = node.GameObject?.assetsFile?.fileName
                        ?? node.CachedSerializedFileName
                        ?? defaultFileName
                        ?? string.Empty;
                    map.TryAdd((fileName, pathId), node);
                }

                var children = node.Children;
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    var child = children[i];
                    if (child != null && !child.IsPlaceholder)
                    {
                        stack.Push(child);
                    }
                }
            }

            return map;
        }

        private static GameObjectNode? FindLiveNodeInSubtree(
            GameObjectNode sceneRoot,
            string targetFileName,
            long targetPathId,
            string? targetName)
        {
            GameObjectNode? nameFallback = null;
            var stack = new Stack<GameObjectNode>();
            var children = sceneRoot.Children;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                var child = children[i];
                if (child != null && !child.IsPlaceholder)
                {
                    stack.Push(child);
                }
            }

            while (stack.Count > 0)
            {
                var node = stack.Pop();
                var pathId = node.GameObject?.m_PathID ?? node.CachedGameObjectPathId;
                var fileName = node.GameObject?.assetsFile?.fileName
                    ?? node.CachedSerializedFileName
                    ?? sceneRoot.LazyScene?.SerializedFileName
                    ?? string.Empty;

                if (targetPathId != 0
                    && pathId == targetPathId
                    && (string.IsNullOrEmpty(targetFileName)
                        || string.Equals(fileName, targetFileName, StringComparison.OrdinalIgnoreCase)))
                {
                    return node;
                }

                if (nameFallback == null
                    && !string.IsNullOrEmpty(targetName)
                    && string.Equals(node.Name, targetName, StringComparison.Ordinal))
                {
                    nameFallback = node;
                }

                var nodeChildren = node.Children;
                for (var i = nodeChildren.Count - 1; i >= 0; i--)
                {
                    var child = nodeChildren[i];
                    if (child != null && !child.IsPlaceholder)
                    {
                        stack.Push(child);
                    }
                }
            }

            return nameFallback;
        }

        private sealed class SceneNodeKeyComparer : IEqualityComparer<(string FileName, long PathId)>
        {
            public static readonly SceneNodeKeyComparer Instance = new();

            public bool Equals((string FileName, long PathId) x, (string FileName, long PathId) y) =>
                x.PathId == y.PathId && string.Equals(x.FileName, y.FileName, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode((string FileName, long PathId) obj) =>
                HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FileName ?? string.Empty), obj.PathId);
        }

        private GameObjectNode? GetSelectedSceneRootForProtection()
        {
            var selected = _host.SelectedSceneTreeNode ?? _host.SceneHierarchy.SelectedNode;
            while (selected != null && selected.IsPlaceholder)
            {
                selected = selected.Parent;
            }

            return selected != null ? SceneGlbExportService.FindSceneRootNode(selected) : null;
        }

        private HashSet<string> BuildProtectedSceneHierarchyFileNames()
        {
            var protectedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectSnapshotFileNames(_host.Scene3DPreview.CurrentSnapshot, protectedFileNames);
            CollectSnapshotFileNames(_host.Scene3DShaderSnapshot, protectedFileNames);
            return protectedFileNames;
        }

        public static void CollectSnapshotFileNames(Scene3DPreviewSnapshot? snapshot, HashSet<string> target)
        {
            if (snapshot == null)
            {
                return;
            }

            var meshes = snapshot.UniqueMeshes;
            for (int i = 0; i < meshes.Count; i++)
            {
                var fileName = meshes[i]?.MeshSourceFileName;
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    target.Add(fileName);
                }
            }

            var textures = snapshot.UniqueTextures;
            for (int i = 0; i < textures.Count; i++)
            {
                var uniqueId = textures[i]?.AssetUniqueId;
                if (!string.IsNullOrWhiteSpace(uniqueId))
                {
                    int hashIdx = uniqueId.IndexOf('#');
                    var fileName = hashIdx > 0 ? uniqueId.Substring(0, hashIdx) : uniqueId;
                    if (!string.IsNullOrWhiteSpace(fileName))
                    {
                        target.Add(fileName);
                    }
                }
            }

            var items = snapshot.Items;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null) continue;
                if (!string.IsNullOrWhiteSpace(item.SourceFileName))
                {
                    target.Add(item.SourceFileName);
                }
                if (!string.IsNullOrWhiteSpace(item.MaterialSourceFileName))
                {
                    target.Add(item.MaterialSourceFileName);
                }
                if (!string.IsNullOrWhiteSpace(item.MeshSourceFileName))
                {
                    target.Add(item.MeshSourceFileName);
                }
            }
        }

        public List<SerializedFile> CollectLoadedSerializedFilesForDescriptor(
            LazySceneDescriptor? descriptor,
            IReadOnlyList<SerializedFile>? explicitFiles)
        {
            var result = new List<SerializedFile>(4);
            var seen = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);

            if (explicitFiles != null)
            {
                for (int i = 0; i < explicitFiles.Count; i++)
                {
                    var sf = explicitFiles[i];
                    if (sf != null && seen.Add(sf))
                    {
                        result.Add(sf);
                    }
                }
            }

            if (descriptor == null)
            {
                return result;
            }

            var expectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(descriptor.SerializedFileName))
            {
                expectedNames.Add(descriptor.SerializedFileName);
            }
            if (descriptor.CompanionStageFiles != null)
            {
                for (int i = 0; i < descriptor.CompanionStageFiles.Count; i++)
                {
                    var compName = descriptor.CompanionStageFiles[i].SerializedFileName;
                    if (!string.IsNullOrWhiteSpace(compName))
                    {
                        expectedNames.Add(compName);
                    }
                }
            }

            SerializedFile[] loadedSnapshot;
            lock (_host.AssetsManager.loadLock)
            {
                loadedSnapshot = _host.AssetsManager.assetsFileList.ToArray();
            }

            for (int i = 0; i < loadedSnapshot.Length; i++)
            {
                var sf = loadedSnapshot[i];
                if (sf == null) continue;

                bool matched = (!string.IsNullOrWhiteSpace(sf.fileName) && expectedNames.Contains(sf.fileName))
                    || (!string.IsNullOrWhiteSpace(descriptor.OriginalPath)
                        && (string.Equals(sf.originalPath, descriptor.OriginalPath, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(sf.fullName, descriptor.OriginalPath, StringComparison.OrdinalIgnoreCase)));

                if (matched && seen.Add(sf))
                {
                    result.Add(sf);
                }
            }

            return result;
        }

        private static void UpdateOrReplaceSinglePlaceholder(GameObjectNode sceneRootNode, string text)
        {
            if (sceneRootNode.ChildCount == 1 && sceneRootNode.Children[0].IsPlaceholder)
            {
                sceneRootNode.Children[0].UpdatePlaceholderText(text);
                return;
            }

            sceneRootNode.ReplaceChildren(new[]
            {
                new GameObjectNode
                {
                    Name = text,
                    IsPlaceholder = true
                }
            });
        }

        public static AssetReferenceItem CreateContainerReference(ContainerTreeNode node)
        {
            ArgumentNullException.ThrowIfNull(node);
            return new AssetReferenceItem
            {
                AssetUniqueId = node.UniqueId,
                Name = node.Name,
                AssetType = node.AssetType,
                TypeName = node.TypeBadge,
                Relation = "Container",
                PathId = node.PathId,
                SerializedFileName = node.SerializedFileName,
                Direction = AssetReferenceDirection.References
            };
        }
    }
}

namespace AssetStudio.Avalonia
{
    /// <summary>
    /// Bounded LRU tracker for hydrated lazy scenes in the Scene Hierarchy tree.
    /// When the number of expanded scenes exceeds <see cref="MaxHydratedScenes"/>, the oldest
    /// non-protected scenes are dehydrated back to their lazy placeholder node and their
    /// non-shared <see cref="SerializedFile"/> materialized object caches are trimmed cleanly.
    /// </summary>
    internal sealed class HydratedLazySceneLru
    {
        internal const int DefaultMaxHydratedScenes = 3;

        internal readonly record struct EvictedLazyScene(
            GameObjectNode SceneRoot,
            IReadOnlyList<SerializedFile> AssociatedFiles);

        private sealed class Entry(GameObjectNode sceneRoot)
        {
            public GameObjectNode SceneRoot { get; } = sceneRoot;
            public HashSet<SerializedFile> AssociatedFiles { get; } = new(ReferenceEqualityComparer.Instance);
        }

        private readonly object _gate = new();
        private readonly LinkedList<Entry> _lru = new();
        private readonly Dictionary<GameObjectNode, LinkedListNode<Entry>> _entries = new(ReferenceEqualityComparer.Instance);
        private readonly int _maxHydratedScenes;

        internal HydratedLazySceneLru(int maxHydratedScenes = DefaultMaxHydratedScenes)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHydratedScenes);
            _maxHydratedScenes = maxHydratedScenes;
        }

        internal int MaxHydratedScenes => _maxHydratedScenes;

        internal int Count
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Count;
                }
            }
        }

        internal void RecordHydrated(GameObjectNode sceneRoot, IEnumerable<SerializedFile>? loadedFiles = null)
        {
            ArgumentNullException.ThrowIfNull(sceneRoot);
            lock (_gate)
            {
                if (!_entries.TryGetValue(sceneRoot, out var node))
                {
                    node = new LinkedListNode<Entry>(new Entry(sceneRoot));
                    _lru.AddFirst(node);
                    _entries.Add(sceneRoot, node);
                }
                else if (!ReferenceEquals(_lru.First, node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                }

                if (loadedFiles != null)
                {
                    foreach (var sf in loadedFiles)
                    {
                        if (sf != null)
                        {
                            node.Value.AssociatedFiles.Add(sf);
                        }
                    }
                }
            }
        }

        internal void AttachFiles(GameObjectNode sceneRoot, IEnumerable<SerializedFile>? files)
        {
            if (sceneRoot == null || files == null)
            {
                return;
            }

            RecordHydrated(sceneRoot, files);
        }

        internal void Touch(GameObjectNode sceneRoot)
        {
            if (sceneRoot == null)
            {
                return;
            }

            lock (_gate)
            {
                if (_entries.TryGetValue(sceneRoot, out var node) && !ReferenceEquals(_lru.First, node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                }
            }
        }

        internal void RetainOnly(ISet<GameObjectNode> validRoots)
        {
            ArgumentNullException.ThrowIfNull(validRoots);
            lock (_gate)
            {
                var current = _lru.First;
                while (current != null)
                {
                    var next = current.Next;
                    if (!validRoots.Contains(current.Value.SceneRoot))
                    {
                        _lru.Remove(current);
                        _entries.Remove(current.Value.SceneRoot);
                    }
                    current = next;
                }
            }
        }

        internal void Clear()
        {
            lock (_gate)
            {
                _lru.Clear();
                _entries.Clear();
            }
        }

        internal List<EvictedLazyScene> EvictExcess(
            Func<GameObjectNode, bool>? isSceneProtected,
            out HashSet<SerializedFile> filesHeldByKeptScenes)
        {
            var evicted = new List<EvictedLazyScene>();
            filesHeldByKeptScenes = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);

            lock (_gate)
            {
                var cursor = _lru.Last;
                while (_entries.Count > _maxHydratedScenes && cursor != null)
                {
                    var prev = cursor.Previous;
                    var entry = cursor.Value;
                    if (isSceneProtected == null || !isSceneProtected(entry.SceneRoot))
                    {
                        _lru.Remove(cursor);
                        _entries.Remove(entry.SceneRoot);
                        evicted.Add(new EvictedLazyScene(
                            entry.SceneRoot,
                            entry.AssociatedFiles.Count == 0
                                ? Array.Empty<SerializedFile>()
                                : entry.AssociatedFiles.ToArray()));
                    }
                    cursor = prev;
                }

                foreach (var kept in _lru)
                {
                    foreach (var sf in kept.AssociatedFiles)
                    {
                        filesHeldByKeptScenes.Add(sf);
                    }
                }
            }

            return evicted;
        }

        internal static int DehydrateEvictedScenes(
            IReadOnlyList<EvictedLazyScene> evictedScenes,
            AssetsManager? assetsManager,
            ISet<SerializedFile>? filesHeldByKeptScenes,
            Func<SerializedFile, bool>? isFileProtected = null,
            Action<GameObjectNode>? onNodeDehydrated = null)
        {
            if (evictedScenes == null || evictedScenes.Count == 0)
            {
                return 0;
            }

            var filesToTrim = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < evictedScenes.Count; i++)
            {
                var evicted = evictedScenes[i];
                var root = evicted.SceneRoot;
                if (root != null)
                {
                    root.IsSceneLoading = false;
                    root.IsSceneLoaded = false;
                    root.IsExpanded = false;
                    root.ReplaceChildren(new[]
                    {
                        new GameObjectNode
                        {
                            Name = SceneHierarchyBuilderService.LazyExpandPlaceholderText,
                            IsPlaceholder = true
                        }
                    });
                    if (root.LazyScene != null)
                    {
                        root.Subtitle = root.LazyScene.FormatStatsSubtitle();
                    }
                    onNodeDehydrated?.Invoke(root);
                }

                if (evicted.AssociatedFiles != null)
                {
                    for (int f = 0; f < evicted.AssociatedFiles.Count; f++)
                    {
                        var sf = evicted.AssociatedFiles[f];
                        if (sf != null)
                        {
                            filesToTrim.Add(sf);
                        }
                    }
                }
            }

            int trimmedFileCount = 0;
            foreach (var sf in filesToTrim)
            {
                if (filesHeldByKeptScenes != null && filesHeldByKeptScenes.Contains(sf))
                {
                    continue;
                }
                if (isFileProtected != null && isFileProtected(sf))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(sf.fileName)
                    && assetsManager?.ShouldKeepFileCallback?.Invoke(sf.fileName) == true)
                {
                    continue;
                }

                assetsManager?.ProjectIndex?.Arena?.ClearRealObjectsForSourceFile(sf);
                sf.ClearMaterializedObjects();
                trimmedFileCount++;
            }

            if (trimmedFileCount > 0)
            {
                assetsManager?.LruCache?.RemoveUnloaded();
            }

            return trimmedFileCount;
        }
    }
}
