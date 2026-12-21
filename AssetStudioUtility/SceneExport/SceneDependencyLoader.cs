using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using static AssetStudio.SceneGlbExporter;

namespace AssetStudio;

/// <summary>Tracks one scene dependency closure and its shared disk-load budget.</summary>
internal sealed class SceneDependencyLoader
{
    private readonly AssetsManager assetsManager;
    private readonly Func<string, string?>? resolveSourcePathByFileName;
    private readonly Action<string>? beforeLoadFile;
    private readonly CancellationToken cancellationToken;
    private readonly int effectiveMaxDepth;
    private readonly int effectiveBudget;

    private readonly SceneDependencyClosureResult result = new();
    private readonly HashSet<string> seedFileNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<SerializedFile> loadedFilesSet = new();
    private readonly HashSet<string> loadedFileNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> loadedDiskPaths;
    private readonly HashSet<string> resolvedDepsSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> missingDepsSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> initialDiskPaths = new();
    private readonly HashSet<string> searchDirectories;
    private readonly Dictionary<string, SerializedFile> existingByFileName = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string>? sqliteExternalPaths;
    private int newlyLoadedDiskFiles;

    private SceneDependencyLoader(AssetsManager assetsManager, Func<string, string?>? resolveSourcePathByFileName,
        Action<string>? beforeLoadFile, int maxDepth, int maxAdditionalFiles, CancellationToken cancellationToken)
    {
        this.assetsManager = assetsManager;
        this.resolveSourcePathByFileName = resolveSourcePathByFileName;
        this.beforeLoadFile = beforeLoadFile;
        this.cancellationToken = cancellationToken;
        effectiveMaxDepth = Math.Max(0, maxDepth);
        effectiveBudget = Math.Max(0, maxAdditionalFiles);
        var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        loadedDiskPaths = new HashSet<string>(pathComparer);
        searchDirectories = new HashSet<string>(pathComparer);
    }

    internal static SceneDependencyClosureResult Load(
        AssetsManager assetsManager,
        IReadOnlyList<SerializedFile> seedFiles,
        ISceneDependencyIndex? sqliteCache,
        string? cacheFolderPath,
        string? cacheSignature,
        string? projectRoot,
        Func<string, string?>? resolveSourcePathByFileName,
        Action<string>? beforeLoadFile,
        int maxDepth,
        int maxAdditionalFiles,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(seedFiles);
        var seeds = seedFiles.Where(static f => f != null).Distinct().ToList();
        if (seeds.Count == 0)
            return new SceneDependencyClosureResult();

        var loader = new SceneDependencyLoader(assetsManager, resolveSourcePathByFileName, beforeLoadFile,
            maxDepth, maxAdditionalFiles, cancellationToken);
        loader.Initialize(seeds, projectRoot);

        // Preserve precedence when several sources compete for the same remaining file budget.
        loader.LoadIndexedExternals(sqliteCache, cacheFolderPath, cacheSignature);
        loader.LoadLevelPairs(seeds);
        loader.TraverseExternals();
        loader.LoadAddressables(projectRoot);
        return loader.Finish();
    }

    private void Initialize(List<SerializedFile> validSeeds, string? projectRoot)
    {
        // Snapshot already-loaded files so we don't needlessly reload what is already in RAM.
        var existingSnapshot = SnapshotAssetsFiles(assetsManager);
        for (var i = 0; i < existingSnapshot.Length; i++)
        {
            var existing = existingSnapshot[i];
            if (existing?.reader != null && !string.IsNullOrWhiteSpace(existing.fileName))
            {
                existingByFileName.TryAdd(existing.fileName, existing);
            }
        }

        foreach (var seed in validSeeds)
        {
            TrackLoadedFile(seed, isSeed: true);
        }

        if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
        {
            searchDirectories.Add(SafeGetFullPath(projectRoot));
        }
    }

