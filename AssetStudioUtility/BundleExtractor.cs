using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Security;

namespace AssetStudio
{
    public static class BundleExtractor
    {
        public static bool TryBuildSafeChildPath(
            string rootDirectory,
            string? relativeEntryPath,
            out string fullPath,
            out string? blockReason)
        {
            fullPath = string.Empty;
            blockReason = null;

            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                blockReason = "Empty root directory.";
                return false;
            }

            var rawPath = relativeEntryPath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                blockReason = "Empty entry path.";
                return false;
            }

            for (int i = 0; i < rawPath.Length; i++)
            {
                char ch = rawPath[i];
                if (ch < 0x20 || ch == 0x7F)
                {
                    blockReason = "Blocked control character or NUL byte in bundle entry path.";
                    return false;
                }
            }

            if (rawPath.StartsWith(@"\\?\", StringComparison.Ordinal)
                || rawPath.StartsWith(@"\\.\", StringComparison.Ordinal)
                || rawPath.StartsWith("//?/", StringComparison.Ordinal)
                || rawPath.StartsWith("//./", StringComparison.Ordinal)
                || rawPath.StartsWith(@"\\", StringComparison.Ordinal)
                || rawPath.StartsWith("//", StringComparison.Ordinal))
            {
                blockReason = $"Blocked UNC or device path in bundle entry: '{rawPath}'";
                return false;
            }

            if (rawPath.StartsWith('/')
                || rawPath.StartsWith('\\')
                || Path.IsPathRooted(rawPath)
                || (rawPath.Length >= 2 && rawPath[1] == ':' && char.IsAsciiLetter(rawPath[0])))
            {
                blockReason = $"Blocked rooted or drive-qualified path in bundle entry: '{rawPath}'";
                return false;
            }

            if (rawPath.Contains('/') && rawPath.Contains('\\'))
            {
                blockReason = $"Blocked mixed path separators in bundle entry: '{rawPath}'";
                return false;
            }

            var rawSegments = rawPath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (rawSegments.Length == 0 || rawSegments.Any(part => part.Trim() is "." or ".."))
            {
                blockReason = $"Blocked path traversal attempt in bundle entry: '{rawPath}'";
                return false;
            }

            var safeSegments = rawSegments
                .Select(AssetExportHelper.SanitizeExportFileName)
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .ToArray();
            if (safeSegments.Length == 0)
            {
                blockReason = "Entry path contains no valid filename segments.";
                return false;
            }

            string normalizedSafeRelative = string.Join('/', safeSegments);
            if (!SafePathGuard.TryResolveSafePath(
                    rootDirectory,
                    normalizedSafeRelative,
                    out string candidatePath,
                    out _,
                    out string? guardError,
                    allowMixedSeparators: false,
                    validateNoReparsePointEscape: true))
            {
                blockReason = guardError ?? $"Blocked unsafe bundle entry path: '{rawPath}'";
                return false;
            }

            fullPath = candidatePath;
            return true;
        }

        public static int ExtractSingleFile(
            string fileName,
            string savePath,
            Action<string>? statusUpdate = null,
            ConcurrentDictionary<string, byte>? reservedOutputPaths = null,
            bool requireAllEntries = false,
            CancellationToken cancellationToken = default)
        {
            using var reader = new FileReader(fileName);
            return reader.FileType switch
            {
                FileType.BundleFile => ExtractBundleFile(reader, savePath, statusUpdate, reservedOutputPaths, requireAllEntries, cancellationToken),
                FileType.WebFile => ExtractWebDataFile(reader, savePath, statusUpdate, reservedOutputPaths, requireAllEntries, cancellationToken),
                _ => 0,
            };
        }

        public static int ExtractStreamFiles(
            string extractPath,
            StreamFile[] fileList,
            ConcurrentDictionary<string, byte>? reservedOutputPaths = null,
            bool requireAllEntries = false,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(fileList);

            var extractedCount = 0;
            foreach (var file in fileList)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var rawPath = file.path ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(rawPath) || file.stream == null)
                    {
                        if (requireAllEntries) throw new InvalidDataException("Bundle entry has no path or stream.");
                        continue;
                    }

                    if (!TryBuildSafeChildPath(extractPath, rawPath, out var filePath, out var blockReason))
                    {
                        if (requireAllEntries) throw new InvalidDataException(blockReason);
                        if (!string.IsNullOrEmpty(blockReason))
                        {
                            Logger.Warning(blockReason);
                        }
                        continue;
                    }

                    if (reservedOutputPaths != null && !reservedOutputPaths.TryAdd(filePath, 0))
                    {
                        continue;
                    }

                    var fileDirectory = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(fileDirectory))
                    {
                        SafePathGuard.EnsureSafeDirectory(extractPath, fileDirectory, allowEqualToRoot: true);
                    }

