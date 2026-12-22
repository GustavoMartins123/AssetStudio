using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Runtime;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Models;
using AssetStudio.Scripting;

namespace AssetStudio.Avalonia.Services.Export;

public sealed class PreparedSceneExportData
{
    public required List<GameObject> RootGameObjects { get; init; }
    public required List<SerializedFile> ClosureSeeds { get; init; }
    public SceneDependencyClosureResult? DependencyClosure { get; init; }
    public List<SceneScriptSpawnAttachment>? CompanionAttachments { get; init; }
    public bool UsedInactiveFallback { get; init; }
}

public class SceneCandidateBinding
{
    public required SceneExportCandidate Candidate { get; init; }
    public GameObjectNode? LoadedSceneRootNode { get; init; }
    public SerializedFile? LoadedSerializedFile { get; init; }
    public IReadOnlyList<(string SerializedFileName, string OriginalPath)>? CompanionStageFiles { get; init; }
}

public sealed class SceneExportMemoryCleanupScope : IDisposable
{
    private const int DefaultMemoryLimitPercent = 90;
    private readonly AssetsManager _assetsManager;
    private readonly Func<HashSet<SerializedFile>> _collectPinnedFiles;
    private readonly Action<IReadOnlyCollection<SerializedFile>>? _onFilesUnloaded;
    private readonly HashSet<SerializedFile> _preExistingFiles;
    private bool _disposed;

    public SceneExportMemoryCleanupScope(
        AssetsManager assetsManager,
        Func<HashSet<SerializedFile>> collectPinnedFiles,
        Action<IReadOnlyCollection<SerializedFile>>? onFilesUnloaded = null)
    {
        _assetsManager = assetsManager ?? throw new ArgumentNullException(nameof(assetsManager));
        _collectPinnedFiles = collectPinnedFiles ?? throw new ArgumentNullException(nameof(collectPinnedFiles));
        _onFilesUnloaded = onFilesUnloaded;
        _preExistingFiles = new HashSet<SerializedFile>(
            _assetsManager.SnapshotAssetsFiles(),
            ReferenceEqualityComparer.Instance);
    }

