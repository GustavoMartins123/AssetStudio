#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal sealed class AssetDiskPathResolver
{
    private readonly record struct DiskPathCacheEntry(
        string? DiskPath,
        int IndexCountAtNegative,
        int LoadedFileCountAtNegative);

    private sealed class ExternalDiskPathKeyComparer : IEqualityComparer<(string ScopeKey, string FileName, string PathName)>
    {
        public static readonly ExternalDiskPathKeyComparer Instance = new();

        public bool Equals(
            (string ScopeKey, string FileName, string PathName) x,
            (string ScopeKey, string FileName, string PathName) y) =>
            PathComparer.Equals(x.ScopeKey, y.ScopeKey)
            && PathComparer.Equals(x.FileName, y.FileName)
            && PathComparer.Equals(x.PathName, y.PathName);

        public int GetHashCode((string ScopeKey, string FileName, string PathName) obj) =>
            HashCode.Combine(
                PathComparer.GetHashCode(obj.ScopeKey),
                PathComparer.GetHashCode(obj.FileName),
                PathComparer.GetHashCode(obj.PathName));
    }

    private readonly AssetsManager _mainAssetsManager;
    private readonly Func<string, string?> _resolveDiskPathByFileName;
    private readonly Func<bool>? _isProjectScanComplete;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly ConcurrentDictionary<string, DiskPathCacheEntry> _diskPathCache = new(PathComparer);
    private readonly ConcurrentDictionary<(string ScopeKey, string FileName, string PathName), DiskPathCacheEntry> _externalDiskPathCache =
        new(ExternalDiskPathKeyComparer.Instance);
    private readonly ConcurrentDictionary<string, string> _fullPathCache = new(PathComparer);

    public AssetDiskPathResolver(
        AssetsManager mainAssetsManager,
        Func<string, string?> resolveDiskPathByFileName,
        Func<bool>? isProjectScanComplete = null)
    {
        _mainAssetsManager = mainAssetsManager;
        _resolveDiskPathByFileName = resolveDiskPathByFileName;
        _isProjectScanComplete = isProjectScanComplete;
    }

    public string? ReferrerOriginalPath { get; set; }

    public string GetFullPathCached(string diskPath) =>
        _fullPathCache.GetOrAdd(diskPath, static p => Path.GetFullPath(p));

    public void Clear()
    {
        _diskPathCache.Clear();
        _externalDiskPathCache.Clear();
        _fullPathCache.Clear();
    }

    public static bool IsBuiltInUnityVirtualResourceName(string? serializedFileName)
    {
        string leaf = ExtractLeafFileName(serializedFileName);
        return !string.IsNullOrEmpty(leaf)
            && (string.Equals(leaf, "unity_builtin_extra", StringComparison.OrdinalIgnoreCase)
                || string.Equals(leaf, "unity default resources", StringComparison.OrdinalIgnoreCase));
    }

    public static string ExtractLeafFileName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string normalized = raw.Trim().Replace('\\', '/');
        if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["archive:/".Length..];
        }

        int lastSlash = normalized.LastIndexOf('/');
        return lastSlash >= 0 && lastSlash + 1 < normalized.Length
            ? normalized[(lastSlash + 1)..]
            : normalized;
    }

    public static List<string> BuildCandidateNames(string trimmed, out string leaf)
    {
        var list = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AddCandidateNamesOrdered(list, seen, trimmed);
        leaf = ExtractLeafFileName(trimmed);
        return list;
    }

    public static void AddCandidateNamesOrdered(List<string> list, HashSet<string> seen, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                list.Add(value);
            }
        }

        string trimmed = raw.Trim();
        Add(trimmed);

        string normalized = trimmed.Replace('\\', '/');
        if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["archive:/".Length..];
            Add(normalized);
        }

        int lastSlash = normalized.LastIndexOf('/');
        string leaf = lastSlash >= 0 && lastSlash + 1 < normalized.Length
            ? normalized[(lastSlash + 1)..]
            : normalized;
        Add(leaf);

        if (leaf.StartsWith("cab-", StringComparison.OrdinalIgnoreCase)
            && !leaf.StartsWith("CAB-", StringComparison.Ordinal))
        {
            Add("CAB-" + leaf[4..]);
        }
    }

    public string? ResolveDiskPathForSerializedFileName(string? serializedFileName) =>
        ResolveDiskPathForSerializedFileName(serializedFileName, ReferrerOriginalPath);

    public string? ResolveDiskPathForSerializedFileName(string? serializedFileName, string? referrerOriginalPath)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return null;
        }

        string trimmed = serializedFileName.Trim();
        string? playerDir = UnityPlayerScope.GetDataDirectory(referrerOriginalPath);
        string? scopeKey = playerDir
            ?? (!string.IsNullOrWhiteSpace(referrerOriginalPath)
                ? string.Concat("loose:", referrerOriginalPath.Trim())
                : null);
        string cacheKey = scopeKey != null ? string.Concat(scopeKey, "\0", trimmed) : trimmed;

        // Lock-free fast path for positive cache hits: skips _mainAssetsManager.loadLock entirely.
        if (_diskPathCache.TryGetValue(cacheKey, out var fastEntry) && !string.IsNullOrEmpty(fastEntry.DiskPath))
        {
            return fastEntry.DiskPath;
        }

        int currentIndexCount = _mainAssetsManager.ProjectIndex.Count;
        int currentLoadedFileCount = GetMainLoadedFileCount();

        if (TryGetCachedDiskPath(cacheKey, currentIndexCount, currentLoadedFileCount, out string? cached))
        {
            return cached;
        }

        var candidates = BuildCandidateNames(trimmed, out string leaf);
        string? leafCacheKey = !string.IsNullOrEmpty(leaf) && !string.Equals(leaf, trimmed, StringComparison.OrdinalIgnoreCase)
            ? (scopeKey != null ? string.Concat(scopeKey, "\0", leaf) : leaf)
            : null;
        if (leafCacheKey != null
            && TryGetCachedDiskPath(leafCacheKey, currentIndexCount, currentLoadedFileCount, out cached))
        {
            StoreDiskPathCacheEntry(cacheKey, cached, currentIndexCount, currentLoadedFileCount);
            return cached;
        }

        string? resolved = ResolveDiskPathUncached(candidates, leaf, referrerOriginalPath);
        StoreDiskPathCacheEntry(cacheKey, resolved, currentIndexCount, currentLoadedFileCount);
        if (leafCacheKey != null)
        {
            StoreDiskPathCacheEntry(leafCacheKey, resolved, currentIndexCount, currentLoadedFileCount);
        }

        return resolved;
    }

    public string? ResolveExternalDiskPath(FileIdentifier external, string? referrerOriginalPath)
    {
        string fileName = external.fileName ?? string.Empty;
        string pathName = external.pathName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(fileName) && string.IsNullOrWhiteSpace(pathName))
        {
            return null;
        }

        string? referrerDir = !string.IsNullOrWhiteSpace(referrerOriginalPath)
            ? Path.GetDirectoryName(referrerOriginalPath)
            : null;
        string? playerDir = UnityPlayerScope.GetDataDirectory(referrerOriginalPath);
        string scopeKey = playerDir != null
            ? (referrerDir != null ? string.Concat(playerDir, "\0", referrerDir) : playerDir)
            : (!string.IsNullOrWhiteSpace(referrerDir)
                ? string.Concat("dir:", referrerDir)
                : (!string.IsNullOrWhiteSpace(referrerOriginalPath)
                    ? string.Concat("loose:", referrerOriginalPath.Trim())
                    : string.Empty));
        var cacheKey = (scopeKey, fileName, pathName);

        if (_externalDiskPathCache.TryGetValue(cacheKey, out var fastEntry) && !string.IsNullOrEmpty(fastEntry.DiskPath))
        {
            return fastEntry.DiskPath;
        }

        int currentIndexCount = _mainAssetsManager.ProjectIndex.Count;
        int currentLoadedFileCount = GetMainLoadedFileCount();
        if (TryGetCachedDiskPath(_externalDiskPathCache, cacheKey, currentIndexCount, currentLoadedFileCount, out string? cached))
        {
            return cached;
        }

        string? resolved = ResolveExternalDiskPathUncached(external, referrerOriginalPath, referrerDir, playerDir);
        StoreDiskPathCacheEntry(_externalDiskPathCache, cacheKey, resolved, currentIndexCount, currentLoadedFileCount);
        return resolved;
    }

    private string? ResolveExternalDiskPathUncached(
        FileIdentifier external,
        string? referrerOriginalPath,
        string? referrerDir,
        string? player)
    {
        var candidates = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AddCandidateNamesOrdered(candidates, seen, external.fileName);
        AddCandidateNamesOrdered(candidates, seen, external.pathName);

        if (player != null)
        {
            string name = ExtractLeafFileName(external.fileName);
            if (string.IsNullOrEmpty(name))
            {
                name = ExtractLeafFileName(external.pathName);
            }

            if (IsBuiltInUnityVirtualResourceName(name))
            {
                var resource = Path.Join(player.Replace('/', Path.DirectorySeparatorChar), "Resources", name);
                return File.Exists(resource) ? resource : null;
            }

            if (!string.IsNullOrEmpty(name)
                && _mainAssetsManager.ProjectIndex.Arena.TryGetSourcePath(name, referrerOriginalPath, external.pathName, out var scoped))
            {
                return File.Exists(scoped) ? scoped : null;
            }

            if (string.IsNullOrEmpty(referrerDir))
            {
                return null;
            }

            if (!string.IsNullOrEmpty(external.pathName)
                && external.pathName.AsSpan().IndexOfAny('/', '\\') >= 0
                && !external.pathName.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                && !external.pathName.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
                && !external.pathName.StartsWith("Library\\", StringComparison.OrdinalIgnoreCase)
                && !external.pathName.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
                && !external.pathName.StartsWith("Resources\\", StringComparison.OrdinalIgnoreCase))
            {
                string normalizedExternalPath = external.pathName.Replace('\\', Path.DirectorySeparatorChar);
                string explicitTarget = Path.IsPathRooted(normalizedExternalPath)
                    ? normalizedExternalPath
                    : Path.GetFullPath(normalizedExternalPath, referrerDir);
                if (UnityPlayerScope.MatchesReference(referrerOriginalPath, external.pathName, explicitTarget)
                    && File.Exists(explicitTarget))
                {
                    return explicitTarget;
                }
            }

            if (string.IsNullOrEmpty(name) || name is "." or "..") return null;
            var local = Path.Join(referrerDir, name);
            return UnityPlayerScope.MatchesReference(referrerOriginalPath, external.pathName, local) && File.Exists(local) ? local : null;
        }

        if (!string.IsNullOrWhiteSpace(referrerDir))
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                string candidate = candidates[i];
                if (candidate.IndexOf(':') >= 0)
                {
                    continue;
                }

                string sibling = Path.Combine(referrerDir, candidate);
                if (File.Exists(sibling))
                {
                    return sibling;
                }
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            string? resolved = ResolveDiskPathForSerializedFileName(candidates[i], referrerOriginalPath);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return resolved;
            }
        }

        return null;
    }

    public bool TryGetAssetSource(Scene3DAssetRef asset, ClassIDType expectedType, out string fileName, out string? originalPath)
    {
        bool found = TryResolveIndexedOriginForAsset(asset.SourceFileName, asset.PathId, expectedType,
            out var indexedName, out originalPath, asset.AssetUniqueId, ReferrerOriginalPath);
        fileName = indexedName ?? asset.SourceFileName;
        return found || !AssetHandleKey.TryParseUniqueId(asset.AssetUniqueId, out _, out _, out _);
    }

    public bool TryResolveIndexedOriginForAsset(
        string serializedFileName,
        long pathId,
        ClassIDType expectedType,
        out string? originSerializedFileName,
        out string? originDiskPath,
        string? assetId = null) =>
        TryResolveIndexedOriginForAsset(
            serializedFileName,
            pathId,
            expectedType,
            out originSerializedFileName,
            out originDiskPath,
            assetId,
            referrerOriginalPath: null);

    public bool TryResolveIndexedOriginForAsset(
        string serializedFileName,
        long pathId,
        ClassIDType expectedType,
        out string? originSerializedFileName,
        out string? originDiskPath,
        string? assetId,
        string? referrerOriginalPath)
    {
        originSerializedFileName = null;
        originDiskPath = null;
        if (string.IsNullOrWhiteSpace(serializedFileName) || pathId == 0)
        {
            return false;
        }

        if (AssetHandleKey.TryParseUniqueId(assetId, out _, out _, out var assetPathId))
        {
            if (assetPathId != pathId)
            {
                return false;
            }

            var handle = _mainAssetsManager.ProjectIndex.GetHandle(assetId);
            if (handle != null)
            {
                if (expectedType != ClassIDType.UnknownType && handle.Type != expectedType)
                {
                    return false;
                }

                var path = handle.SourceFile?.originalPath;
                if (string.IsNullOrEmpty(path)) path = handle.OriginalPath;
                if (!string.IsNullOrEmpty(path))
                {
                    originSerializedFileName = handle.SerializedFileName;
                    originDiskPath = !Path.IsPathRooted(path) && !string.IsNullOrWhiteSpace(_mainAssetsManager.ProjectRoot)
                        ? Path.GetFullPath(path, _mainAssetsManager.ProjectRoot)
                        : path;
                    return true;
                }
            }

            // Before indexing completes, accept only a file with the requested identity.
            SerializedFile[] mainFiles;
            lock (_mainAssetsManager.loadLock)
            {
                mainFiles = _mainAssetsManager.assetsFileList.ToArray();
            }

            for (int f = 0; f < mainFiles.Length; f++)
            {
                var file = mainFiles[f];
                if (file != null
                    && string.Equals(file.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase)
                    && AssetHandle.BuildUniqueID(file, pathId) == assetId)
                {
                    originSerializedFileName = file.fileName;
                    originDiskPath = string.IsNullOrEmpty(file.originalPath) ? file.fullName : file.originalPath;
                    return true;
                }
            }

            var diskPath = ResolveDiskPathForSerializedFileName(serializedFileName, referrerOriginalPath);
            if (diskPath == null || AssetHandle.BuildUniqueID(serializedFileName, diskPath, pathId) != assetId)
            {
                return false;
            }

            originSerializedFileName = serializedFileName;
            originDiskPath = diskPath;
            return true;
        }

        var candidates = BuildCandidateNames(serializedFileName.Trim(), out _);
        for (int i = 0; i < candidates.Count; i++)
        {
            string? effectiveSource = referrerOriginalPath;
            string? externalPath = null;
            if (candidates[i].AsSpan().IndexOfAny('/', '\\') >= 0)
            {
                externalPath = candidates[i];
                if (effectiveSource == null && Path.IsPathFullyQualified(candidates[i]))
                {
                    effectiveSource = candidates[i];
                }
            }

            if (_mainAssetsManager.TryFindIndexedAssetForReference(
                effectiveSource,
                externalPath,
                candidates[i],
                pathId,
                out _,
                out var foundType,
                out _,
                out var origin)
                && (expectedType == ClassIDType.UnknownType || foundType == expectedType))
            {
                originSerializedFileName = origin.SerializedFileName;
                if (!string.IsNullOrWhiteSpace(origin.OriginalPath))
                {
                    if (File.Exists(origin.OriginalPath))
                    {
                        originDiskPath = origin.OriginalPath;
                    }
                    else if (!Path.IsPathRooted(origin.OriginalPath) && !string.IsNullOrWhiteSpace(_mainAssetsManager.ProjectRoot))
                    {
                        string combined = Path.Combine(_mainAssetsManager.ProjectRoot, origin.OriginalPath);
                        if (File.Exists(combined))
                        {
                            originDiskPath = combined;
                        }
                    }
                }
                return true;
            }
        }

        return false;
    }

    private int GetMainLoadedFileCount()
    {
        lock (_mainAssetsManager.loadLock)
        {
            return _mainAssetsManager.assetsFileList.Count;
        }
    }

    private bool TryGetCachedDiskPath(string key, int currentIndexCount, int currentLoadedFileCount, out string? diskPath) =>
        TryGetCachedDiskPath(_diskPathCache, key, currentIndexCount, currentLoadedFileCount, out diskPath);

    private void StoreDiskPathCacheEntry(string key, string? resolved, int currentIndexCount, int currentLoadedFileCount) =>
        StoreDiskPathCacheEntry(_diskPathCache, key, resolved, currentIndexCount, currentLoadedFileCount);

    private bool TryGetCachedDiskPath<TKey>(
        ConcurrentDictionary<TKey, DiskPathCacheEntry> cache,
        TKey key,
        int currentIndexCount,
        int currentLoadedFileCount,
        out string? diskPath)
        where TKey : notnull
    {
        if (cache.TryGetValue(key, out var entry))
        {
            if (!string.IsNullOrEmpty(entry.DiskPath))
            {
                diskPath = entry.DiskPath;
                return true;
            }

            // Only trust negative cache hits while scan is complete and neither ProjectIndex nor loaded files grew.
            bool scanComplete = _isProjectScanComplete == null || _isProjectScanComplete();
            if (scanComplete
                && entry.IndexCountAtNegative == currentIndexCount
                && entry.LoadedFileCountAtNegative == currentLoadedFileCount)
            {
                diskPath = null;
                return true;
            }
        }

        diskPath = null;
        return false;
    }

    private void StoreDiskPathCacheEntry<TKey>(
        ConcurrentDictionary<TKey, DiskPathCacheEntry> cache,
        TKey key,
        string? resolved,
        int currentIndexCount,
        int currentLoadedFileCount)
        where TKey : notnull
    {
        if (!string.IsNullOrEmpty(resolved))
        {
            cache[key] = new DiskPathCacheEntry(resolved, 0, 0);
            return;
        }

        // Never cache negative hits while project scanning/indexing is still running.
        if (_isProjectScanComplete != null && !_isProjectScanComplete())
        {
            return;
        }

        cache[key] = new DiskPathCacheEntry(null, currentIndexCount, currentLoadedFileCount);
    }

    private string? ResolveDiskPathUncached(List<string> candidates, string leaf, string? referrerOriginalPath)
    {
        for (int i = 0; i < candidates.Count; i++)
        {
            string candidate = candidates[i];
            if (TryFindMainLoadedFileDiskPath(candidate, referrerOriginalPath, out string? mainDiskPath))
            {
                return mainDiskPath;
            }
        }

        if (referrerOriginalPath != null)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                string candidate = candidates[i];
                if (TryFindProjectIndexDiskPath(candidate, referrerOriginalPath, out string? scopedIndexPath))
                {
                    return scopedIndexPath;
                }
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            string candidate = candidates[i];
            string? resolved = _resolveDiskPathByFileName(candidate);
            if (!string.IsNullOrWhiteSpace(resolved)
                && File.Exists(resolved)
                && (referrerOriginalPath == null || UnityPlayerScope.IsSamePlayer(referrerOriginalPath, resolved)))
            {
                return resolved;
            }
        }

        if (referrerOriginalPath == null)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                string candidate = candidates[i];
                if (TryFindProjectIndexDiskPath(candidate, referrerOriginalPath: null, out string? indexDiskPath))
                {
                    return indexDiskPath;
                }
            }
        }

        if (IsBuiltInUnityVirtualResourceName(leaf))
        {
            string? builtInPath = TryResolveBuiltInVirtualResourceDiskPath(leaf, referrerOriginalPath);
            if (!string.IsNullOrWhiteSpace(builtInPath))
            {
                return builtInPath;
            }
        }

        return null;
    }

    private string? TryResolveBuiltInVirtualResourceDiskPath(string leaf, string? referrerOriginalPath)
    {
        if (UnityPlayerScope.GetDataDirectory(referrerOriginalPath) is { } playerDir)
        {
            string playerCandidate = Path.Combine(playerDir.Replace('/', Path.DirectorySeparatorChar), "Resources", leaf);
            return File.Exists(playerCandidate) ? playerCandidate : null;
        }

        string? root = _mainAssetsManager.ProjectRoot;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return null;
        }

        string direct = Path.Combine(root, "Resources", leaf);
        if (File.Exists(direct))
        {
            return direct;
        }

        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(root, "*_Data", SearchOption.TopDirectoryOnly))
            {
                string candidate = Path.Combine(subDir, "Resources", leaf);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private bool TryFindMainLoadedFileDiskPath(string serializedFileName, string? referrerOriginalPath, out string? diskPath)
    {
        diskPath = null;
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return false;
        }

        if (referrerOriginalPath != null)
        {
            string leaf = ExtractLeafFileName(serializedFileName);
            string? match = null;
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            lock (_mainAssetsManager.loadLock)
            {
                var files = _mainAssetsManager.assetsFileList;
                for (int i = 0; i < files.Count; i++)
                {
                    var file = files[i];
                    if (file == null
                        || !string.Equals(file.fileName, leaf, StringComparison.OrdinalIgnoreCase)
                        || string.IsNullOrWhiteSpace(file.originalPath)
                        || !UnityPlayerScope.IsSamePlayer(referrerOriginalPath, file.originalPath))
                    {
                        continue;
                    }

                    if (match != null && !string.Equals(match, file.originalPath, pathComparison))
                    {
                        return false;
                    }
                    match = file.originalPath;
                }
            }

            if (match != null && File.Exists(match))
            {
                diskPath = match;
                return true;
            }
            return false;
        }

        if (_mainAssetsManager.TryFindSerializedFile(serializedFileName, null, out var mainSf)
            && mainSf != null
            && !string.IsNullOrWhiteSpace(mainSf.originalPath)
            && File.Exists(mainSf.originalPath))
        {
            diskPath = mainSf.originalPath;
            return true;
        }

        return false;
    }

    private bool TryFindProjectIndexDiskPath(string serializedFileName, string? referrerOriginalPath, out string? diskPath)
    {
        diskPath = null;
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return false;
        }

        string? projectRoot = _mainAssetsManager.ProjectRoot;
        string? effectiveSource = referrerOriginalPath;
        string? externalPath = null;
        if (serializedFileName.AsSpan().IndexOfAny('/', '\\') >= 0)
        {
            externalPath = serializedFileName;
            if (effectiveSource == null && Path.IsPathFullyQualified(serializedFileName))
            {
                effectiveSource = serializedFileName;
            }
        }

        if (_mainAssetsManager.ProjectIndex.Arena.TryGetSourcePath(serializedFileName, effectiveSource, externalPath, out var scopedPath)
            && ResolveExistingOriginPath(scopedPath, projectRoot) is { } existingScoped)
        {
            diskPath = existingScoped;
            return true;
        }

        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string? uniqueMatch = null;
        string[] originPaths = _mainAssetsManager.ProjectIndex.Arena.GetUniqueOriginPathsForFileName(serializedFileName);
        for (int i = 0; i < originPaths.Length; i++)
        {
            string? resolved = ResolveExistingOriginPath(originPaths[i], projectRoot);
            if (resolved == null)
            {
                continue;
            }

            if (effectiveSource != null && !UnityPlayerScope.MatchesReference(effectiveSource, externalPath, resolved))
            {
                continue;
            }

            if (uniqueMatch != null && !string.Equals(uniqueMatch, resolved, pathComparison))
            {
                return false;
            }
            uniqueMatch = resolved;
        }

        if (uniqueMatch != null)
        {
            diskPath = uniqueMatch;
            return true;
        }

        return false;
    }

    private static string? ResolveExistingOriginPath(string? candidatePath, string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return null;
        }

        if (File.Exists(candidatePath))
        {
            return candidatePath;
        }

        if (!Path.IsPathRooted(candidatePath) && !string.IsNullOrWhiteSpace(projectRoot))
        {
            string combined = Path.Combine(projectRoot, candidatePath);
            if (File.Exists(combined))
            {
                return combined;
            }
        }

        return null;
    }
}
