using System;
using System.IO;
using System.Security.Cryptography;

namespace AssetStudio.Modding
{
    internal static class ProjectCacheStorage
    {
        internal static string GetFolderCacheKey(string folderPath)
        {
            return SQLiteProjectIndexCache.GetFolderCacheKey(folderPath);
        }

        internal static string GetFolderCacheKey(string folderPath, bool caseSensitive)
        {
            return SQLiteProjectIndexCache.GetFolderCacheKey(folderPath, caseSensitive);
        }

        internal static string GetDecompressedBundleScopeKey(string folderPath)
        {
            return GetDecompressedBundleScopeKey(folderPath, caseSensitive: OperatingSystem.IsLinux());
        }

        internal static string GetDecompressedBundleScopeKey(string folderPath, bool caseSensitive) =>
            SQLiteProjectIndexCache.GetDecompressedBundleScopeKey(folderPath, caseSensitive);

        internal static string ResolveCacheFolderPath(string? loadFolderPath, string? projectRoot)
        {
            if (!string.IsNullOrWhiteSpace(loadFolderPath) && Directory.Exists(loadFolderPath))
            {
                return loadFolderPath;
            }

            if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
            {
                return projectRoot;
            }

            return string.Empty;
        }

        internal static void DeleteDecompressedCacheFolder(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return;
            }

            var cacheRoot = DecompressedBundleCache.GetDefaultCacheBaseDirectory();
            var legacyDirectory = Path.Combine(cacheRoot, GetFolderCacheKey(folderPath));
            DeleteDirectoryInsideRoot(cacheRoot, legacyDirectory);

            var scopedDirectory = Path.Combine(cacheRoot, GetDecompressedBundleScopeKey(folderPath));
            DeleteDirectoryInsideRoot(cacheRoot, scopedDirectory);
        }

        internal static void DeletePreviewCacheFolder(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return;
            }

            var cacheRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AssetStudio",
                "PreviewCache");
            var targetDirectory = Path.Combine(cacheRoot, GetFolderCacheKey(folderPath));
            DeleteDirectoryInsideRoot(cacheRoot, targetDirectory);
        }

        internal static void ClearProjectCache(SQLiteProjectIndexCache sqliteCache, string folderPath)
        {
            ClearProjectCache(sqliteCache, folderPath, clearGlobalCaches: true);
        }

        internal static void ClearProjectCache(SQLiteProjectIndexCache sqliteCache, string folderPath, bool clearGlobalCaches)
        {
            ArgumentNullException.ThrowIfNull(sqliteCache);
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                throw new ArgumentException("Folder path must not be empty.", nameof(folderPath));
            }

            ProjectPreviewCache.CancelAndDrainForProject(folderPath);
            var observability = new CacheObservabilityService(
                indexCacheRoot: sqliteCache.CacheDirectory,
                caseSensitivePaths: sqliteCache.CaseSensitivePaths);
            observability.SafeClearProjectCache(sqliteCache, folderPath);
            sqliteCache.DeleteIndexCache(folderPath);
            if (clearGlobalCaches)
            {
                SpriteHelper.ClearAtlasCache();
                AssetExportHelper.ClearShaderGuidCache();
            }
        }

        internal static string GetPreviewCacheRoot(string folderPath)
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AssetStudio",
                "PreviewCache",
                GetFolderCacheKey(folderPath));
        }

        internal static string GetPreviewCachePayloadPath(string folderPath, string hash)
        {
            return GetPreviewCachePayloadPath(folderPath, hash, ".meshpreview");
        }

        internal static string GetPreviewCachePayloadPath(string folderPath, string hash, string extension)
        {
            var safeHash = string.IsNullOrWhiteSpace(hash) ? "empty" : hash.ToLowerInvariant();
            var prefix = safeHash.Length >= 2 ? safeHash.Substring(0, 2) : "00";
            var safeExtension = string.IsNullOrWhiteSpace(extension) ? ".cache" : extension;
            if (!safeExtension.StartsWith(".", StringComparison.Ordinal))
            {
                safeExtension = "." + safeExtension;
            }

            return Path.Combine(GetPreviewCacheRoot(folderPath), prefix, safeHash + safeExtension);
        }

        internal static string ComputeSha256Hex(byte[] bytes)
        {
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }

        internal static bool IsPathInsideDirectory(string root, string path)
        {
            return IsPathInsideDirectory(root, path, caseSensitive: OperatingSystem.IsLinux());
        }

        internal static bool IsPathInsideDirectory(string root, string path, bool caseSensitive)
        {
            var rootFullPath = SQLiteProjectIndexCache.TrimTrailingDirectorySeparatorsPreservingRoot(Path.GetFullPath(root));
            if (!rootFullPath.EndsWith(Path.DirectorySeparatorChar) && !rootFullPath.EndsWith(Path.AltDirectorySeparatorChar))
            {
                rootFullPath += Path.DirectorySeparatorChar;
            }

            var targetFullPath = Path.GetFullPath(path);
            var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return targetFullPath.StartsWith(rootFullPath, comparison);
        }

        internal static void DeleteDirectoryInsideRoot(string root, string targetDirectory)
        {
            DeleteDirectoryInsideRoot(root, targetDirectory, caseSensitive: OperatingSystem.IsLinux());
        }

        internal static void DeleteDirectoryInsideRoot(string root, string targetDirectory, bool caseSensitive)
        {
            if (!IsPathInsideDirectory(root, targetDirectory, caseSensitive))
            {
                throw new InvalidOperationException("Refusing to delete a cache directory outside the AssetStudio cache root.");
            }

            var targetFullPath = Path.GetFullPath(targetDirectory);
            if (!Directory.Exists(targetFullPath))
            {
                return;
            }

            if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(root, targetFullPath, allowEqualRoot: false, caseSensitive))
            {
                throw new InvalidOperationException("Refusing to delete a cache directory outside the AssetStudio cache root or through a reparse point.");
            }

            var observability = new CacheObservabilityService(caseSensitivePaths: caseSensitive);
            observability.SafeClearPaths(root, new[] { targetFullPath });
        }
    }
}