    public void ReleaseExportOnlyDependencyFiles(IReadOnlyCollection<SerializedFile>? keepSeedFiles)
    {
        if (_disposed || !_assetsManager.LazyLoading)
        {
            return;
        }

        var protectedFiles = _collectPinnedFiles();
        if (keepSeedFiles != null)
        {
            foreach (var seed in keepSeedFiles)
            {
                if (seed != null)
                {
                    protectedFiles.Add(seed);
                }
            }
        }

        UnloadExportAddedFiles(protectedFiles);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            if (_assetsManager.LazyLoading)
            {
                var pinnedFiles = _collectPinnedFiles();
                UnloadExportAddedFiles(pinnedFiles);
                _assetsManager.LruCache.EvictToBudget();
            }

            SkiaSharp.SKGraphics.PurgeAllCaches();
            var limitPercent = GetConfiguredMemoryLimitPercent();
            if (limitPercent < 100)
            {
                var gcInfo = GC.GetGCMemoryInfo();
                if (gcInfo.HighMemoryLoadThresholdBytes > 0 && gcInfo.MemoryLoadBytes > 0)
                {
                    var loadPercent = (int)Math.Ceiling(gcInfo.MemoryLoadBytes * 100d / gcInfo.HighMemoryLoadThresholdBytes);
                    if (loadPercent >= limitPercent)
                    {
                        BigArrayPool<byte>.TrimLargeBuffers();
                        BigArrayPool<System.Numerics.Vector4>.TrimLargeBuffers();
                        BigArrayPool<float>.TrimLargeBuffers();
                        BigArrayPool<uint>.TrimLargeBuffers();
                    }
                }
            }
        }
        catch
        {
        }
    }

    public static HashSet<SerializedFile> CollectFilesPinnedBySceneHierarchy(params IList<GameObjectNode>?[] rootCollections)
    {
        var pinned = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);

        void CollectFromRoots(IList<GameObjectNode>? roots)
        {
            if (roots == null || roots.Count == 0)
            {
                return;
            }

            var stack = new Stack<GameObjectNode>();
            for (var i = 0; i < roots.Count; i++)
            {
                var r = roots[i];
                if (r != null)
                {
                    stack.Push(r);
                }
            }

            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node.GameObject?.assetsFile != null)
                {
                    pinned.Add(node.GameObject.assetsFile);
                }

                var children = node.Children;
                for (var i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    if (child != null && !child.IsPlaceholder)
                    {
                        if (child.GameObject?.assetsFile != null)
                        {
                            pinned.Add(child.GameObject.assetsFile);
                        }
                        if (!child.IsFromPersistentCache && child.Children.Count > 0)
                        {
                            stack.Push(child);
                        }
                    }
                }
            }
        }

        try
        {
            for (var i = 0; i < rootCollections.Length; i++)
            {
                CollectFromRoots(rootCollections[i]);
            }
        }
        catch
        {
        }

        return pinned;
    }

    private static int GetConfiguredMemoryLimitPercent()
    {
        var configured = Environment.GetEnvironmentVariable("ASSETSTUDIO_MEMORY_LIMIT_PERCENT");
        if (int.TryParse(configured, out var parsed) && parsed > 0)
        {
            return Math.Min(parsed, 100);
        }

        return DefaultMemoryLimitPercent;
    }

    private void UnloadExportAddedFiles(HashSet<SerializedFile> protectedFiles)
    {
        var currentFiles = _assetsManager.SnapshotAssetsFiles();
        var toUnload = new List<SerializedFile>();
        for (var i = 0; i < currentFiles.Length; i++)
        {
            var sf = currentFiles[i];
            if (sf != null && !_preExistingFiles.Contains(sf) && !protectedFiles.Contains(sf))
            {
                toUnload.Add(sf);
            }
        }

        if (toUnload.Count == 0)
        {
            return;
        }

        var unloaded = _assetsManager.UnloadSerializedFiles(
            toUnload,
            shouldKeepFile: sf => protectedFiles.Contains(sf));

        if (unloaded.Count > 0)
        {
            _onFilesUnloaded?.Invoke(unloaded);
        }
    }
}

internal sealed class SceneExportHostCallbacks
{
    public required Func<AssetsManager> GetAssetsManager { get; init; }
    public required Func<SceneGlbExportService> GetSceneGlbExportService { get; init; }
    public required Func<UnityProjectExporterService> GetUnityProjectExporterService { get; init; }
    public required Func<ExportOptionsState> GetExportOptions { get; init; }
    public required Func<SceneExportOptions> GetLastSceneExportOptions { get; init; }
    public required Action<SceneExportOptions> SetLastSceneExportOptions { get; init; }
    public required Func<SQLiteProjectIndexCache?> GetSqliteCache { get; init; }
    public required Func<ProjectScanResult?> GetCurrentScanResult { get; init; }
    public required Func<string?> GetCurrentCacheFolderPath { get; init; }
    public required Func<AssemblyLoader?> GetAssemblyLoader { get; init; }
    public required Func<CSharpProjectExporterService?> GetCSharpProjectExporter { get; init; }
    public required Func<string?> GetCustomScriptsDirectory { get; init; }
    public required Func<string?> ResolveEffectiveScriptProjectRoot { get; init; }
    public required Func<DiscoveredScriptSources> DiscoverCurrentScriptSources { get; init; }
    public required Func<IDialogService> GetDialogService { get; init; }
    public required Func<ExportViewModel> GetExportState { get; init; }
    public required Func<SceneHierarchyViewModel?> GetSceneHierarchy { get; init; }
    public required Func<IList<GameObjectNode>?> GetSceneTreeNodes { get; init; }
    public required Func<Scene3DPreviewViewModel?> GetScene3DPreview { get; init; }
    public required Func<bool> IsClosingOrClosed { get; init; }
    public required Func<string?> GetSuggestedExportStartDirectory { get; init; }
    public required Action<string> SaveExportFolder { get; init; }
    public required Action<string> UpdateStatus { get; init; }
    public required Action<int, string> ReportProgress { get; init; }
    public required Action<int> SetLoadingProgress { get; init; }
    public required Action<string> OpenFolder { get; init; }
    public required Func<string?, string> FixFileName { get; init; }

