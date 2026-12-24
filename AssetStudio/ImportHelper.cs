using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using AssetStudio.Storage;

namespace AssetStudio
{
    public static class ImportHelper
    {
        /// <summary>Additional decompressed size limit for a standalone GZip or Brotli read.</summary>
        public static long MaxDecompressedSize { get; set; } = AssetReaderLimits.DefaultMaxNestedContainerExtractedBytes;

        private static readonly StringComparer PathKeyComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        private static readonly StringComparison PathKeyComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        private static readonly ConcurrentDictionary<string, string> MergedSplitFallbackPaths =
            new ConcurrentDictionary<string, string>(PathKeyComparer);
        private static readonly ConcurrentDictionary<string, byte> SessionStagingTempFiles =
            new ConcurrentDictionary<string, byte>(PathKeyComparer);
        private static readonly ConcurrentDictionary<string, byte> SessionFallbackFiles =
            new ConcurrentDictionary<string, byte>(PathKeyComparer);
        private static readonly ConcurrentDictionary<string, byte> SessionFallbackDirs =
            new ConcurrentDictionary<string, byte>(PathKeyComparer);

        public static void ClearMergedSplitFallbackPaths() => MergedSplitFallbackPaths.Clear();

        /// <summary>
        /// Best-effort cleanup of split-merge staging files and temporary merged fallback artifacts
        /// created by the current session, plus any empty split-merge temp directories.
        /// </summary>
        public static void CleanupSessionTempArtifacts()
        {
            foreach (var tempFile in SessionStagingTempFiles.Keys.ToArray())
            {
                SessionStagingTempFiles.TryRemove(tempFile, out _);
                TryDeleteFile(tempFile);
            }

            var fallbackFilesToDelete = new HashSet<string>(PathKeyComparer);
            foreach (var fallbackFile in SessionFallbackFiles.Keys.ToArray())
            {
                SessionFallbackFiles.TryRemove(fallbackFile, out _);
                fallbackFilesToDelete.Add(fallbackFile);
            }

            foreach (var kvp in MergedSplitFallbackPaths.ToArray())
            {
                if (MergedSplitFallbackPaths.TryRemove(kvp.Key, out var mapped) && !string.IsNullOrEmpty(mapped))
                {
                    fallbackFilesToDelete.Add(mapped);
                }
            }

            foreach (var file in fallbackFilesToDelete)
            {
                TryDeleteFile(file);
            }

            foreach (var dir in SessionFallbackDirs.Keys.ToArray())
            {
                SessionFallbackDirs.TryRemove(dir, out _);
                TryDeleteDirectoryIfEmpty(dir);
            }

            var splitMergeRoot = Path.Combine(Path.GetTempPath(), "AssetStudio", "SplitMerge");
            TryDeleteEmptySubdirectoriesAndRoot(splitMergeRoot);

            var stagingRoot = Path.Combine(Path.GetTempPath(), "AssetStudio_SplitStaging");
            TryDeleteDirectoryIfEmpty(stagingRoot);

            try
            {
                var routedTemp = TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false);
                TryDeleteEmptySubdirectoriesAndRoot(Path.Combine(routedTemp, "SplitMerge"));
                TryDeleteDirectoryIfEmpty(Path.Combine(routedTemp, "SplitStaging"));
            }
            catch
            {
                // Ignore best-effort cleanup failure when no temp root is available.
            }
        }

        public static bool TryGetMergedSplitFallbackPath(string destFull, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? fallbackPath)
        {
            fallbackPath = null;
            if (string.IsNullOrWhiteSpace(destFull))
            {
                return false;
            }

            var key = NormalizeSplitPathKey(destFull);
            if (MergedSplitFallbackPaths.TryGetValue(key, out var mapped) && File.Exists(mapped))
            {
                fallbackPath = mapped;
                return true;
            }

            return false;
        }

