using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services.Export;

internal sealed class SceneExportCandidateService
{
    private readonly SceneExportHostCallbacks _host;
    private readonly Func<string, string?> _resolveDependencyDiskPath;

    public SceneExportCandidateService(
        SceneExportHostCallbacks host,
        Func<string, string?> resolveDependencyDiskPath)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _resolveDependencyDiskPath = resolveDependencyDiskPath ?? throw new ArgumentNullException(nameof(resolveDependencyDiskPath));
    }

    public static bool SceneRootHasUnhydratedCachedNodes(GameObjectNode? rootNode)
    {
        if (rootNode == null)
        {
            return false;
        }

        if (rootNode.IsFromPersistentCache || (rootNode.IsLazySceneRoot && !rootNode.IsSceneLoaded))
        {
            return true;
        }

        var children = rootNode.Children;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child != null && !child.IsPlaceholder && child.IsFromPersistentCache)
            {
                return true;
            }
        }

        return false;
    }

    public static bool NodeSubtreeHasUnhydratedCachedNodes(GameObjectNode? node)
    {
        if (node == null)
        {
            return false;
        }

        if (node.IsFromPersistentCache || (node.IsLazySceneRoot && !node.IsSceneLoaded))
        {
            return true;
        }

        var stack = new Stack<GameObjectNode>();
        var rootChildren = node.Children;
        for (var i = rootChildren.Count - 1; i >= 0; i--)
        {
            var child = rootChildren[i];
            if (child != null && !child.IsPlaceholder)
            {
                stack.Push(child);
            }
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.IsFromPersistentCache)
            {
                return true;
            }

            var children = current.Children;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                var child = children[i];
                if (child != null && !child.IsPlaceholder)
                {
                    stack.Push(child);
                }
            }
        }

        return false;
    }

    public static bool SerializedFileContainsGameObjects(SerializedFile? sf)
    {
        if (sf == null)
        {
            return false;
        }

        if (sf.m_Objects != null)
        {
            for (var i = 0; i < sf.m_Objects.Count; i++)
            {
                var info = sf.m_Objects[i];
                if (info != null && info.classID == (int)ClassIDType.GameObject)
                {
                    return true;
                }
            }
        }

        return sf.Objects != null && sf.Objects.Any(static o => o is GameObject);
    }

    public static bool SerializedFileContainsRenderSettings(SerializedFile? sf)
    {
        if (sf?.m_Objects == null)
        {
            return false;
        }

        for (var i = 0; i < sf.m_Objects.Count; i++)
        {
            var info = sf.m_Objects[i];
            if (info != null && info.classID == (int)ClassIDType.RenderSettings)
            {
                return true;
            }
        }

        return false;
    }

    public static void EnsureExportableRepresentation(Scene3DRepresentationKind representationKind, string context) =>
        Scene3DRepresentationGuard.EnsureExportable(representationKind, context);

    public List<GameObject> HydrateSceneNodeForExport(
        GameObjectNode? targetNode,
        CancellationToken cancellationToken = default)
    {
        while (targetNode != null && targetNode.IsPlaceholder)
        {
            targetNode = targetNode.Parent;
        }

        if (targetNode == null)
        {
            return new List<GameObject>();
        }

        var assetsManager = _host.GetAssetsManager();
        var sceneRoot = SceneGlbExportService.FindSceneRootNode(targetNode);

        if (targetNode.GameObject == null && !targetNode.IsFromPersistentCache)
        {
            return HydrateSceneRootNode(assetsManager, targetNode, sceneRoot, cancellationToken);
        }

        if (NodeSubtreeHasUnhydratedCachedNodes(targetNode))
        {
            _ = LoadAndMaterializeSceneFilesForNode(assetsManager, targetNode, sceneRoot, cancellationToken);
            if (targetNode.IsFromPersistentCache)
            {
                SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
                    assetsManager,
                    targetNode,
                    resolveSourcePathByFileName: _resolveDependencyDiskPath,
                    beforeLoadFile: _host.RemovePendingFileFromProgressiveQueue,
                    cancellationToken: cancellationToken);
            }
        }

        if (targetNode.GameObject != null)
        {
            SceneGlbExportService.EnsureGameObjectComponentsLinked(targetNode.GameObject);
            return new List<GameObject> { targetNode.GameObject };
        }

        return new List<GameObject>();
    }

    public (List<SceneExportCandidate> Candidates, Dictionary<string, SceneCandidateBinding> Bindings) GatherAvailableSceneExportCandidates(
        GameObjectNode? preselectedSceneNode = null)
    {
        var assetsManager = _host.GetAssetsManager();
        var hierarchyRoots = CollectHierarchyRoots(out var seenHierarchyRoots);
        var activeSceneRoot = ResolveActiveSceneRoot(
            preselectedSceneNode,
            hierarchyRoots,
            out var activePreviewSourceFile,
            out var activePreviewTitle);

        if (activeSceneRoot != null && seenHierarchyRoots.Add(activeSceneRoot))
        {
            hierarchyRoots.Add(activeSceneRoot);
        }

        var cacheFolder = _host.GetCurrentCacheFolderPath();
        var indexedScenes = LoadPersistedIndexedScenes(cacheFolder);
        var discovered = ProjectLoadingService.DiscoverScenesAndExternals(
            assetsManager,
            !string.IsNullOrWhiteSpace(cacheFolder) ? cacheFolder : assetsManager.ProjectRoot);

        var combinedIndexed = discovered.Scenes.Concat(indexedScenes).ToList();
        var richByFileName = BuildRichSceneRecordMap(combinedIndexed);

        var accumulator = new CandidateAccumulator(this, assetsManager, discovered);
        AddHierarchyRootCandidates(hierarchyRoots, activeSceneRoot, richByFileName, accumulator);
        AddIndexedSceneCandidates(combinedIndexed, activeSceneRoot, activePreviewSourceFile, activePreviewTitle, accumulator);

        if (accumulator.Candidates.Count == 0)
        {
            AddStandaloneLoadedFileFallbacks(accumulator);
        }

        SortCandidates(accumulator.Candidates);
        return (accumulator.Candidates, accumulator.Bindings);
    }

    public List<SerializedFile> EnsureSceneCandidateSerializedFilesLoaded(
        SceneCandidateBinding binding,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var assetsManager = _host.GetAssetsManager();
        var loaded = FindMatchingLoadedSerializedFiles(binding);
        if (loaded.Count > 0 && loaded.Any(SerializedFileContainsGameObjects))
        {
            return loaded;
        }

        var srcPath = string.IsNullOrWhiteSpace(binding.Candidate.OriginalPath)
            ? _resolveDependencyDiskPath(binding.Candidate.SerializedFileName)
            : _host.TryResolveExistingPath(binding.Candidate.OriginalPath);

        if (!string.IsNullOrWhiteSpace(srcPath) && File.Exists(srcPath))
        {
            _host.RemovePendingFileFromProgressiveQueue(srcPath);
            if (assetsManager.LazyLoading)
            {
                assetsManager.LoadFilesForPreview(srcPath, lazyBlockDecompression: true);
            }
            else
            {
                assetsManager.LoadFilesForPreview(srcPath);
            }

            if (!string.IsNullOrWhiteSpace(binding.Candidate.SerializedFileName))
            {
                assetsManager.WaitForAssetsFileLoaded(binding.Candidate.SerializedFileName, 5000);
            }

            loaded = FindMatchingLoadedSerializedFiles(binding, resolvedDiskPath: srcPath);
        }

        return loaded;
    }

    public List<SerializedFile> FindMatchingLoadedSerializedFiles(
        SceneCandidateBinding binding,
        string? resolvedDiskPath = null)
    {
        if (binding.LoadedSerializedFile?.reader != null)
        {
            return new List<SerializedFile> { binding.LoadedSerializedFile };
        }

        var assetsManager = _host.GetAssetsManager();
        var sourcePath = !string.IsNullOrWhiteSpace(resolvedDiskPath) ? resolvedDiskPath : binding.Candidate.OriginalPath;
        var sfName = binding.Candidate.SerializedFileName;
        var snapshot = _host.GetLoadedFilesSnapshot();

        if (!string.IsNullOrWhiteSpace(sfName))
        {
            SerializedFile? matched = null;
            foreach (var sf in snapshot)
            {
                if (sf?.reader == null || !string.Equals(sf.fileName, sfName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrWhiteSpace(sourcePath)
                    && !_host.IsSameLazySource(sf.originalPath, sourcePath)
                    && !_host.IsSameLazySource(sf.fullName, sourcePath))
                    continue;
                if (matched != null && !ReferenceEquals(matched, sf))
                {
                    Logger.Warning($"More than one source matches scene file '{sfName}'.");
                    return new List<SerializedFile>();
                }
                matched = sf;
            }
            if (matched != null)
                return PreferSceneFilesInSameBundle(assetsManager, binding, snapshot, sourcePath, matched);
        }

        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            var byPath = snapshot
                .Where(sf => sf?.reader != null
                    && (_host.IsSameLazySource(sf.originalPath, sourcePath)
                        || _host.IsSameLazySource(sf.fullName, sourcePath)))
                .ToList();

            var exactFromHashes = TryMatchExactSceneCabFromAssetBundle(assetsManager, binding, byPath);
            if (exactFromHashes != null)
            {
                return new List<SerializedFile> { exactFromHashes };
            }

            return SelectPreferredSceneFiles(byPath, byPath);
        }

        return new List<SerializedFile>();
    }

    public List<string> DiscoverStagePresetsForCompanionFiles(
        AssetsManager assetsManager,
        string? sceneName,
        string? scenePath,
        IReadOnlyList<(string SerializedFileName, string OriginalPath)> companionFiles)
    {
        var presets = new List<string>();
        var stageStem = ProjectLoadingService.ExtractSceneStageStem(sceneName, scenePath);
        if (stageStem.Length < 6 || companionFiles == null || companionFiles.Count == 0)
        {
            return presets;
        }

        var prefix = stageStem + "_";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < companionFiles.Count; i++)
        {
            var sfName = companionFiles[i].SerializedFileName;
            if (string.IsNullOrWhiteSpace(sfName))
            {
                continue;
            }

            foreach (var handle in assetsManager.ProjectIndex.GetHandlesForFile(sfName))
            {
                if (handle == null
                    || handle.Type != ClassIDType.MonoBehaviour
                    || !UnityPlayerScope.IsSamePlayer(companionFiles[i].OriginalPath, handle.OriginalPath)
                    || string.IsNullOrWhiteSpace(handle.Name)
                    || !handle.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var suffix = handle.Name.Substring(prefix.Length).Trim();
                if (!string.IsNullOrEmpty(suffix) && seen.Add(suffix))
                {
                    presets.Add(suffix);
                }
            }
        }

        presets.Sort(static (a, b) =>
        {
            var cmp = SceneGlbExportService.ScoreStagePresetName(b).CompareTo(SceneGlbExportService.ScoreStagePresetName(a));
            return cmp != 0 ? cmp : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        });
        return presets;
    }

    private List<GameObject> HydrateSceneRootNode(
        AssetsManager assetsManager,
        GameObjectNode targetNode,
        GameObjectNode sceneRoot,
        CancellationToken cancellationToken)
    {
        List<SerializedFile>? loadedSceneFiles = null;
        var existingRoots = SceneGlbExportService.CollectRootGameObjectsFromSceneNode(targetNode);
        if (SceneRootHasUnhydratedCachedNodes(targetNode) || existingRoots.Count == 0)
        {
            loadedSceneFiles = LoadAndMaterializeSceneFilesForNode(assetsManager, targetNode, sceneRoot, cancellationToken);
            var children = targetNode.Children;
            for (var i = 0; i < children.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var child = children[i];
                if (child != null && !child.IsPlaceholder && child.IsFromPersistentCache)
                {
                    SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
                        assetsManager,
                        child,
                        resolveSourcePathByFileName: _resolveDependencyDiskPath,
                        beforeLoadFile: _host.RemovePendingFileFromProgressiveQueue,
                        cancellationToken: cancellationToken);
                }
            }

            existingRoots = SceneGlbExportService.CollectRootGameObjectsFromSceneNode(targetNode);
        }

        if (existingRoots.Count == 0 && loadedSceneFiles is { Count: > 0 })
        {
            var seen = new HashSet<GameObject>();
            for (var i = 0; i < loadedSceneFiles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sfRoots = SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(loadedSceneFiles[i], includeInactive: true);
                for (var r = 0; r < sfRoots.Count; r++)
                {
                    if (sfRoots[r] != null && seen.Add(sfRoots[r]))
                    {
                        existingRoots.Add(sfRoots[r]);
                    }
                }
            }
        }

        for (var i = 0; i < existingRoots.Count; i++)
        {
            SceneGlbExportService.EnsureGameObjectComponentsLinked(existingRoots[i]);
        }

        return existingRoots;
    }

    private List<SerializedFile> LoadAndMaterializeSceneFilesForNode(
        AssetsManager assetsManager,
        GameObjectNode node,
        GameObjectNode root,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (root.LazyScene != null)
        {
            return SceneHierarchyBuilderService.EnsureSceneFilesMaterializedFor3D(
                assetsManager,
                root.LazyScene,
                resolveSourcePathByFileName: _resolveDependencyDiskPath,
                beforeLoadFile: _host.RemovePendingFileFromProgressiveQueue,
                cancellationToken: cancellationToken);
        }

        var cachedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(node.CachedSerializedFileName))
        {
            cachedFileNames.Add(node.CachedSerializedFileName);
        }

        var children = node.Children;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child != null && !child.IsPlaceholder && !string.IsNullOrWhiteSpace(child.CachedSerializedFileName))
            {
                cachedFileNames.Add(child.CachedSerializedFileName);
            }
        }

        var loadedFiles = new List<SerializedFile>();
        var seenFiles = new HashSet<SerializedFile>();
        var types = SceneHierarchyBuilderService.GetFastSceneHierarchyObjectTypes();
        types.Add(ClassIDType.LODGroup);
        types.Add(ClassIDType.Light);

        string? scopePath = root.LazyScene?.OriginalPath
            ?? root.GameObject?.assetsFile?.originalPath
            ?? node.GameObject?.assetsFile?.originalPath
            ?? (node.ChildCount > 0 ? node.Children[0].GameObject?.assetsFile?.originalPath : null);
        bool TryFindScopedLoadedFile(string fileName, out SerializedFile? found)
        {
            found = null;
            if (string.IsNullOrEmpty(scopePath))
            {
                return assetsManager.TryFindSerializedFile(fileName, null, out found);
            }

            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            lock (assetsManager.loadLock)
            {
                var files = assetsManager.assetsFileList;
                for (var i = 0; i < files.Count; i++)
                {
                    var file = files[i];
                    if (file == null
                        || !string.Equals(file.fileName, fileName, StringComparison.OrdinalIgnoreCase)
                        || !UnityPlayerScope.IsSamePlayer(scopePath, file.originalPath))
                    {
                        continue;
                    }

                    if (found != null && !string.Equals(found.originalPath, file.originalPath, pathComparison))
                    {
                        found = null;
                        return false;
                    }
                    found = file;
                }
            }
            return found != null;
        }

        foreach (var sfName in cachedFileNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryFindScopedLoadedFile(sfName, out var sf) || sf?.reader == null)
            {
                string? diskPath = null;
                if (scopePath != null
                    && assetsManager.ProjectIndex.Arena.TryGetSourcePath(sfName, scopePath, null, out var scopedPath)
                    && !string.IsNullOrWhiteSpace(scopedPath)
                    && File.Exists(scopedPath))
                {
                    diskPath = scopedPath;
                }
                else
                {
                    var candidatePath = _resolveDependencyDiskPath(sfName);
                    if (!string.IsNullOrWhiteSpace(candidatePath)
                        && (scopePath == null || UnityPlayerScope.IsSamePlayer(scopePath, candidatePath)))
                    {
                        diskPath = candidatePath;
                    }
                }

                if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                {
                    _host.RemovePendingFileFromProgressiveQueue(diskPath);
                    if (assetsManager.LazyLoading)
                    {
                        assetsManager.LoadFilesForPreview(diskPath);
                    }
                    else
                    {
                        assetsManager.LoadFiles(diskPath);
                    }

                    assetsManager.WaitForAssetsFileLoaded(sfName, 5000);
                    TryFindScopedLoadedFile(sfName, out sf);
                }
            }

            if (sf != null && seenFiles.Add(sf))
            {
                SceneHierarchyBuilderService.MaterializeSceneHierarchyObjectsFast(assetsManager, sf, types, cancellationToken);
                loadedFiles.Add(sf);
            }
        }

        return loadedFiles;
    }

    private List<GameObjectNode> CollectHierarchyRoots(out HashSet<GameObjectNode> seenHierarchyRoots)
    {
        var sceneHierarchyNodes = _host.GetSceneHierarchy()?.Nodes;
        var codeBehindNodes = _host.GetSceneTreeNodes();
        var capacity = (sceneHierarchyNodes?.Count ?? 0) + (codeBehindNodes?.Count ?? 0);
        var hierarchyRoots = new List<GameObjectNode>(capacity);
        seenHierarchyRoots = new HashSet<GameObjectNode>(ReferenceEqualityComparer.Instance);

        if (sceneHierarchyNodes != null)
        {
            for (var i = 0; i < sceneHierarchyNodes.Count; i++)
            {
                var node = sceneHierarchyNodes[i];
                if (node != null && !node.IsPlaceholder && seenHierarchyRoots.Add(node))
                {
                    hierarchyRoots.Add(node);
                }
            }
        }

        if (codeBehindNodes != null)
        {
            for (var i = 0; i < codeBehindNodes.Count; i++)
            {
                var node = codeBehindNodes[i];
                if (node != null && !node.IsPlaceholder && seenHierarchyRoots.Add(node))
                {
                    hierarchyRoots.Add(node);
                }
            }
        }

        return hierarchyRoots;
    }

    private GameObjectNode? ResolveActiveSceneRoot(
        GameObjectNode? preselectedSceneNode,
        List<GameObjectNode> hierarchyRoots,
        out string? activePreviewSourceFile,
        out string? activePreviewTitle)
    {
        activePreviewSourceFile = null;
        activePreviewTitle = null;

        var targetSelection = preselectedSceneNode
            ?? _host.GetSelectedSceneTreeNode()
            ?? _host.GetSceneHierarchy()?.SelectedNode;
        while (targetSelection != null && targetSelection.IsPlaceholder)
        {
            targetSelection = targetSelection.Parent;
        }

        var activeSceneRoot = targetSelection != null
            ? SceneGlbExportService.FindSceneRootNode(targetSelection)
            : null;
        if (activeSceneRoot == null)
        {
            var checkedNodes = _host.GetCheckedParentNodes();
            if (checkedNodes.Count > 0)
            {
                activeSceneRoot = SceneGlbExportService.FindSceneRootNode(checkedNodes[0]);
            }
        }

        var scene3DPreview = _host.GetScene3DPreview();
        if (activeSceneRoot == null && scene3DPreview?.IsSceneModeActive == true)
        {
            var previewSnapshot = scene3DPreview.CurrentSnapshot;
            activePreviewTitle = !string.IsNullOrWhiteSpace(previewSnapshot?.SceneTitle)
                ? previewSnapshot.SceneTitle
                : scene3DPreview.SceneTitle;
            if (previewSnapshot?.Items != null)
            {
                for (var i = 0; i < previewSnapshot.Items.Count; i++)
                {
                    var item = previewSnapshot.Items[i];
                    if (item == null || item.IsTemporaryRepresentation)
                    {
                        continue;
                    }

                    var sfName = item.SourceFileName;
                    if (!string.IsNullOrWhiteSpace(sfName))
                    {
                        activePreviewSourceFile = sfName;
                        break;
                    }
                }
            }

            activeSceneRoot = MatchPreviewActiveSceneRoot(hierarchyRoots, activePreviewSourceFile, activePreviewTitle);
        }

        return activeSceneRoot;
    }

    private static GameObjectNode? MatchPreviewActiveSceneRoot(
        List<GameObjectNode> hierarchyRoots,
        string? activePreviewSourceFile,
        string? activePreviewTitle)
    {
        if (string.IsNullOrWhiteSpace(activePreviewSourceFile) && string.IsNullOrWhiteSpace(activePreviewTitle))
        {
            return null;
        }

        for (var i = 0; i < hierarchyRoots.Count; i++)
        {
            var candidateRoot = hierarchyRoots[i];
            var lazy = candidateRoot.LazyScene;
            if (!string.IsNullOrWhiteSpace(activePreviewSourceFile)
                && lazy != null
                && string.Equals(lazy.SerializedFileName, activePreviewSourceFile, StringComparison.OrdinalIgnoreCase))
            {
                return candidateRoot;
            }

            if (!string.IsNullOrWhiteSpace(activePreviewTitle)
                && (string.Equals(candidateRoot.Name, activePreviewTitle, StringComparison.OrdinalIgnoreCase)
                    || (lazy != null && string.Equals(lazy.Name, activePreviewTitle, StringComparison.OrdinalIgnoreCase))))
            {
                return candidateRoot;
            }
        }

        return null;
    }

    private List<IndexedSceneRecord> LoadPersistedIndexedScenes(string? cacheFolder)
    {
        var indexedScenes = new List<IndexedSceneRecord>();
        var scanResult = _host.GetCurrentScanResult();
        var sqliteCache = _host.GetSqliteCache();
        if (scanResult != null && sqliteCache != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder))
        {
            var signature = sqliteCache.GetFolderSignature(scanResult);
            indexedScenes.AddRange(sqliteCache.GetIndexedScenes(cacheFolder, signature));
        }

        return indexedScenes;
    }

    private static Dictionary<string, IndexedSceneRecord> BuildRichSceneRecordMap(List<IndexedSceneRecord> records)
    {
        var map = new Dictionary<string, IndexedSceneRecord>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < records.Count; i++)
        {
            var rec = records[i];
            if (rec != null && !string.IsNullOrWhiteSpace(rec.EntrySerializedFileName))
            {
                map.TryAdd(ProjectLoadingService.BuildSceneFileStatsKey(rec.EntrySerializedFileName, rec.EntryOriginalPath), rec);
            }
        }

        return map;
    }

    private static void AddHierarchyRootCandidates(
        List<GameObjectNode> hierarchyRoots,
        GameObjectNode? activeSceneRoot,
        Dictionary<string, IndexedSceneRecord> richByFileName,
        CandidateAccumulator accumulator)
    {
        for (var i = 0; i < hierarchyRoots.Count; i++)
        {
            var rootNode = hierarchyRoots[i];
            if (rootNode == null || rootNode.IsPlaceholder)
            {
                continue;
            }

            var isPreselected = IsSameSceneRootNode(rootNode, activeSceneRoot);
            var hasUnhydratedCachedNodes = SceneRootHasUnhydratedCachedNodes(rootNode);
            var hydratedRoots = hasUnhydratedCachedNodes
                ? null
                : SceneGlbExportService.CollectRootGameObjectsFromSceneNode(rootNode);

            if (hasUnhydratedCachedNodes || hydratedRoots == null || hydratedRoots.Count == 0)
            {
                if (rootNode.LazyScene is { } lazyDesc)
                {
                    AddUnhydratedLazyRootCandidate(i, rootNode, lazyDesc, isPreselected, richByFileName, accumulator);
                }
                continue;
            }

            var rawName = string.IsNullOrWhiteSpace(rootNode.Name) ? $"Scene_{i}" : rootNode.Name;
            var firstGo = hydratedRoots[0];
            var sf = firstGo?.assetsFile;
            var sfName = sf?.fileName ?? rootNode.LazyScene?.SerializedFileName ?? rawName;
            richByFileName.TryGetValue(ProjectLoadingService.BuildSceneFileStatsKey(sfName, sf?.originalPath ?? rootNode.LazyScene?.OriginalPath), out var rich);

            var displayName = rich != null && !string.IsNullOrWhiteSpace(rich.Name)
                ? rich.Name
                : (!string.IsNullOrWhiteSpace(rootNode.LazyScene?.Name) ? rootNode.LazyScene.Name : rawName);
            var resolvedOrigPath = sf?.originalPath ?? rich?.EntryOriginalPath ?? rootNode.LazyScene?.OriginalPath ?? string.Empty;
            var (goCount, rendererCount) = accumulator.LookupSceneStats(sfName, resolvedOrigPath, sf);

            accumulator.AddCandidate(new SceneExportCandidate
            {
                Id = $"loaded:{i}:{sfName}",
                Name = displayName,
                ScenePath = rich?.ScenePath ?? (!string.IsNullOrWhiteSpace(rootNode.LazyScene?.ScenePath) ? rootNode.LazyScene.ScenePath : sfName),
                BuildIndex = rich?.BuildIndex ?? rootNode.LazyScene?.BuildIndex ?? -1,
                SourceKind = rich != null && !string.IsNullOrWhiteSpace(rich.SourceKind)
                    ? rich.SourceKind
                    : (!string.IsNullOrWhiteSpace(rootNode.LazyScene?.SourceKind) ? rootNode.LazyScene.SourceKind : "Loaded"),
                SerializedFileName = sfName,
                OriginalPath = resolvedOrigPath,
                ContainerKey = rich?.ContainerKey ?? rootNode.LazyScene?.ContainerKey ?? string.Empty,
                IsPreselected = isPreselected,
                GameObjectCount = goCount,
                RendererCount = rendererCount
            }, rootNode: rootNode, loadedFile: sf, fallbackCompanionFiles: rootNode.LazyScene?.CompanionStageFiles);
        }
    }

    private static void AddUnhydratedLazyRootCandidate(
        int index,
        GameObjectNode rootNode,
        LazySceneDescriptor lazyDesc,
        bool isPreselected,
        Dictionary<string, IndexedSceneRecord> richByFileName,
        CandidateAccumulator accumulator)
    {
        var lazySfName = lazyDesc.SerializedFileName;
        IndexedSceneRecord? lazyRich = null;
        if (!string.IsNullOrWhiteSpace(lazySfName))
        {
            richByFileName.TryGetValue(ProjectLoadingService.BuildSceneFileStatsKey(lazySfName, lazyDesc.OriginalPath), out lazyRich);
        }

        var resolvedSfName = !string.IsNullOrWhiteSpace(lazySfName)
            ? lazySfName
            : (lazyRich?.EntrySerializedFileName ?? string.Empty);
        var resolvedOrigPath = !string.IsNullOrWhiteSpace(lazyDesc.OriginalPath)
            ? lazyDesc.OriginalPath
            : (lazyRich?.EntryOriginalPath ?? string.Empty);
        var resolvedScenePath = !string.IsNullOrWhiteSpace(lazyDesc.ScenePath)
            ? lazyDesc.ScenePath
            : (lazyRich?.ScenePath ?? resolvedSfName);
        var resolvedName = !string.IsNullOrWhiteSpace(lazyDesc.Name)
            ? lazyDesc.Name
            : (!string.IsNullOrWhiteSpace(lazyRich?.Name) ? lazyRich.Name : rootNode.Name);
        var (lazyGoCount, lazyRendererCount) = accumulator.LookupSceneStats(resolvedSfName, resolvedOrigPath);
        if (lazyGoCount < 0 && lazyDesc.GameObjectCount >= 0)
        {
            lazyGoCount = lazyDesc.GameObjectCount;
        }
        if (lazyRendererCount < 0 && lazyDesc.RendererCount >= 0)
        {
            lazyRendererCount = lazyDesc.RendererCount;
        }

        accumulator.AddCandidate(new SceneExportCandidate
        {
            Id = $"lazy:{index}:{lazyDesc.SourceKind}:{resolvedScenePath}:{resolvedSfName}",
            Name = string.IsNullOrWhiteSpace(resolvedName) ? $"Scene_{index}" : resolvedName,
            ScenePath = resolvedScenePath,
            BuildIndex = lazyDesc.BuildIndex >= 0 ? lazyDesc.BuildIndex : (lazyRich?.BuildIndex ?? -1),
            SourceKind = !string.IsNullOrWhiteSpace(lazyDesc.SourceKind)
                ? lazyDesc.SourceKind
                : (lazyRich != null && !string.IsNullOrWhiteSpace(lazyRich.SourceKind) ? lazyRich.SourceKind : "Indexed"),
            SerializedFileName = resolvedSfName,
            OriginalPath = resolvedOrigPath,
            ContainerKey = !string.IsNullOrWhiteSpace(lazyDesc.ContainerKey)
                ? lazyDesc.ContainerKey
                : (lazyRich?.ContainerKey ?? string.Empty),
            IsPreselected = isPreselected,
            GameObjectCount = lazyGoCount,
            RendererCount = lazyRendererCount
        }, rootNode: null, loadedFile: null, fallbackCompanionFiles: lazyDesc.CompanionStageFiles);
    }

    private static void AddIndexedSceneCandidates(
        List<IndexedSceneRecord> combinedIndexed,
        GameObjectNode? activeSceneRoot,
        string? activePreviewSourceFile,
        string? activePreviewTitle,
        CandidateAccumulator accumulator)
    {
        var hasPreselected = accumulator.Candidates.Any(static c => c.IsPreselected);
        for (var i = 0; i < combinedIndexed.Count; i++)
        {
            var rec = combinedIndexed[i];
            if (rec == null)
            {
                continue;
            }

            var (goCount, rendererCount) = accumulator.LookupSceneStats(rec.EntrySerializedFileName, rec.EntryOriginalPath);
            var matchActive = !hasPreselected && (IsMatchingActiveSceneRoot(activeSceneRoot, rec)
                || (activeSceneRoot == null
                    && ((!string.IsNullOrWhiteSpace(activePreviewSourceFile)
                            && string.Equals(rec.EntrySerializedFileName, activePreviewSourceFile, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(activePreviewTitle)
                            && string.Equals(rec.Name, activePreviewTitle, StringComparison.OrdinalIgnoreCase)))));
            if (matchActive)
            {
                hasPreselected = true;
            }

            accumulator.AddCandidate(new SceneExportCandidate
            {
                Id = $"indexed:{i}:{rec.SourceKind}:{rec.ScenePath}:{rec.EntrySerializedFileName}",
                Name = string.IsNullOrWhiteSpace(rec.Name) ? rec.EntrySerializedFileName : rec.Name,
                ScenePath = rec.ScenePath,
                BuildIndex = rec.BuildIndex,
                SourceKind = string.IsNullOrWhiteSpace(rec.SourceKind) ? "Indexed" : rec.SourceKind,
                SerializedFileName = rec.EntrySerializedFileName,
                OriginalPath = rec.EntryOriginalPath,
                ContainerKey = rec.ContainerKey,
                IsPreselected = matchActive,
                GameObjectCount = goCount,
                RendererCount = rendererCount
            });
        }
    }

    private void AddStandaloneLoadedFileFallbacks(CandidateAccumulator accumulator)
    {
        foreach (var sf in _host.GetLoadedFilesSnapshot())
        {
            if (sf == null || ProjectLoadingService.IsSharedAssetsCompanionName(sf.fileName))
            {
                continue;
            }

            var hasReader = sf.reader != null;
            var existingPath = _host.TryResolveExistingPath(sf.originalPath) ?? _host.TryResolveExistingPath(sf.fullName);
            if (!hasReader && string.IsNullOrWhiteSpace(existingPath))
            {
                continue;
            }

            var (goCount, rendererCount) = accumulator.LookupSceneStats(sf.fileName, existingPath ?? sf.originalPath, sf);
            if (goCount <= 0)
            {
                continue;
            }

            var name = !string.IsNullOrWhiteSpace(sf.fileName) ? sf.fileName : Path.GetFileNameWithoutExtension(existingPath ?? "Scene");
            accumulator.AddCandidate(new SceneExportCandidate
            {
                Id = $"loadedFile:{ProjectLoadingService.BuildSceneFileStatsKey(sf.fileName, sf.originalPath)}",
                Name = name,
                ScenePath = sf.fileName ?? string.Empty,
                BuildIndex = -1,
                SourceKind = "Loaded",
                SerializedFileName = sf.fileName ?? string.Empty,
                OriginalPath = existingPath ?? sf.originalPath ?? string.Empty,
                IsPreselected = false,
                GameObjectCount = goCount,
                RendererCount = rendererCount
            }, loadedFile: hasReader ? sf : null);
        }
    }

    private static void SortCandidates(List<SceneExportCandidate> candidates)
    {
        candidates.Sort(static (a, b) =>
        {
            var pre = (a.IsPreselected ? 0 : 1).CompareTo(b.IsPreselected ? 0 : 1);
            if (pre != 0) return pre;

            static int RankRenderers(int rendererCount) => rendererCount > 0 ? 0 : (rendererCount < 0 ? 1 : 2);
            var rendRank = RankRenderers(a.RendererCount).CompareTo(RankRenderers(b.RendererCount));
            if (rendRank != 0) return rendRank;

            static int RankDebugScene(SceneExportCandidate c)
            {
                var n = c.Name ?? string.Empty;
                var p = c.ScenePath ?? string.Empty;
                return (n.StartsWith("Debug", StringComparison.OrdinalIgnoreCase)
                    || p.Contains("/Debug/", StringComparison.OrdinalIgnoreCase)) ? 1 : 0;
            }
            var debugRank = RankDebugScene(a).CompareTo(RankDebugScene(b));
            if (debugRank != 0) return debugRank;

            var hasBuild = (a.BuildIndex >= 0 ? 0 : 1).CompareTo(b.BuildIndex >= 0 ? 0 : 1);
            if (hasBuild != 0) return hasBuild;

            if (a.BuildIndex >= 0 && b.BuildIndex >= 0)
            {
                var buildCmp = a.BuildIndex.CompareTo(b.BuildIndex);
                if (buildCmp != 0) return buildCmp;
            }

            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static bool IsMatchingActiveSceneRoot(GameObjectNode? activeRoot, IndexedSceneRecord rec)
    {
        if (activeRoot == null || rec == null)
        {
            return false;
        }

        if (activeRoot.LazyScene is { } lazy)
        {
            if (!UnityPlayerScope.IsSamePlayer(lazy.OriginalPath, rec.EntryOriginalPath))
                return false;
            if (!string.IsNullOrWhiteSpace(lazy.ScenePath)
                && !string.IsNullOrWhiteSpace(rec.ScenePath)
                && string.Equals(lazy.ScenePath, rec.ScenePath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(lazy.SerializedFileName)
                && !string.IsNullOrWhiteSpace(rec.EntrySerializedFileName)
                && string.Equals(lazy.SerializedFileName, rec.EntrySerializedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var cachedSfName = activeRoot.Children
            .FirstOrDefault(static c => c != null && !c.IsPlaceholder && !string.IsNullOrWhiteSpace(c.CachedSerializedFileName))
            ?.CachedSerializedFileName;
        if (!string.IsNullOrWhiteSpace(cachedSfName)
            && !string.IsNullOrWhiteSpace(rec.EntrySerializedFileName)
            && string.Equals(cachedSfName, rec.EntrySerializedFileName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(activeRoot.Name)
            && !string.IsNullOrWhiteSpace(rec.Name)
            && string.Equals(activeRoot.Name, rec.Name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameSceneRootNode(GameObjectNode candidateRoot, GameObjectNode? activeRoot)
    {
        if (activeRoot == null)
        {
            return false;
        }

        if (ReferenceEquals(candidateRoot, activeRoot))
        {
            return true;
        }

        if (candidateRoot.LazyScene is { } leftLazy && activeRoot.LazyScene is { } rightLazy)
        {
            if (!UnityPlayerScope.IsSamePlayer(leftLazy.OriginalPath, rightLazy.OriginalPath))
                return false;
            if (!string.IsNullOrWhiteSpace(leftLazy.ScenePath)
                && !string.IsNullOrWhiteSpace(rightLazy.ScenePath)
                && string.Equals(leftLazy.ScenePath, rightLazy.ScenePath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(leftLazy.SerializedFileName)
                && !string.IsNullOrWhiteSpace(rightLazy.SerializedFileName)
                && string.Equals(leftLazy.SerializedFileName, rightLazy.SerializedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private List<SerializedFile> PreferSceneFilesInSameBundle(
        AssetsManager assetsManager,
        SceneCandidateBinding binding,
        List<SerializedFile> snapshot,
        string? sourcePath,
        SerializedFile matched)
    {
        var bundlePath = !string.IsNullOrWhiteSpace(sourcePath)
            ? sourcePath
            : (!string.IsNullOrWhiteSpace(matched.originalPath) ? matched.originalPath : matched.fullName);

        if (!string.IsNullOrWhiteSpace(bundlePath)
            && (ProjectLoadingService.IsSharedAssetsCompanionName(matched.fileName) || !SerializedFileContainsGameObjects(matched)))
        {
            var allInBundle = snapshot
                .Where(sf => sf?.reader != null
                    && (_host.IsSameLazySource(sf.originalPath, bundlePath) || _host.IsSameLazySource(sf.fullName, bundlePath)))
                .ToList();

            var exactFromHashes = TryMatchExactSceneCabFromAssetBundle(assetsManager, binding, allInBundle);
            if (exactFromHashes != null)
            {
                return new List<SerializedFile> { exactFromHashes };
            }

            var siblings = allInBundle.Where(sf => !ReferenceEquals(sf, matched)).ToList();
            var preferred = SelectPreferredSceneFiles(siblings, fallback: null);
            if (preferred.Count > 0)
            {
                return preferred;
            }
        }

        return new List<SerializedFile> { matched };
    }

    private static List<SerializedFile> SelectPreferredSceneFiles(
        List<SerializedFile> candidates,
        List<SerializedFile>? fallback)
    {
        var withRenderSettings = candidates
            .Where(static sf => SerializedFileContainsRenderSettings(sf) && !ProjectLoadingService.IsSharedAssetsCompanionName(sf.fileName))
            .ToList();
        if (withRenderSettings.Count > 0)
        {
            return withRenderSettings;
        }

        var withGameObjects = candidates
            .Where(static sf => SerializedFileContainsGameObjects(sf) && !ProjectLoadingService.IsSharedAssetsCompanionName(sf.fileName))
            .ToList();
        if (withGameObjects.Count > 0)
        {
            return withGameObjects;
        }

        return fallback ?? new List<SerializedFile>();
    }

    private static SerializedFile? TryMatchExactSceneCabFromAssetBundle(
        AssetsManager assetsManager,
        SceneCandidateBinding binding,
        IReadOnlyList<SerializedFile> bundleFiles)
    {
        if (bundleFiles.Count <= 1)
        {
            return null;
        }

        var wantedPath = binding.Candidate.ScenePath?.Trim().Replace('\\', '/') ?? string.Empty;
        var wantedKey = binding.Candidate.ContainerKey?.Trim().Replace('\\', '/') ?? string.Empty;
        var wantedLeaf = BuildSettings.ExtractSceneDisplayName(!string.IsNullOrEmpty(wantedPath) ? wantedPath : wantedKey);
        if (wantedPath.Length == 0 && wantedKey.Length == 0 && string.IsNullOrWhiteSpace(wantedLeaf))
        {
            return null;
        }

        var abTypeSet = new HashSet<ClassIDType> { ClassIDType.AssetBundle };
        for (var i = 0; i < bundleFiles.Count; i++)
        {
            var bsf = bundleFiles[i];
            if (bsf?.reader == null)
            {
                continue;
            }

            SceneGlbExportService.MaterializeSceneObjectsForFile(assetsManager, bsf, abTypeSet);
            AssetStudio.Object[] objs;
            lock (bsf)
            {
                objs = bsf.Objects != null ? bsf.Objects.ToArray() : Array.Empty<AssetStudio.Object>();
            }

            for (var o = 0; o < objs.Length; o++)
            {
                if (objs[o] is not AssetBundle ab || ab.m_SceneHashes == null || ab.m_SceneHashes.Length == 0)
                {
                    continue;
                }

                for (var h = 0; h < ab.m_SceneHashes.Length; h++)
                {
                    var hashKey = ab.m_SceneHashes[h].Key?.Trim().Replace('\\', '/') ?? string.Empty;
                    var cabName = ab.m_SceneHashes[h].Value;
                    if (string.IsNullOrWhiteSpace(hashKey) || string.IsNullOrWhiteSpace(cabName))
                    {
                        continue;
                    }

                    var hashLeaf = BuildSettings.ExtractSceneDisplayName(hashKey);
                    if ((wantedPath.Length > 0 && string.Equals(hashKey, wantedPath, StringComparison.OrdinalIgnoreCase))
                        || (wantedKey.Length > 0 && string.Equals(hashKey, wantedKey, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(wantedLeaf) && string.Equals(hashLeaf, wantedLeaf, StringComparison.OrdinalIgnoreCase)))
                    {
                        var exactCab = bundleFiles.FirstOrDefault(sf =>
                            sf?.reader != null && string.Equals(sf.fileName, cabName, StringComparison.OrdinalIgnoreCase));
                        if (exactCab != null)
                        {
                            return exactCab;
                        }
                    }
                }
            }
        }

        return null;
    }

    private sealed class CandidateAccumulator
    {
        private readonly SceneExportCandidateService _owner;
        private readonly AssetsManager _assetsManager;
        private readonly ProjectLoadingService.SceneDiscoveryResult _discovered;
        private readonly HashSet<string> _seenKeys = new(StringComparer.OrdinalIgnoreCase);

        public List<SceneExportCandidate> Candidates { get; } = new();
        public Dictionary<string, SceneCandidateBinding> Bindings { get; } = new(StringComparer.Ordinal);

        public CandidateAccumulator(
            SceneExportCandidateService owner,
            AssetsManager assetsManager,
            ProjectLoadingService.SceneDiscoveryResult discovered)
        {
            _owner = owner;
            _assetsManager = assetsManager;
            _discovered = discovered;
        }

        public (int GoCount, int RendererCount) LookupSceneStats(
            string? sfName,
            string? originalPath = null,
            SerializedFile? loadedSf = null)
        {
            if (ProjectLoadingService.TryGetSceneFileStats(_discovered.SceneFileStats, sfName, originalPath ?? loadedSf?.originalPath, out var stats))
            {
                return stats;
            }

            if (loadedSf != null)
            {
                var (goCount, rendererCount, _) = ProjectLoadingService.CountSceneObjectsInSerializedFile(loadedSf);
                return (goCount, rendererCount);
            }

            return (-1, -1);
        }

        public void AddCandidate(
            SceneExportCandidate candidate,
            GameObjectNode? rootNode = null,
            SerializedFile? loadedFile = null,
            IReadOnlyList<(string SerializedFileName, string OriginalPath)>? fallbackCompanionFiles = null)
        {
            var dedupKey = !string.IsNullOrWhiteSpace(candidate.ScenePath)
                ? $"path:{candidate.ScenePath}"
                : (!string.IsNullOrWhiteSpace(candidate.SerializedFileName)
                    ? $"file:{candidate.SerializedFileName}"
                    : $"id:{candidate.Id}");
            if (!_seenKeys.Add(SceneDiscoveryRules.PlayerSceneKey(dedupKey, candidate.OriginalPath)))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(candidate.SerializedFileName))
            {
                _seenKeys.Add(SceneDiscoveryRules.PlayerSceneKey($"file:{candidate.SerializedFileName}", candidate.OriginalPath));
            }

            IReadOnlyList<(string SerializedFileName, string OriginalPath)>? companionFiles = null;
            if (!string.IsNullOrWhiteSpace(candidate.SerializedFileName)
                && _discovered.CompanionStageFilesBySceneSf.TryGetValue(
                    SceneDiscoveryRules.PlayerSceneKey(candidate.SerializedFileName, candidate.OriginalPath), out var foundCompanions))
            {
                companionFiles = foundCompanions;
            }
            else if (fallbackCompanionFiles is { Count: > 0 })
            {
                companionFiles = fallbackCompanionFiles.Where(file => UnityPlayerScope.IsSamePlayer(candidate.OriginalPath, file.OriginalPath)).ToList();
            }

            if (companionFiles != null && companionFiles.Count > 0)
            {
                var discoveredPresets = _owner.DiscoverStagePresetsForCompanionFiles(
                    _assetsManager,
                    candidate.Name,
                    candidate.ScenePath,
                    companionFiles);
                if (discoveredPresets.Count > 0)
                {
                    candidate = new SceneExportCandidate
                    {
                        Id = candidate.Id,
                        Name = candidate.Name,
                        ScenePath = candidate.ScenePath,
                        BuildIndex = candidate.BuildIndex,
                        SourceKind = candidate.SourceKind,
                        SerializedFileName = candidate.SerializedFileName,
                        OriginalPath = candidate.OriginalPath,
                        ContainerKey = candidate.ContainerKey,
                        IsPreselected = candidate.IsPreselected,
                        GameObjectCount = candidate.GameObjectCount,
                        RendererCount = candidate.RendererCount,
                        AvailableStagePresets = discoveredPresets
                    };
                }
            }

            Candidates.Add(candidate);
            Bindings[candidate.Id] = new SceneCandidateBinding
            {
                Candidate = candidate,
                LoadedSceneRootNode = rootNode,
                LoadedSerializedFile = loadedFile,
                CompanionStageFiles = companionFiles
            };
        }
    }
}
