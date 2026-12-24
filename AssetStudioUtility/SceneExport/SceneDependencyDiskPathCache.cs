using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace AssetStudio;

public readonly record struct SceneDependencyDiskPathCacheEntry(
    string? DiskPath,
    int IndexCountAtNegative,
    int LazyMapCountAtNegative,
    int LoadedFileCountAtNegative,
    int ScanFileCountAtNegative);

public class SceneExportResolverContext
{
    public HashSet<Material> VisitedMaterials { get; } = new();
    public HashSet<string> VisitedTextures { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Mesh?> MeshCache { get; } = new(StringComparer.Ordinal);
    public Dictionary<Renderer, List<Material?>> RendererMaterialsCache { get; } = new();

    public void Clear()
    {
        VisitedMaterials.Clear();
        VisitedTextures.Clear();
        MeshCache.Clear();
        RendererMaterialsCache.Clear();
    }
}

public sealed class SceneDependencyDiskPathResolverOptions
{
    public required Func<AssetsManager> GetAssetsManager { get; init; }
    public Func<string, string?>? TryGetLazySourcePath { get; init; }
    public Func<int>? GetLazyMapCount { get; init; }
    public Action<string, string>? RememberLazySourcePath { get; init; }
    public Func<AssetHandle, string?>? ResolveLazyHandleSourcePath { get; init; }
    public Func<ISceneDependencyIndex?>? GetDependencyIndex { get; init; }
    public Func<string?>? GetCacheFolderPath { get; init; }
    public Func<string?>? GetCacheSignature { get; init; }
    public Func<int>? GetScanFileCount { get; init; }
    public Func<bool>? IsIndexingInProgress { get; init; }
    public Func<string, string?>? FindSourceFileByNameInProjectRoot { get; init; }
    public Func<string?, string?>? TryResolveExistingPath { get; init; }
    public Action? OnCacheReset { get; init; }
    public ConcurrentDictionary<string, SceneDependencyDiskPathCacheEntry>? BackingCache { get; init; }
    public object? ResetLock { get; init; }
    public Func<string>? GetCachedRoot { get; init; }
    public Action<string>? SetCachedRoot { get; init; }
}

public sealed class SceneDependencyDiskPathCache
{
    private readonly SceneDependencyDiskPathResolverOptions _options;
    private readonly ConcurrentDictionary<string, SceneDependencyDiskPathCacheEntry> _cache;
    private readonly object _resetLock;
    private string _internalCachedRoot = string.Empty;

    public SceneDependencyDiskPathCache(SceneDependencyDiskPathResolverOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _cache = options.BackingCache ?? new ConcurrentDictionary<string, SceneDependencyDiskPathCacheEntry>(StringComparer.OrdinalIgnoreCase);
        _resetLock = options.ResetLock ?? new object();
    }

    public string? Resolve(string serializedFileName)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return null;
        }

        var assetsManager = _options.GetAssetsManager();
        var currentRoot = assetsManager.ProjectRoot ?? string.Empty;
        EnsureCacheMatchesProjectRoot(currentRoot);

        var trimmed = serializedFileName.Trim();
        var currentIndexCount = assetsManager.ProjectIndex.Count;
        var currentLazyMapCount = _options.GetLazyMapCount?.Invoke() ?? 0;
        int currentLoadedFileCount;
        lock (assetsManager.loadLock)
        {
            currentLoadedFileCount = assetsManager.assetsFileList.Count;
        }

        var currentScanFileCount = _options.GetScanFileCount?.Invoke() ?? -1;