        public static void MergeSplitAssets(string path, bool allDirectories = false)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var splitFiles = GetFilesSafe(path, "*.split0", allDirectories);
            MergeSplit0Files(splitFiles);
        }

        internal static void MergeSplitAssetsFromDiscoveredFiles(IReadOnlyList<string> discoveredFiles)
        {
            if (discoveredFiles == null || discoveredFiles.Count == 0)
            {
                return;
            }

            List<string>? splitFiles = null;
            for (int i = 0; i < discoveredFiles.Count; i++)
            {
                var file = discoveredFiles[i];
                if (!string.IsNullOrEmpty(file) && file.EndsWith(".split0", PathKeyComparison))
                {
                    splitFiles ??= new List<string>();
                    splitFiles.Add(file);
                }
            }

            if (splitFiles != null)
            {
                MergeSplit0Files(splitFiles);
            }
        }

        private static void MergeSplit0Files(IEnumerable<string> splitFiles)
        {
            foreach (var splitFile in splitFiles)
            {
                var destFile = Path.GetFileNameWithoutExtension(splitFile);
                var destPath = Path.GetDirectoryName(splitFile);
                if (string.IsNullOrEmpty(destPath) || string.IsNullOrEmpty(destFile))
                {
                    continue;
                }

                var destFull = Path.Combine(destPath, destFile);
                var destKey = NormalizeSplitPathKey(destFull);
                if (File.Exists(destFull))
                {
                    MergedSplitFallbackPaths.TryRemove(destKey, out _);
                    continue;
                }

                if (!TryCollectOrderedSplitParts(destPath, destFile, destFull, out var orderedParts))
                {
                    MergedSplitFallbackPaths.TryRemove(destKey, out _);
                    continue;
                }

                bool isReadOnlySource = IsReadOnlyDirectoryOrParts(destPath, orderedParts);
                bool destinationWriteFailed = false;
                if (!isReadOnlySource && TryMergePartsToTarget(orderedParts, destFull, overwriteTarget: false, out destinationWriteFailed))
                {
                    MergedSplitFallbackPaths.TryRemove(destKey, out _);
                    continue;
                }

                if (!isReadOnlySource && !destinationWriteFailed)
                {
                    MergedSplitFallbackPaths.TryRemove(destKey, out _);
                    continue;
                }

                var fallbackDest = GetFallbackMergedPath(destPath, destFile);
                var fallbackDir = Path.GetDirectoryName(fallbackDest);
                try
                {
                    if (!string.IsNullOrEmpty(fallbackDir))
                    {
                        Directory.CreateDirectory(fallbackDir);
                        SessionFallbackDirs[fallbackDir] = 0;
                    }
                }
                catch (Exception ex)
                {
                    MergedSplitFallbackPaths.TryRemove(destKey, out _);
                    Logger.Warning($"Failed to create temporary split-merge directory for '{destFull}': {ex.Message}");
                    continue;
                }

                if (TryMergePartsToTarget(orderedParts, fallbackDest, overwriteTarget: true, out _))
                {
                    SessionFallbackFiles[fallbackDest] = 0;
                    MergedSplitFallbackPaths[destKey] = fallbackDest;
                    Logger.Info($"Source directory '{destPath}' is not writable; merged split asset '{destFile}' to temporary path '{fallbackDest}'.");
                }
                else
                {
                    MergedSplitFallbackPaths.TryRemove(destKey, out _);
                    TryDeleteFile(fallbackDest);
                    if (!string.IsNullOrEmpty(fallbackDir))
                    {
                        TryDeleteDirectoryIfEmpty(fallbackDir);
                    }
                }
            }
        }

        private static bool TryCollectOrderedSplitParts(string destPath, string destFile, string destFull, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<string>? orderedParts)
        {
            orderedParts = null;
            string[] candidates;
            try
            {
                candidates = Directory.GetFiles(destPath, destFile + ".split*");
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to enumerate split parts for '{destFull}': {ex.Message}");
                return false;
            }

            var prefix = destFile + ".split";
            var partsByIndex = new Dictionary<int, string>();
            int maxIndex = -1;

            foreach (var candidate in candidates)
            {
                var candidateName = Path.GetFileName(candidate);
                if (string.IsNullOrEmpty(candidateName) || !candidateName.StartsWith(prefix, PathKeyComparison))
                {
                    continue;
                }

                var suffix = candidateName.Substring(prefix.Length);
                if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var partIndex)
                    || !string.Equals(suffix, partIndex.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                {
                    continue;
                }

                partsByIndex[partIndex] = candidate;
                if (partIndex > maxIndex)
                {
                    maxIndex = partIndex;
                }
            }

            if (maxIndex < 0)
            {
                return false;
            }

            var result = new List<string>(maxIndex + 1);
            for (int i = 0; i <= maxIndex; i++)
            {
                if (!partsByIndex.TryGetValue(i, out var partPath))
                {
                    Logger.Warning($"Skipping incomplete split asset '{destFull}': missing part '{destFull}.split{i}'.");
                    return false;
                }
                result.Add(partPath);
            }

            orderedParts = result;
            return true;
        }

        private static bool IsReadOnlyDirectoryOrParts(string destPath, IReadOnlyList<string> orderedParts)
        {
            try
            {
                var dirAttr = File.GetAttributes(destPath);
                if ((dirAttr & FileAttributes.ReadOnly) != 0)
                {
                    return true;
                }

                for (int i = 0; i < orderedParts.Count; i++)
                {
                    var partAttr = File.GetAttributes(orderedParts[i]);
                    if ((partAttr & FileAttributes.ReadOnly) != 0)
                    {
                        return true;
                    }
                }
            }
            catch
            {
                return true;
            }

            return false;
        }

        private static bool TryMergePartsToTarget(IReadOnlyList<string> orderedParts, string targetPath, bool overwriteTarget, out bool destinationWriteFailed)
        {
            destinationWriteFailed = false;
            if (orderedParts.Count == 0)
            {
                return false;
            }

            const int MinSplitCopyBufferSize = 64 * 1024;
            const int MaxSplitCopyBufferSize = 1024 * 1024;
            int splitCopyBufferSize = Math.Clamp(
                StorageVolumeProfiler.GetProfileForPath(targetPath).SequentialBufferBytes,
                MinSplitCopyBufferSize,
                MaxSplitCopyBufferSize);
            long totalPartBytes = 0;
            for (int i = 0; i < orderedParts.Count; i++)
            {
                try
                {
                    totalPartBytes += new FileInfo(orderedParts[i]).Length;
                }
                catch
                {
                }
            }

            string tempStagingDir;
            try
            {
                tempStagingDir = TempStorageRouter.Default.ResolveTempDirectory(
                    requiredBytes: totalPartBytes,
                    subFolder: "SplitStaging",
                    requireFreeSpace: totalPartBytes > 0);
            }
            catch
            {
                tempStagingDir = TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false);
            }
            var tmpPath = Path.Combine(tempStagingDir, Path.GetFileName(targetPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            bool moved = false;
            SessionStagingTempFiles[tmpPath] = 0;

            try
            {
                FileStream destStream;
                try
                {
                    destStream = new FileStream(tmpPath, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        BufferSize = splitCopyBufferSize,
                        Options = FileOptions.SequentialScan
                    });
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
                {
                    destinationWriteFailed = true;
                    return false;
                }

                using (destStream)
                {
                    var sourceOptions = new FileStreamOptions
                    {
                        Mode = FileMode.Open,
                        Access = FileAccess.Read,
                        Share = FileShare.ReadWrite | FileShare.Delete,
                        BufferSize = splitCopyBufferSize,
                        Options = FileOptions.SequentialScan
                    };
                    byte[] copyBuffer = ArrayPool<byte>.Shared.Rent(splitCopyBufferSize);
                    try
                    {
                        for (int i = 0; i < orderedParts.Count; i++)
                        {
                            using var sourceStream = new FileStream(orderedParts[i], sourceOptions);
                            int bytesRead;
                            while ((bytesRead = sourceStream.Read(copyBuffer, 0, splitCopyBufferSize)) > 0)
                            {
                                destStream.Write(copyBuffer, 0, bytesRead);
                            }
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(copyBuffer);
                    }
                    destStream.Flush();
                }

                try
                {
                    File.Move(tmpPath, targetPath, overwriteTarget);
                    moved = true;
                    return true;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
                {
                    if (File.Exists(targetPath))
                    {
                        return true;
                    }
                    destinationWriteFailed = true;
                    return false;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to merge split asset '{targetPath}': {ex.Message}");
                return false;
            }
            finally
            {
                SessionStagingTempFiles.TryRemove(tmpPath, out _);
                if (!moved)
                {
                    TryDeleteFile(tmpPath);
                }
            }
        }

        private static string GetFallbackMergedPath(string destPath, string destFile)
        {
            var normalizedDir = NormalizeSplitPathKey(destPath);
            var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedDir));
            var dirHash = Convert.ToHexStringLower(hashBytes.AsSpan(0, 8));
            var fallbackDir = TempStorageRouter.Default.ResolveTempDirectory(
                subFolder: Path.Combine("SplitMerge", dirHash),
                requireFreeSpace: false);
            return Path.Combine(fallbackDir, destFile);
        }

        private static string NormalizeSplitPathKey(string path)
        {
            try
            {
                return Path.GetFullPath(path)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.Trim();
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best-effort cleanup of temporary merge file.
            }
        }

        private static void TryDeleteDirectoryIfEmpty(string dirPath)
        {
            try
            {
                if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath))
                {
                    return;
                }

                using var entries = Directory.EnumerateFileSystemEntries(dirPath).GetEnumerator();
                if (!entries.MoveNext())
                {
                    Directory.Delete(dirPath, recursive: false);
                }
            }
            catch
            {
            }
        }

        private static void TryDeleteEmptySubdirectoriesAndRoot(string rootPath)
        {
            try
            {
                if (string.IsNullOrEmpty(rootPath) || !Directory.Exists(rootPath))
                {
                    return;
                }

                foreach (var subDir in Directory.EnumerateDirectories(rootPath))
                {
                    TryDeleteDirectoryIfEmpty(subDir);
                }

                TryDeleteDirectoryIfEmpty(rootPath);
            }
            catch
            {
            }
        }

        public static string[] ProcessingSplitFiles(IEnumerable<string> selectFile)
        {
            var splitFiles = new List<string>();
            var selectFilesList = new List<string>();
            foreach (var x in selectFile)
            {
                var fileName = Path.GetFileName(x);
                if (!string.IsNullOrEmpty(fileName) && fileName.Contains(".split"))
                {
                    splitFiles.Add(Path.Combine(Path.GetDirectoryName(x) ?? string.Empty, Path.GetFileNameWithoutExtension(x)));
                }
                else
                {
                    selectFilesList.Add(x);
                }
            }

            var distinctSplitFiles = splitFiles.Distinct(PathKeyComparer);
            foreach (var file in distinctSplitFiles)
            {
                if (File.Exists(file))
                {
                    selectFilesList.Add(file);
                }
                else if (TryGetMergedSplitFallbackPath(file, out var fallbackPath))
                {
                    selectFilesList.Add(fallbackPath);
                }
            }
            return selectFilesList.Distinct(PathKeyComparer).ToArray();
        }

        public static FileReader DecompressGZip(FileReader reader) =>
            AssetsManager.DecompressContainerStream(reader, isBrotli: false, maxDecompressedBytes: MaxDecompressedSize);

        public static FileReader DecompressBrotli(FileReader reader) =>
            AssetsManager.DecompressContainerStream(reader, isBrotli: true, maxDecompressedBytes: MaxDecompressedSize);

        public static string[] GetFilesSafe(string path, string searchPattern, bool recursive)
        {
            var files = new List<string>();
            GetFilesSafeInternal(path, searchPattern, recursive, files);
            return files.ToArray();
        }

        private static void GetFilesSafeInternal(string path, string searchPattern, bool recursive, List<string> result)
        {
            try
            {
                var files = Directory.GetFiles(path, searchPattern, SearchOption.TopDirectoryOnly);
                result.AddRange(files);
            }
            catch
            {
                // ignore
            }

            if (recursive)
            {
                try
                {
                    var subDirs = Directory.GetDirectories(path);
                    foreach (var dir in subDirs)
                    {
                        GetFilesSafeInternal(dir, searchPattern, true, result);
                    }
                }
                catch
                {
                    // ignore
                }
            }
        }
    }
}