    public required Func<GameObjectNode?> GetSelectedSceneTreeNode { get; init; }
    public required Func<IReadOnlyList<GameObjectNode>> GetCheckedParentNodes { get; init; }
    public required Func<IReadOnlyList<GameObjectNode>> ResolveSelectedSceneHierarchyNodes { get; init; }
    public required Func<bool> IsAssetListTabActive { get; init; }
    public required Func<AssetItem?> GetSelectedAssetItem { get; init; }
    public required Action<List<AssetItem>> EnsureLazyAssetsLoadedForExport { get; init; }
    public required Func<object?, SerializedFile, AssetStudio.Object?> ResolvePPtr { get; init; }

    public required Func<ConcurrentDictionary<string, string>?> GetLazySourcePathMap { get; init; }
    public required Action<string?, string?> RememberLazySourcePathForSerializedFile { get; init; }
    public required Func<AssetHandle, string?> ResolveLazyHandleSourcePath { get; init; }
    public required Func<string?, string?> FindSourceFileByNameInProjectRoot { get; init; }
    public required Func<string?, string?> TryResolveExistingPath { get; init; }
    public required Action<string> RemovePendingFileFromProgressiveQueue { get; init; }
    public required Func<bool> IsIndexingInProgress { get; init; }
    public required Func<List<SerializedFile>> GetLoadedFilesSnapshot { get; init; }
    public required Func<string?, string?, bool> IsSameLazySource { get; init; }
    public required Action<SerializedFile?> EnsureLocalHierarchyObjectsLoadedForFile { get; init; }
    public required Func<AssetHandle, AssetStudio.Object?> ResolveSemanticRelationHandleForPreview { get; init; }
    public required Func<Material, string, PPtr<Texture>?, Texture2D?> ResolveTextureForModelConverter { get; init; }
    public required Func<CancellationToken, IDisposable> PushCompositeAlbedoBakerScope { get; init; }
    public required Func<SerializedFile, int, long, AssetStudio.Object?> ResolvePPtrObjectForUiOrParticles { get; init; }
    public required Func<MonoBehaviour, OrderedDictionary?> ReadMonoBehaviourFieldsSync { get; init; }
    public required Func<AssetStudio.Object, OrderedDictionary?> ReadNativeObjectFieldsWithFallback { get; init; }
    public required Func<Mesh, Renderer?, HashSet<Material>, HashSet<string>, List<Material?>> ResolveExportMaterialsForPart { get; init; }
    public required Func<AssetStudio.Object?, string> GetPreviewObjectKey { get; init; }
    public required Func<Mesh, string?, List<ResolvedMeshSubMeshMaterial>> TryLoadResolvedMeshMaterialsForPreview { get; init; }
    public required Func<string?, AssetStudio.Object?> ResolvePreviewCandidateAsset { get; init; }
    public required Action<IReadOnlyList<Material?>, HashSet<Material>?, HashSet<string>?> EnsureMaterialTexturesLoadedForExport { get; init; }
    public required Action<Material, Texture2D?> SetCachedMaterialMainTexture { get; init; }
    public required Action<IReadOnlyCollection<SerializedFile>> PruneMaterialMainTextureCacheForFiles { get; init; }

    public required ConcurrentDictionary<string, SceneDependencyDiskPathCacheEntry> DiskPathCacheBacking { get; init; }
    public required object DiskPathCacheResetLock { get; init; }
    public required Func<string> GetDiskPathCacheRoot { get; init; }
    public required Action<string> SetDiskPathCacheRoot { get; init; }
}
