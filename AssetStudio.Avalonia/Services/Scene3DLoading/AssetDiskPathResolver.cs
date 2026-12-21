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

    private readonly AssetsManager _mainAssetsManager;
    private readonly Func<string, string?> _resolveDiskPathByFileName;
    private readonly Func<bool>? _isProjectScanComplete;
    private readonly ConcurrentDictionary<string, DiskPathCacheEntry> _diskPathCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _fullPathCache = new(StringComparer.OrdinalIgnoreCase);

    public AssetDiskPathResolver(
        AssetsManager mainAssetsManager,
        Func<string, string?> resolveDiskPathByFileName,
        Func<bool>? isProjectScanComplete = null)
    {
        _mainAssetsManager = mainAssetsManager;
        _resolveDiskPathByFileName = resolveDiskPathByFileName;
        _isProjectScanComplete = isProjectScanComplete;
    }

    public string GetFullPathCached(string diskPath) =>
        _fullPathCache.GetOrAdd(diskPath, static p => Path.GetFullPath(p));

    public void Clear()
    {
        _diskPathCache.Clear();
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

    public string? ResolveDiskPathForSerializedFileName(string? serializedFileName)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return null;
        }

        string trimmed = serializedFileName.Trim();

        // Lock-free fast path for positive cache hits: skips _mainAssetsManager.loadLock entirely.
        if (_diskPathCache.TryGetValue(trimmed, out var fastEntry) && !string.IsNullOrEmpty(fastEntry.DiskPath))
        {
            return fastEntry.DiskPath;
        }

        int currentIndexCount = _mainAssetsManager.ProjectIndex.Count;
        int currentLoadedFileCount = GetMainLoadedFileCount();

        if (TryGetCachedDiskPath(trimmed, currentIndexCount, currentLoadedFileCount, out string? cached))
        {
            return cached;
        }

        var candidates = BuildCandidateNames(trimmed, out string leaf);
        if (!string.IsNullOrEmpty(leaf)
            && !string.Equals(leaf, trimmed, StringComparison.OrdinalIgnoreCase)
            && TryGetCachedDiskPath(leaf, currentIndexCount, currentLoadedFileCount, out cached))
        {
            StoreDiskPathCacheEntry(trimmed, cached, currentIndexCount, currentLoadedFileCount);
            return cached;
        }

        string? resolved = ResolveDiskPathUncached(candidates, leaf);
        StoreDiskPathCacheEntry(trimmed, resolved, currentIndexCount, currentLoadedFileCount);
        if (!string.IsNullOrEmpty(leaf) && !string.Equals(leaf, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            StoreDiskPathCacheEntry(leaf, resolved, currentIndexCount, currentLoadedFileCount);
        }

        return resolved;
    }

    public string? ResolveExternalDiskPath(FileIdentifier external, string? referrerOriginalPath)
    {
        string? referrerDir = !string.IsNullOrWhiteSpace(referrerOriginalPath)
            ? Path.GetDirectoryName(referrerOriginalPath)
            : null;

        var candidates = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AddCandidateNamesOrdered(candidates, seen, external.fileName);
        AddCandidateNamesOrdered(candidates, seen, external.pathName);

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
            string? resolved = ResolveDiskPathForSerializedFileName(candidates[i]);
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
            out var indexedName, out originalPath, asset.AssetUniqueId);
        fileName = indexedName ?? asset.SourceFileName;
        return found || !AssetHandleKey.TryParseUniqueId(asset.AssetUniqueId, out _, out _, out _);
    }

    public bool TryResolveIndexedOriginForAsset(
        string serializedFileName,
        long pathId,
        ClassIDType expectedType,
        out string? originSerializedFileName,
        out string? originDiskPath,
        string? assetId = null)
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

            var diskPath = ResolveDiskPathForSerializedFileName(serializedFileName);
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
            if (_mainAssetsManager.TryFindIndexedAssetByFileNameAndPathId(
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

    private bool TryGetCachedDiskPath(string key, int currentIndexCount, int currentLoadedFileCount, out string? diskPath)
    {
        if (_diskPathCache.TryGetValue(key, out var entry))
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

    private void StoreDiskPathCacheEntry(string key, string? resolved, int currentIndexCount, int currentLoadedFileCount)
    {
        if (!string.IsNullOrEmpty(resolved))
        {
            _diskPathCache[key] = new DiskPathCacheEntry(resolved, 0, 0);
            return;
        }

        // Never cache negative hits while project scanning/indexing is still running.
        if (_isProjectScanComplete != null && !_isProjectScanComplete())
        {
            return;
        }

        _diskPathCache[key] = new DiskPathCacheEntry(null, currentIndexCount, currentLoadedFileCount);
    }

    private string? ResolveDiskPathUncached(List<string> candidates, string leaf)
    {
        for (int i = 0; i < candidates.Count; i++)
        {
            string candidate = candidates[i];
            if (TryFindMainLoadedFileDiskPath(candidate, out string? mainDiskPath))
            {
                return mainDiskPath;
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            string candidate = candidates[i];
            string? resolved = _resolveDiskPathByFileName(candidate);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return resolved;
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            string candidate = candidates[i];
            if (TryFindProjectIndexDiskPath(candidate, out string? indexDiskPath))
            {
                return indexDiskPath;
            }
        }

        if (IsBuiltInUnityVirtualResourceName(leaf))
        {
            string? builtInPath = TryResolveBuiltInVirtualResourceDiskPath(leaf);
            if (!string.IsNullOrWhiteSpace(builtInPath))
            {
                return builtInPath;
            }
        }

        return null;
    }

    private string? TryResolveBuiltInVirtualResourceDiskPath(string leaf)
    {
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

    private bool TryFindMainLoadedFileDiskPath(string serializedFileName, out string? diskPath)
    {
        diskPath = null;
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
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

    private bool TryFindProjectIndexDiskPath(string serializedFileName, out string? diskPath)
    {
        diskPath = null;
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return false;
        }

        string? projectRoot = _mainAssetsManager.ProjectRoot;
        foreach (var handle in _mainAssetsManager.ProjectIndex.GetHandlesForFile(serializedFileName))
        {
            string? candidatePath = handle.SourceFile?.originalPath;
            if (!string.IsNullOrWhiteSpace(candidatePath) && File.Exists(candidatePath))
            {
                diskPath = candidatePath;
                return true;
            }

            string? origPath = handle.OriginalPath;
            if (string.IsNullOrWhiteSpace(origPath))
            {
                continue;
            }

            if (File.Exists(origPath))
            {
                diskPath = origPath;
                return true;
            }

            if (!Path.IsPathRooted(origPath) && !string.IsNullOrWhiteSpace(projectRoot))
            {
                string combined = Path.Combine(projectRoot, origPath);
                if (File.Exists(combined))
                {
                    diskPath = combined;
                    return true;
                }
            }
        }

        return false;
    }
}
