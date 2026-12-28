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
    private sealed class OwnerLeafComparer(StringComparer ownerComparer) : IEqualityComparer<(string OwnerKey, string Leaf)>
    {
        public bool Equals((string OwnerKey, string Leaf) x, (string OwnerKey, string Leaf) y) =>
            ownerComparer.Equals(x.OwnerKey, y.OwnerKey)
            && StringComparer.OrdinalIgnoreCase.Equals(x.Leaf, y.Leaf);

        public int GetHashCode((string OwnerKey, string Leaf) obj) =>
            HashCode.Combine(
                ownerComparer.GetHashCode(obj.OwnerKey ?? string.Empty),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Leaf ?? string.Empty));
    }

    private readonly AssetsManager assetsManager;
    private readonly string sourcePath;
    private readonly string sourceOwnerKey;
    private readonly Func<string, string?>? resolveSourcePathByFileName;
    private readonly Action<string>? beforeLoadFile;
    private readonly CancellationToken cancellationToken;
    private readonly int effectiveMaxDepth;
    private readonly int effectiveBudget;

    private readonly SceneDependencyClosureResult result = new();
    private readonly StringComparer pathComparer;
    private readonly HashSet<string> seedFileNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<SerializedFile> loadedFilesSet = new();
    private readonly HashSet<string> loadedFileNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string OwnerKey, string Leaf)> loadedOwnerAndLeaf;
    private readonly HashSet<string> loadedDiskPaths;
    private readonly HashSet<string> resolvedDepsSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> missingDepsSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> initialDiskPaths = new();
    private readonly HashSet<string> searchDirectories;
    private readonly Dictionary<(string OwnerKey, string Leaf), SerializedFile> existingByOwnerAndLeaf;
    private Dictionary<string, string>? sqliteExternalPaths;
    private int newlyLoadedDiskFiles;

    private SceneDependencyLoader(AssetsManager assetsManager, string sourcePath, Func<string, string?>? resolveSourcePathByFileName,
        Action<string>? beforeLoadFile, int maxDepth, int maxAdditionalFiles, CancellationToken cancellationToken)
    {
        this.assetsManager = assetsManager;
        this.sourcePath = sourcePath;
        this.resolveSourcePathByFileName = resolveSourcePathByFileName;
        this.beforeLoadFile = beforeLoadFile;
        this.cancellationToken = cancellationToken;
        effectiveMaxDepth = Math.Max(0, maxDepth);
        effectiveBudget = Math.Max(0, maxAdditionalFiles);
        pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var ownerLeafComparer = new OwnerLeafComparer(pathComparer);
        loadedOwnerAndLeaf = new HashSet<(string OwnerKey, string Leaf)>(ownerLeafComparer);
        existingByOwnerAndLeaf = new Dictionary<(string OwnerKey, string Leaf), SerializedFile>(ownerLeafComparer);
        loadedDiskPaths = new HashSet<string>(pathComparer);
        searchDirectories = new HashSet<string>(pathComparer);
        sourceOwnerKey = ResolveOwnerKey(sourcePath);
    }

    private static string ResolveOwnerKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        var dataDir = UnityPlayerScope.GetDataDirectory(path);
        return dataDir ?? SafeGetFullPath(path).Replace('\\', '/').TrimEnd('/');
    }

    private static string ResolveTargetOwnerKey(string? ownerPath, string? externalPath)
    {
        if (string.IsNullOrEmpty(externalPath)
            || externalPath.AsSpan().IndexOfAny('/', '\\') < 0
            || externalPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
            || externalPath.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
            || externalPath.StartsWith("Library\\", StringComparison.OrdinalIgnoreCase)
            || externalPath.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
            || externalPath.StartsWith("Resources\\", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveOwnerKey(ownerPath);
        }

        if (string.IsNullOrWhiteSpace(ownerPath))
            return ResolveOwnerKey(externalPath);

        try
        {
            string extNormalized = externalPath.Replace('\\', Path.DirectorySeparatorChar);
            string? dir = Path.GetDirectoryName(ownerPath);
            if (!string.IsNullOrEmpty(dir))
            {
                string target = Path.GetFullPath(extNormalized, Path.GetFullPath(dir));
                return ResolveOwnerKey(target);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
        }

        return ResolveOwnerKey(externalPath);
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

        var source = SceneDependencyScope.Origin(seeds[0]);
        SceneDependencyScope.ValidateSeeds(seeds, source);
        projectRoot = UnityPlayerScope.GetDataDirectory(source) ?? projectRoot;
        var loader = new SceneDependencyLoader(assetsManager, source, resolveSourcePathByFileName, beforeLoadFile,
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
                existingByOwnerAndLeaf.TryAdd((ResolveOwnerKey(SceneDependencyScope.Origin(existing)), existing.fileName), existing);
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

        var scoped = sqliteCache as IScopedSceneDependencyIndex;
        if (scoped != null && !string.IsNullOrWhiteSpace(sourcePath))
            sqliteCache = scoped.ForSource(sourcePath);
        var names = sqliteCache.GetTransitiveExternalFileNames(cacheFolderPath, cacheSignature, seedFileNames, effectiveMaxDepth);
        if (names.Count == 0)
            return;

        sqliteExternalPaths = sqliteCache.GetSourceFilePathsByNames(cacheFolderPath, cacheSignature, names);
        for (int i = 0; i < names.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = names[i];
            if (string.IsNullOrWhiteSpace(name))
                continue;

            bool isPath = name.AsSpan().IndexOfAny('/', '\\') >= 0;
            var leaf = isPath ? NormalizeExternalLeafName(name) : name;
            if (string.IsNullOrWhiteSpace(leaf) || IsStreamingSidecarExternal(leaf))
                continue;

            if (scoped != null && sqliteExternalPaths.TryGetValue(name, out var indexedPath))
            {
                var indexedOwnerKey = ResolveOwnerKey(indexedPath);
                if (loadedOwnerAndLeaf.Contains((indexedOwnerKey, leaf)))
                    continue;
                if (existingByOwnerAndLeaf.TryGetValue((indexedOwnerKey, leaf), out var indexedFile)
                    && pathComparer.Equals(SceneDependencyScope.Origin(indexedFile), indexedPath))
                    TrackLoadedFile(indexedFile, isSeed: false);
                else if (!TryLoadDependencyDiskFile(indexedPath, leaf) && !IsBuiltInVirtualResourceExternal(leaf))
                    missingDepsSet.Add(name);
                continue;
            }

            var targetOwnerKey = isPath ? ResolveOwnerKey(name) : sourceOwnerKey;
            if (loadedOwnerAndLeaf.Contains((targetOwnerKey, leaf)))
                continue;

            if (existingByOwnerAndLeaf.TryGetValue((targetOwnerKey, leaf), out var existing)
                && (isPath ? pathComparer.Equals(SafeGetFullPath(SceneDependencyScope.Origin(existing)), SafeGetFullPath(name))
                    : UnityPlayerScope.IsSamePlayer(sourcePath, SceneDependencyScope.Origin(existing))))
                TrackLoadedFile(existing, isSeed: false);
            else if (isPath && File.Exists(name))
            {
                if (!TryLoadDependencyDiskFile(name, leaf) && !IsBuiltInVirtualResourceExternal(leaf))
                    missingDepsSet.Add(name);
            }
            else if (!TryLoadExternal(leaf, isPath ? name : null) && !IsBuiltInVirtualResourceExternal(leaf))
                missingDepsSet.Add(name);
        }
    }

    private void LoadLevelPairs(List<SerializedFile> seeds)
    {
        foreach (var seed in seeds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var seedOwner = SceneDependencyScope.Origin(seed);
            var seedOwnerKey = ResolveOwnerKey(seedOwner);
            foreach (var pairedName in GetPairedLevelSharedAssetsFileNames(seed.fileName))
            {
                if (loadedOwnerAndLeaf.Contains((seedOwnerKey, pairedName)))
                    continue;

                if (existingByOwnerAndLeaf.TryGetValue((seedOwnerKey, pairedName), out var existing))
                    TrackLoadedFile(existing, isSeed: false);
                else
                    TryLoadExternal(pairedName, null, seedOwner);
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

                var owner = SceneDependencyScope.Origin(current);
                var targetOwnerKey = ResolveTargetOwnerKey(owner, external.pathName);
                var ownerLeaf = (targetOwnerKey, name);
                if (loadedOwnerAndLeaf.Contains(ownerLeaf)
                    && existingByOwnerAndLeaf.TryGetValue(ownerLeaf, out var known)
                    && UnityPlayerScope.MatchesReference(owner, external.pathName, SceneDependencyScope.Origin(known)))
                {
                    if (!seedFileNames.Contains(name) || !pathComparer.Equals(targetOwnerKey, sourceOwnerKey))
                        resolvedDepsSet.Add(name);
                    missingDepsSet.Remove(name);
                    continue;
                }

                if (existingByOwnerAndLeaf.TryGetValue(ownerLeaf, out var existing)
                    && UnityPlayerScope.MatchesReference(owner, external.pathName, SceneDependencyScope.Origin(existing)))
                {
                    TrackLoadedFile(existing, isSeed: false);
                    missingDepsSet.Remove(name);
                    Enqueue(existing, depth + 1);
                    continue;
                }

                if (!TryLoadExternal(name, external.pathName, owner))
                {
                    if (!IsBuiltInVirtualResourceExternal(name))
                        missingDepsSet.Add(name);
                    continue;
                }

                missingDepsSet.Remove(name);
                if (existingByOwnerAndLeaf.TryGetValue(ownerLeaf, out var loaded) && Enqueue(loaded, depth + 1))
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
            if (string.IsNullOrWhiteSpace(depBundlePath) || !File.Exists(depBundlePath)
                || !UnityPlayerScope.IsSamePlayer(sourcePath, depBundlePath))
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
            var sfOwnerKey = ResolveOwnerKey(SceneDependencyScope.Origin(sf));
            loadedOwnerAndLeaf.Add((sfOwnerKey, sf.fileName));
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

    private bool TryLoadExternal(string name, string? path, string? owner = null)
    {
        var candidate = ResolveCandidateDiskPath(name, path, owner ?? sourcePath);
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

            TrackFilesFromDisk(fullPath);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Scene export could not load dependency '{Path.GetFileName(fullPath)}': {ex.Message}");
            return false;
        }
    }

    private void TrackFilesFromDisk(string fullPath)
    {
        var afterSnapshot = SnapshotAssetsFiles(assetsManager);
        for (var i = 0; i < afterSnapshot.Length; i++)
        {
            var sf = afterSnapshot[i];
            if (sf == null)
            {
                continue;
            }

            var origin = SceneDependencyScope.Origin(sf);
            if (!string.IsNullOrEmpty(origin)
                && string.Equals(SafeGetFullPath(origin), fullPath, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(sf.fileName))
                    existingByOwnerAndLeaf[(ResolveOwnerKey(origin), sf.fileName)] = sf;
                TrackLoadedFile(sf, isSeed: false);
            }
        }
    }

    private string? ResolveCandidateDiskPath(string externalName, string? externalPathName, string owner)
    {
        var leaf = NormalizeExternalLeafName(externalName);
        var altLeaf = NormalizeExternalLeafName(externalPathName);
        foreach (var candidate in new[] { leaf, altLeaf })
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            var path = FindByName(candidate, owner, externalPathName);
            if (!string.IsNullOrWhiteSpace(path))
                return path;
        }

        return null;
    }

    private string? FindByName(string candidate, string owner, string? externalPath)
    {
        bool Matches(string file) => UnityPlayerScope.MatchesReference(owner, externalPath, file);
        if (sqliteExternalPaths != null && sqliteExternalPaths.TryGetValue(candidate, out var fromSqlite)
            && Matches(fromSqlite) && File.Exists(fromSqlite))
        {
            return fromSqlite;
        }

        if (resolveSourcePathByFileName != null)
        {
            var resolved = resolveSourcePathByFileName(candidate);
            if (!string.IsNullOrWhiteSpace(resolved) && Matches(resolved) && File.Exists(resolved))
            {
                return resolved;
            }
        }

        var indexedPath = assetsManager.ProjectIndex
            .GetHandlesForFile(candidate)
            .Select(static h => h?.OriginalPath)
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && Matches(p) && File.Exists(p));
        if (!string.IsNullOrWhiteSpace(indexedPath))
        {
            return indexedPath;
        }

        foreach (var dir in searchDirectories)
        {
            var direct = ResolveExistingPath(Path.Combine(dir, candidate));
            if (!string.IsNullOrEmpty(direct) && Matches(direct))
            {
                return direct;
            }
        }

        return IsBuiltInVirtualResourceExternal(candidate)
            ? TryResolveBuiltInResourceInSearchDirectories(candidate, owner, externalPath)
            : TryResolveInDataDirectories(candidate, owner, externalPath);
    }

    private static bool HasExplicitExternalPath(string? externalPath) =>
        !string.IsNullOrEmpty(externalPath)
        && externalPath.AsSpan().IndexOfAny('/', '\\') >= 0
        && !externalPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
        && !externalPath.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
        && !externalPath.StartsWith("Library\\", StringComparison.OrdinalIgnoreCase)
        && !externalPath.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
        && !externalPath.StartsWith("Resources\\", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> EnumeratePlayerDataDirectories(string dir)
    {
        foreach (var dataDir in Directory.EnumerateDirectories(dir, "*_Data", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(Path.GetFileName(dataDir), "il2cpp_data", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            yield return dataDir;
        }

        var plainData = Path.Combine(dir, "Data");
        if (Directory.Exists(plainData))
        {
            yield return plainData;
        }
    }

    private string? TryResolveInDataDirectories(string candidate, string owner, string? externalPath)
    {
        bool ownerHasPlayer = UnityPlayerScope.HasPlayer(owner);
        bool externalHasRelativePath = HasExplicitExternalPath(externalPath);
        string? uniqueMatch = null;
        foreach (var dir in searchDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (var dataDir in EnumeratePlayerDataDirectories(dir))
                {
                    var inDataDir = ResolveExistingPath(Path.Combine(dataDir, candidate));
                    if (string.IsNullOrEmpty(inDataDir))
                    {
                        continue;
                    }

                    if (ownerHasPlayer || externalHasRelativePath)
                    {
                        if (UnityPlayerScope.MatchesReference(owner, externalPath, inDataDir))
                        {
                            return inDataDir;
                        }
                        continue;
                    }

                    if (uniqueMatch != null && !pathComparer.Equals(SafeGetFullPath(uniqueMatch), SafeGetFullPath(inDataDir)))
                    {
                        return null;
                    }
                    uniqueMatch = inDataDir;
                }
            }
            catch
            {
            }
        }
        return uniqueMatch;
    }

    private string? TryResolveBuiltInResourceInSearchDirectories(string candidate, string owner, string? externalPath)
    {
        bool ownerHasPlayer = UnityPlayerScope.HasPlayer(owner);
        bool externalHasRelativePath = HasExplicitExternalPath(externalPath);
        string? uniqueMatch = null;
        bool TryAccept(string? candidatePath, out string? immediate)
        {
            immediate = null;
            if (string.IsNullOrEmpty(candidatePath))
            {
                return true;
            }

            if (ownerHasPlayer || externalHasRelativePath)
            {
                if (UnityPlayerScope.MatchesReference(owner, externalPath, candidatePath))
                {
                    immediate = candidatePath;
                }
                return true;
            }

            if (uniqueMatch != null && !pathComparer.Equals(SafeGetFullPath(uniqueMatch), SafeGetFullPath(candidatePath)))
            {
                uniqueMatch = null;
                return false;
            }
            uniqueMatch = candidatePath;
            return true;
        }

        foreach (var dir in searchDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            var directResources = ResolveExistingPath(Path.Combine(dir, "Resources", candidate));
            if (!TryAccept(directResources, out var directHit))
            {
                return null;
            }
            if (directHit != null)
            {
                return directHit;
            }

            try
            {
                if (Directory.Exists(dir))
                {
                    foreach (var dataDir in EnumeratePlayerDataDirectories(dir))
                    {
                        var dataResources = ResolveExistingPath(Path.Combine(dataDir, "Resources", candidate));
                        if (!TryAccept(dataResources, out var dataHit))
                        {
                            return null;
                        }
                        if (dataHit != null)
                        {
                            return dataHit;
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
                    if (!TryAccept(ancestorResources, out var ancestorHit))
                    {
                        return null;
                    }
                    if (ancestorHit != null)
                    {
                        return ancestorHit;
                    }
                }
            }
            catch
            {
            }
        }

        return uniqueMatch;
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