        if (TryGetCachedPath(trimmed, currentIndexCount, currentLazyMapCount, currentLoadedFileCount, currentScanFileCount, out var cachedPath))
        {
            AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Reference);
            return cachedPath;
        }

        var candidates = BuildLookupCandidates(trimmed, out var leaf);
        if (!string.IsNullOrEmpty(leaf)
            && !string.Equals(leaf, trimmed, StringComparison.OrdinalIgnoreCase)
            && TryGetCachedPath(leaf, currentIndexCount, currentLazyMapCount, currentLoadedFileCount, currentScanFileCount, out cachedPath))
        {
            StoreCachedPath(trimmed, cachedPath, currentIndexCount, currentLazyMapCount, currentLoadedFileCount, currentScanFileCount);
            AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Reference);
            return cachedPath;
        }

        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Reference);
        var resolved = ResolveUncached(assetsManager, trimmed, leaf, candidates, currentRoot, currentScanFileCount);
        StoreCachedPath(trimmed, resolved, currentIndexCount, currentLazyMapCount, currentLoadedFileCount, currentScanFileCount);
        if (!string.IsNullOrEmpty(leaf) && !string.Equals(leaf, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            StoreCachedPath(leaf, resolved, currentIndexCount, currentLazyMapCount, currentLoadedFileCount, currentScanFileCount);
        }

        return resolved;
    }

    public int InvalidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return 0;
        }

        string trimmed = path.Trim();
        int removed = 0;
        var candidates = BuildLookupCandidates(trimmed, out _);
        for (int i = 0; i < candidates.Count; i++)
        {
            if (_cache.TryRemove(candidates[i], out _))
            {
                removed++;
            }
        }

        string normalizedTarget = NormalizeForInvalidation(trimmed);
        foreach (var kv in _cache)
        {
            if (!string.IsNullOrEmpty(kv.Value.DiskPath)
                && string.Equals(NormalizeForInvalidation(kv.Value.DiskPath), normalizedTarget, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                if (_cache.TryRemove(kv.Key, out _))
                {
                    removed++;
                }
            }
        }

        if (removed > 0)
        {
            AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordInvalidEntry(AssetStudio.Caching.CacheCategory.Reference, null, removed);
        }

        return removed;
    }

    public int InvalidateSource(string sourceKey) => InvalidatePath(sourceKey);

    private static string NormalizeForInvalidation(string path)
    {
        try
        {
            return AssetStudio.Storage.StoragePathProtection.NormalizeFullPath(path);
        }
        catch
        {
            return path.Replace('\\', '/').TrimEnd('/');
        }
    }

    public static List<string> BuildLookupCandidates(string trimmed, out string leaf)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>(4);

        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                list.Add(value);
            }
        }

        Add(trimmed);

        var normalized = trimmed.Replace('\\', '/');
        if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["archive:/".Length..];
            Add(normalized);
        }

        var lastSlash = normalized.LastIndexOf('/');
        leaf = lastSlash >= 0 && lastSlash + 1 < normalized.Length
            ? normalized[(lastSlash + 1)..]
            : normalized;
        Add(leaf);

        // AssetIndexArena indexes serialized file names with StringComparer.Ordinal; Unity m_Externals
        // often uses lowercase "cab-..." while bundle entries are canonical uppercase "CAB-...".
        if (leaf.StartsWith("cab-", StringComparison.OrdinalIgnoreCase)
            && !leaf.StartsWith("CAB-", StringComparison.Ordinal))
        {
            Add("CAB-" + leaf[4..]);
        }

        return list;
    }

    public static bool IsBuiltInUnityVirtualResourceName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && (string.Equals(name, "unity default resources", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "unity_builtin_extra", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "tuanjie default resources", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "tuanjie_builtin_extra", StringComparison.OrdinalIgnoreCase));

    public static string? DefaultTryResolveExistingPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    public static string? TryFindBuiltInOrSiblingPath(
        IEnumerable<string> searchDirectories,
        string externalLeaf,
        string? externalPathName,
        Func<string?, string?>? tryResolveExistingPath = null)
    {
        var resolveExisting = tryResolveExistingPath ?? DefaultTryResolveExistingPath;
        var isBuiltIn = IsBuiltInUnityVirtualResourceName(externalLeaf);

        foreach (var dir in searchDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            var direct = resolveExisting(Path.Combine(dir, externalLeaf));
            if (!string.IsNullOrEmpty(direct))
            {
                return direct;
            }

            var subPath = isBuiltIn
                ? TryFindBuiltInResourceInDirectoryTree(dir, externalLeaf, resolveExisting)
                : TryFindSiblingInDataDirectories(dir, externalLeaf, resolveExisting);
            if (!string.IsNullOrEmpty(subPath))
            {
                return subPath;
            }
        }

        if (!string.IsNullOrWhiteSpace(externalPathName))
        {
            var directPath = resolveExisting(externalPathName);
            if (!string.IsNullOrEmpty(directPath))
            {
                return directPath;
            }
        }

        return null;
    }

    private void EnsureCacheMatchesProjectRoot(string currentRoot)
    {
        var cachedRoot = ReadCachedRoot();
        if (string.Equals(cachedRoot, currentRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (_resetLock)
        {
            if (!string.Equals(ReadCachedRoot(), currentRoot, StringComparison.OrdinalIgnoreCase))
            {
                _cache.Clear();
                WriteCachedRoot(currentRoot);
                _options.OnCacheReset?.Invoke();
            }
        }
    }

    private string ReadCachedRoot() =>
        _options.GetCachedRoot != null
            ? (_options.GetCachedRoot() ?? string.Empty)
            : (Volatile.Read(ref _internalCachedRoot) ?? string.Empty);

    private void WriteCachedRoot(string root)
    {
        if (_options.SetCachedRoot != null)
        {
            _options.SetCachedRoot(root);
        }
        else
        {
            Volatile.Write(ref _internalCachedRoot, root);
        }
    }

    private bool TryGetCachedPath(
        string key,
        int currentIndexCount,
        int currentLazyMapCount,
        int currentLoadedFileCount,
        int currentScanFileCount,
        out string? diskPath)
    {
        if (_cache.TryGetValue(key, out var entry))
        {
            if (!string.IsNullOrEmpty(entry.DiskPath))
            {
                diskPath = entry.DiskPath;
                return true;
            }

            var indexingActive = _options.IsIndexingInProgress?.Invoke() ?? false;
            if (currentScanFileCount > 0
                && !indexingActive
                && entry.IndexCountAtNegative == currentIndexCount
                && entry.LazyMapCountAtNegative == currentLazyMapCount
                && entry.LoadedFileCountAtNegative == currentLoadedFileCount
                && entry.ScanFileCountAtNegative == currentScanFileCount)
            {
                diskPath = null;
                return true;
            }
        }

        diskPath = null;
        return false;
    }

    private void StoreCachedPath(
        string key,
        string? diskPath,
        int currentIndexCount,
        int currentLazyMapCount,
        int currentLoadedFileCount,
        int currentScanFileCount)
    {
        if (!string.IsNullOrEmpty(diskPath))
        {
            _cache[key] = new SceneDependencyDiskPathCacheEntry(diskPath, 0, 0, 0, 0);
            return;
        }

        if (currentScanFileCount <= 0 || (_options.IsIndexingInProgress?.Invoke() ?? false))
        {
            return;
        }

        _cache[key] = new SceneDependencyDiskPathCacheEntry(
            null,
            currentIndexCount,
            currentLazyMapCount,
            currentLoadedFileCount,
            currentScanFileCount);
    }

    private string? ResolveUncached(
        AssetsManager assetsManager,
        string trimmed,
        string leaf,
        List<string> candidates,
        string projectRoot,
        int currentScanFileCount)
    {
        var resolveExisting = _options.TryResolveExistingPath ?? DefaultTryResolveExistingPath;

        var direct = resolveExisting(trimmed);
        if (!string.IsNullOrEmpty(direct))
        {
            return direct;
        }

        if (_options.TryGetLazySourcePath != null)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var mapped = _options.TryGetLazySourcePath(candidates[i]);
                direct = resolveExisting(mapped);
                if (!string.IsNullOrEmpty(direct))
                {
                    return direct;
                }
            }
        }

        if (!string.IsNullOrEmpty(projectRoot))
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                if (candidate.IndexOf(':') >= 0)
                {
                    continue;
                }

                direct = resolveExisting(Path.Combine(projectRoot, candidate));
                if (!string.IsNullOrEmpty(direct))
                {
                    _options.RememberLazySourcePath?.Invoke(leaf, direct);
                    return direct;
                }
            }
        }

        var indexedMatch = TryResolveFromProjectIndex(assetsManager, leaf, candidates);
        if (!string.IsNullOrEmpty(indexedMatch))
        {
            return indexedMatch;
        }

        var sqliteMatch = TryResolveFromDependencyIndex(leaf, candidates, resolveExisting);
        if (!string.IsNullOrEmpty(sqliteMatch))
        {
            return sqliteMatch;
        }

        if (IsBuiltInUnityVirtualResourceName(leaf) && !string.IsNullOrEmpty(projectRoot) && Directory.Exists(projectRoot))
        {
            var builtInPath = TryFindBuiltInResourceInDirectoryTree(projectRoot, leaf, resolveExisting, checkAncestors: false);
            if (!string.IsNullOrEmpty(builtInPath))
            {
                _options.RememberLazySourcePath?.Invoke(leaf, builtInPath);
                return builtInPath;
            }
        }

        // When project scan already enumerated all files into lazy maps, skip recursive directory scans.
        var skipRecursiveScan = IsBuiltInUnityVirtualResourceName(leaf) || currentScanFileCount > 0;
        if (!skipRecursiveScan && !string.IsNullOrEmpty(leaf) && _options.FindSourceFileByNameInProjectRoot != null)
        {
            var found = _options.FindSourceFileByNameInProjectRoot(leaf);
            if (!string.IsNullOrEmpty(found))
            {
                _options.RememberLazySourcePath?.Invoke(leaf, found);
                return found;
            }
        }

        return null;
    }

    private string? TryResolveFromProjectIndex(AssetsManager assetsManager, string leaf, List<string> candidates)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            foreach (var handle in assetsManager.ProjectIndex.GetHandlesForFile(candidates[i]))
            {
                var indexedPath = _options.ResolveLazyHandleSourcePath != null
                    ? _options.ResolveLazyHandleSourcePath(handle)
                    : handle?.OriginalPath;
                if (!string.IsNullOrWhiteSpace(indexedPath) && File.Exists(indexedPath))
                {
                    _options.RememberLazySourcePath?.Invoke(leaf, indexedPath);
                    return indexedPath;
                }
            }
        }

        return null;
    }

    private string? TryResolveFromDependencyIndex(
        string leaf,
        List<string> candidates,
        Func<string?, string?> resolveExisting)
    {
        var dependencyIndex = _options.GetDependencyIndex?.Invoke();
        if (dependencyIndex == null)
        {
            return null;
        }

        var cacheFolder = _options.GetCacheFolderPath?.Invoke();
        if (string.IsNullOrWhiteSpace(cacheFolder))
        {
            return null;
        }

        var signature = _options.GetCacheSignature?.Invoke();
        if (string.IsNullOrWhiteSpace(signature))
        {
            return null;
        }

        var sqlitePaths = dependencyIndex.GetSourceFilePathsByNames(cacheFolder, signature, candidates);
        foreach (var kvp in sqlitePaths)
        {
            var resolved = resolveExisting(kvp.Value);
            if (!string.IsNullOrEmpty(resolved))
            {
                _options.RememberLazySourcePath?.Invoke(leaf, resolved);
                return resolved;
            }
        }

        return null;
    }

    private static string? TryFindBuiltInResourceInDirectoryTree(
        string dir,
        string externalLeaf,
        Func<string?, string?> resolveExisting,
        bool checkAncestors = true)
    {
        var directResources = resolveExisting(Path.Combine(dir, "Resources", externalLeaf));
        if (!string.IsNullOrEmpty(directResources))
        {
            return directResources;
        }

        try
        {
            if (Directory.Exists(dir))
            {
                foreach (var dataDir in Directory.EnumerateDirectories(dir, "*_Data", SearchOption.TopDirectoryOnly))
                {
                    var dataResources = resolveExisting(Path.Combine(dataDir, "Resources", externalLeaf));
                    if (!string.IsNullOrEmpty(dataResources))
                    {
                        return dataResources;
                    }
                }
            }
        }
        catch
        {
        }

        if (!checkAncestors)
        {
            return null;
        }

        try
        {
            var parent = Directory.GetParent(dir);
            for (var depth = 0; depth < 4 && parent != null; depth++, parent = parent.Parent)
            {
                var ancestorResources = resolveExisting(Path.Combine(parent.FullName, "Resources", externalLeaf));
                if (!string.IsNullOrEmpty(ancestorResources))
                {
                    return ancestorResources;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static string? TryFindSiblingInDataDirectories(
        string dir,
        string externalLeaf,
        Func<string?, string?> resolveExisting)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                foreach (var dataDir in Directory.EnumerateDirectories(dir, "*_Data", SearchOption.TopDirectoryOnly))
                {
                    var inDataDir = resolveExisting(Path.Combine(dataDir, externalLeaf));
                    if (!string.IsNullOrEmpty(inDataDir))
                    {
                        return inDataDir;
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }
}