    private void LoadIndexedExternals(ISceneDependencyIndex? sqliteCache, string? cacheFolderPath, string? cacheSignature)
    {
        if (sqliteCache == null || string.IsNullOrWhiteSpace(cacheFolderPath)
            || string.IsNullOrWhiteSpace(cacheSignature) || seedFileNames.Count == 0 || effectiveMaxDepth == 0)
            return;

        var names = sqliteCache.GetTransitiveExternalFileNames(cacheFolderPath, cacheSignature, seedFileNames, effectiveMaxDepth);
        if (names.Count == 0)
            return;

        sqliteExternalPaths = sqliteCache.GetSourceFilePathsByNames(cacheFolderPath, cacheSignature, names);
        for (int i = 0; i < names.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = names[i];
            if (string.IsNullOrWhiteSpace(name) || IsStreamingSidecarExternal(name) || loadedFileNames.Contains(name))
                continue;

            if (existingByFileName.TryGetValue(name, out var existing))
            {
                TrackLoadedFile(existing, isSeed: false);
                continue;
            }

            if (!TryLoadExternal(name, null) && !IsBuiltInVirtualResourceExternal(name))
                missingDepsSet.Add(name);
        }
    }

    private void LoadLevelPairs(List<SerializedFile> seeds)
    {
        foreach (var seed in seeds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var pairedName in GetPairedLevelSharedAssetsFileNames(seed.fileName))
            {
                if (loadedFileNames.Contains(pairedName))
                    continue;

                if (existingByFileName.TryGetValue(pairedName, out var existing))
                    TrackLoadedFile(existing, isSeed: false);
                else
                    TryLoadExternal(pairedName, null);
            }
        }
    }

    private void TraverseExternals()
    {
        var queue = new Queue<(SerializedFile File, int Depth)>();
        var visited = new HashSet<SerializedFile>();
        bool Enqueue(SerializedFile file, int depth)
        {
            if (!visited.Add(file))
                return false;

            queue.Enqueue((file, depth));
            return true;
        }

        foreach (var file in result.AllLoadedFiles)
            Enqueue(file, 0);

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (current, depth) = queue.Dequeue();
            if (depth >= effectiveMaxDepth || current.m_Externals == null)
                continue;

            for (int i = 0; i < current.m_Externals.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var external = current.m_Externals[i];
                if (external == null)
                    continue;

                var name = NormalizeExternalLeafName(
                    !string.IsNullOrWhiteSpace(external.fileName) ? external.fileName : external.pathName);
                if (string.IsNullOrWhiteSpace(name) || IsStreamingSidecarExternal(name))
                    continue;

                if (loadedFileNames.Contains(name))
                {
                    if (!seedFileNames.Contains(name))
                        resolvedDepsSet.Add(name);
                    missingDepsSet.Remove(name);
                    continue;
                }

                if (existingByFileName.TryGetValue(name, out var existing))
                {
                    TrackLoadedFile(existing, isSeed: false);
                    missingDepsSet.Remove(name);
                    Enqueue(existing, depth + 1);
                    continue;
                }

                if (!TryLoadExternal(name, external.pathName))
                {
                    if (!IsBuiltInVirtualResourceExternal(name))
                        missingDepsSet.Add(name);
                    continue;
                }

                missingDepsSet.Remove(name);
                if (existingByFileName.TryGetValue(name, out var loaded) && Enqueue(loaded, depth + 1))
                    continue;

                // A bundle without a unique matching CAB can supply several new serialized files.
                foreach (var file in result.AllLoadedFiles)
                    Enqueue(file, depth + 1);
            }
        }
    }

    private void LoadAddressables(string? projectRoot)
    {
        if (initialDiskPaths.Count == 0 && string.IsNullOrWhiteSpace(projectRoot))
            return;

        var catalogs = AddressablesCatalogDependencyResolver.LoadCatalogsForFiles(initialDiskPaths, projectRoot);
        if (catalogs.Count > 0)
            result.AddressablesCatalogs.AddRange(catalogs);

        int remainingBudget = Math.Max(0, effectiveBudget - newlyLoadedDiskFiles);
        if (initialDiskPaths.Count == 0 || remainingBudget == 0)
            return;

        var addressablesDeps = AddressablesCatalogDependencyResolver.ResolveDependenciesForLoadedFiles(
            initialDiskPaths,
            result.AllLoadedFiles,
            loadedFileNames,
            maxDependencies: remainingBudget,
            projectRoot: projectRoot);

        for (var i = 0; i < addressablesDeps.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var depBundlePath = addressablesDeps[i];
            if (string.IsNullOrWhiteSpace(depBundlePath) || !File.Exists(depBundlePath))
            {
                continue;
            }

            var depLeaf = Path.GetFileName(depBundlePath);
            if (TryLoadDependencyDiskFile(depBundlePath, expectedFileName: null))
            {
                resolvedDepsSet.Add(depLeaf);
                missingDepsSet.Remove(depLeaf);
            }
        }
    }

    private SceneDependencyClosureResult Finish()
    {
        // Reconcile any external names that got satisfied by a multi-CAB Addressables bundle load.
        foreach (var loadedName in loadedFileNames)
        {
            missingDepsSet.Remove(loadedName);
        }

        result.ResolvedDependencies.AddRange(resolvedDepsSet.OrderBy(static s => s, StringComparer.Ordinal));
        result.MissingDependencies.AddRange(missingDepsSet.OrderBy(static s => s, StringComparer.Ordinal));
        return result;
    }

    private void TrackLoadedFile(SerializedFile sf, bool isSeed)
    {
        if (sf == null)
        {
            return;
        }

        if (loadedFilesSet.Add(sf))
        {
            result.AllLoadedFiles.Add(sf);
            if (!isSeed)
            {
                result.DependencyFiles.Add(sf);
            }
        }

        if (!string.IsNullOrWhiteSpace(sf.fileName))
        {
            loadedFileNames.Add(sf.fileName);
            if (isSeed)
            {
                seedFileNames.Add(sf.fileName);
            }
            else
            {
                resolvedDepsSet.Add(sf.fileName);
            }
        }

        var diskPath = ResolveExistingPath(sf.originalPath) ?? ResolveExistingPath(sf.fullName);
        if (!string.IsNullOrWhiteSpace(diskPath))
        {
            var full = SafeGetFullPath(diskPath);
            if (loadedDiskPaths.Add(full) && isSeed)
            {
                initialDiskPaths.Add(full);
            }

            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                searchDirectories.Add(dir);
            }
        }
    }

    private bool TryLoadExternal(string name, string? path)
    {
        var candidate = ResolveCandidateDiskPath(name, path);
        return !string.IsNullOrWhiteSpace(candidate) && TryLoadDependencyDiskFile(candidate, name);
    }

    private bool TryLoadDependencyDiskFile(string diskPath, string? expectedFileName)
    {
        if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath))
        {
            return false;
        }

        var fullPath = SafeGetFullPath(diskPath);
        if (loadedDiskPaths.Contains(fullPath))
        {
            return true;
        }

        if (newlyLoadedDiskFiles >= effectiveBudget)
        {
            return false;
        }

        try
        {
            AssetsManager.ThrowIfMemoryPressureTooHigh("scene dependency loading");
        }
        catch (MemoryPressureException)
        {
            return false;
        }

        try
        {
            beforeLoadFile?.Invoke(fullPath);
            if (assetsManager.LazyLoading)
            {
                assetsManager.LoadFilesForPreview(fullPath);
            }
            else
            {
                assetsManager.LoadFiles(fullPath);
            }

            if (!string.IsNullOrWhiteSpace(expectedFileName))
            {
                assetsManager.WaitForAssetsFileLoaded(expectedFileName, 3000);
            }

            newlyLoadedDiskFiles++;
            loadedDiskPaths.Add(fullPath);

            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                searchDirectories.Add(dir);
            }

            TrackFilesFromDisk(fullPath, expectedFileName);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Scene export could not load dependency '{Path.GetFileName(fullPath)}': {ex.Message}");
            return false;
        }
    }

    private void TrackFilesFromDisk(string fullPath, string? expectedFileName)
    {
        var afterSnapshot = SnapshotAssetsFiles(assetsManager);
        for (var i = 0; i < afterSnapshot.Length; i++)
        {
            var sf = afterSnapshot[i];
            if (sf == null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(sf.fileName))
            {
                existingByFileName[sf.fileName] = sf;
            }

            var sfOrig = ResolveExistingPath(sf.originalPath) ?? ResolveExistingPath(sf.fullName);
            if (!string.IsNullOrWhiteSpace(sfOrig)
                && string.Equals(SafeGetFullPath(sfOrig), fullPath, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            {
                TrackLoadedFile(sf, isSeed: false);
            }
            else if (!string.IsNullOrWhiteSpace(expectedFileName)
                && string.Equals(sf.fileName, expectedFileName, StringComparison.OrdinalIgnoreCase))
            {
                TrackLoadedFile(sf, isSeed: false);
            }
        }
    }

    private string? ResolveCandidateDiskPath(string externalName, string? externalPathName)
    {
        var leaf = NormalizeExternalLeafName(externalName);
        var altLeaf = NormalizeExternalLeafName(externalPathName);
        foreach (var candidate in new[] { leaf, altLeaf })
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            var path = FindByName(candidate);
            if (!string.IsNullOrWhiteSpace(path))
                return path;
        }

        return ResolveExistingPath(externalPathName);
    }

    private string? FindByName(string candidate)
    {
        if (sqliteExternalPaths != null && sqliteExternalPaths.TryGetValue(candidate, out var fromSqlite) && File.Exists(fromSqlite))
        {
            return fromSqlite;
        }

        if (resolveSourcePathByFileName != null)
        {
            var resolved = resolveSourcePathByFileName(candidate);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return resolved;
            }
        }

        var indexedPath = assetsManager.ProjectIndex
            .GetHandlesForFile(candidate)
            .Select(static h => h?.OriginalPath)
            .FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
        if (!string.IsNullOrWhiteSpace(indexedPath))
        {
            return indexedPath;
        }

        foreach (var dir in searchDirectories)
        {
            var direct = ResolveExistingPath(Path.Combine(dir, candidate));
            if (!string.IsNullOrEmpty(direct))
            {
                return direct;
            }
        }

        return IsBuiltInVirtualResourceExternal(candidate)
            ? TryResolveBuiltInResourceInSearchDirectories(candidate)
            : TryResolveInDataDirectories(candidate);
    }

    private string? TryResolveInDataDirectories(string candidate)
    {
        foreach (var dir in searchDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (var dataDir in Directory.EnumerateDirectories(dir, "*_Data", SearchOption.TopDirectoryOnly))
                {
                    var inDataDir = ResolveExistingPath(Path.Combine(dataDir, candidate));
                    if (!string.IsNullOrEmpty(inDataDir))
                    {
                        return inDataDir;
                    }
                }
            }
            catch
            {
            }
        }
        return null;
    }

    private string? TryResolveBuiltInResourceInSearchDirectories(string candidate)
    {
        foreach (var dir in searchDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            var directResources = ResolveExistingPath(Path.Combine(dir, "Resources", candidate));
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
                        var dataResources = ResolveExistingPath(Path.Combine(dataDir, "Resources", candidate));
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

            // Bundles inside *_Data/StreamingAssets/... sit beneath the *_Data directory that owns Resources/.
            try
            {
                var parent = Directory.GetParent(dir);
                for (var depth = 0; depth < 4 && parent != null; depth++, parent = parent.Parent)
                {
                    var ancestorResources = ResolveExistingPath(Path.Combine(parent.FullName, "Resources", candidate));
                    if (!string.IsNullOrEmpty(ancestorResources))
                    {
                        return ancestorResources;
                    }
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static string? ResolveExistingPath(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        try
        {
            return File.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    private static string SafeGetFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }
}