                    SafePathGuard.ValidateWritableOutputPath(filePath, extractPath);

                    if (requireAllEntries && File.Exists(filePath))
                        throw new IOException($"Duplicate bundle entry destination: {filePath}");
                    if (!File.Exists(filePath))
                    {
                        var createdFile = false;
                        try
                        {
                            using var fileStream = new FileStream(
                                filePath,
                                FileMode.CreateNew,
                                FileAccess.Write,
                                FileShare.None,
                                64 * 1024,
                                FileOptions.SequentialScan);
                            createdFile = true;
                            file.stream.CopyTo(fileStream);
                            extractedCount++;
                        }
                        catch (IOException) when (!requireAllEntries && !createdFile && File.Exists(filePath))
                        {
                            // Another worker created the destination file concurrently; preserve existing file.
                        }
                        catch
                        {
                            if (createdFile)
                            {
                                AssetExportHelper.TryDeletePartialExport(filePath);
                            }
                            throw;
                        }
                    }
                }
                finally
                {
                    file.stream?.Dispose();
                }
            }

            return extractedCount;
        }

        private static int ExtractBundleFile(
            FileReader reader,
            string savePath,
            Action<string>? statusUpdate,
            ConcurrentDictionary<string, byte>? reservedOutputPaths,
            bool requireAllEntries,
            CancellationToken cancellationToken)
        {
            statusUpdate?.Invoke($"Decompressing {reader.FileName} ...");
            var fileName = AssetExportHelper.SanitizeExportFileName(reader.FileName);
            using var bundleFile = new BundleFile(reader);
            var extractPath = Path.Combine(savePath, fileName + "_unpacked");
            var extractedCount = bundleFile.fileList.Length == 0
                ? 0
                : ExtractStreamFiles(extractPath, bundleFile.fileList, reservedOutputPaths, requireAllEntries, cancellationToken);

            // Further bundles stored back to back in the same file go to the same output folder.
            foreach (var segment in BundleFile.FindFollowingSegments(reader.BaseStream, bundleFile, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                statusUpdate?.Invoke($"Decompressing {reader.FileName} (bundle {segment.Index + 1}) ...");
                using var segmentReader = BundleFile.OpenSegmentReader(reader, segment);
                if (segmentReader.FileType != FileType.BundleFile)
                {
                    break;
                }

                using var segmentBundle = new BundleFile(segmentReader);
                extractedCount += ExtractStreamFiles(extractPath, segmentBundle.fileList, reservedOutputPaths, requireAllEntries, cancellationToken);
            }

            return extractedCount;
        }

        private static int ExtractWebDataFile(
            FileReader reader,
            string savePath,
            Action<string>? statusUpdate,
            ConcurrentDictionary<string, byte>? reservedOutputPaths,
            bool requireAllEntries,
            CancellationToken cancellationToken)
        {
            statusUpdate?.Invoke($"Decompressing {reader.FileName} ...");
            var fileName = AssetExportHelper.SanitizeExportFileName(reader.FileName);
            var webFile = new WebFile(reader);
            if (webFile.fileList.Length == 0) return 0;

            var extractPath = Path.Combine(savePath, fileName + "_unpacked");
            return ExtractStreamFiles(extractPath, webFile.fileList, reservedOutputPaths, requireAllEntries, cancellationToken);
        }
    }
}
