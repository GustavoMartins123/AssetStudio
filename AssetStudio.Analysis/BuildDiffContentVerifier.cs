using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Analysis
{
    public enum BuildDiffContentCheck
    {
        MetadataOnly = 0,
        FullContent = 1
    }

    internal enum BuildDiffContentVerdict
    {
        Identical,
        Different,
        Unverified
    }

    /// <summary>
    /// Compares the real bytes of matched assets between two builds. Whole container files are compared first;
    /// only containers whose bytes differ are opened, and then each object's serialized bytes plus any data it
    /// streams from .resS/.resource files are hashed.
    /// </summary>
    internal sealed class BuildDiffContentVerifier
    {
        private const int CompareBufferSize = 1 << 20;
        private const int HashBufferSize = 128 * 1024;

        private readonly StringComparer _pathComparer;
        private readonly Dictionary<(string Baseline, string Target), bool> _identicalContainers;
        private readonly Dictionary<(string BaselineDir, string TargetDir), bool> _identicalDirectoryStreamedResources;
        private readonly Dictionary<string, ContainerDigests> _digests;
        private readonly Dictionary<string, Dictionary<string, string>> _streamedResourcesByDirectory;

        public BuildDiffContentVerifier(bool caseSensitivePaths)
        {
            _pathComparer = caseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            _identicalContainers = new Dictionary<(string, string), bool>();
            _identicalDirectoryStreamedResources = new Dictionary<(string, string), bool>();
            _digests = new Dictionary<string, ContainerDigests>(_pathComparer);
            _streamedResourcesByDirectory = new Dictionary<string, Dictionary<string, string>>(_pathComparer);
        }

        public int ContainersCompared { get; private set; }
        public int ContainersOpened { get; private set; }

        public BuildDiffContentVerdict Compare(
            BuildDiffAssetSnapshot baseline,
            BuildDiffAssetSnapshot target,
            CancellationToken ct,
            out string reason)
        {
            reason = string.Empty;
            if (string.IsNullOrWhiteSpace(baseline.OriginalPath) || string.IsNullOrWhiteSpace(target.OriginalPath))
            {
                reason = "source file path is not recorded in the index";
                return BuildDiffContentVerdict.Unverified;
            }

            if (!File.Exists(baseline.OriginalPath) || !File.Exists(target.OriginalPath))
            {
                reason = "source file is no longer on disk";
                return BuildDiffContentVerdict.Unverified;
            }

            if (AreContainersIdentical(baseline.OriginalPath, target.OriginalPath, ct))
            {
                return BuildDiffContentVerdict.Identical;
            }

            var baselineDigests = GetDigests(baseline.OriginalPath, ct);
            var targetDigests = GetDigests(target.OriginalPath, ct);
            if (!baselineDigests.TryGet(baseline.SerializedFileName, baseline.PathId, out var baselineDigest, out reason)
                || !targetDigests.TryGet(target.SerializedFileName, target.PathId, out var targetDigest, out reason))
            {
                return BuildDiffContentVerdict.Unverified;
            }

            return string.Equals(baselineDigest, targetDigest, StringComparison.Ordinal)
                ? BuildDiffContentVerdict.Identical
                : BuildDiffContentVerdict.Different;
        }

        /// <summary>
        /// Attempts to compare two files byte by byte. Returns false when either file cannot be opened
        /// (for example, no longer exists on disk) so callers distinguish unverified files from modified files.
        /// </summary>
        public static bool TryFilesHaveIdenticalBytes(string baselinePath, string targetPath, CancellationToken ct, out bool identical)
        {
            identical = false;
            if (string.IsNullOrWhiteSpace(baselinePath) || string.IsNullOrWhiteSpace(targetPath)
                || !File.Exists(baselinePath) || !File.Exists(targetPath))
            {
                return false;
            }

            try
            {
                identical = FilesHaveIdenticalBytes(baselinePath, targetPath, ct);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                identical = false;
                return false;
            }
        }

        /// <summary>Returns true when both files exist and hold exactly the same bytes.</summary>
        public static bool FilesHaveIdenticalBytes(string baselinePath, string targetPath, CancellationToken ct)
        {
            if (!File.Exists(baselinePath) || !File.Exists(targetPath))
            {
                return false;
            }

            using var a = new FileStream(baselinePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            using var b = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            if (a.Length != b.Length)
            {
                return false;
            }

            var bufferA = ArrayPool<byte>.Shared.Rent(CompareBufferSize);
            var bufferB = ArrayPool<byte>.Shared.Rent(CompareBufferSize);
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int readA = a.ReadAtLeast(bufferA.AsSpan(0, CompareBufferSize), CompareBufferSize, throwOnEndOfStream: false);
                    int readB = b.ReadAtLeast(bufferB.AsSpan(0, CompareBufferSize), CompareBufferSize, throwOnEndOfStream: false);
                    if (readA != readB)
                    {
                        return false;
                    }

                    if (readA == 0)
                    {
                        return true;
                    }

                    if (!bufferA.AsSpan(0, readA).SequenceEqual(bufferB.AsSpan(0, readB)))
                    {
                        return false;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bufferA);
                ArrayPool<byte>.Shared.Return(bufferB);
            }
        }

        private bool AreContainersIdentical(string baselinePath, string targetPath, CancellationToken ct)
        {
            var key = (baselinePath, targetPath);
            if (_identicalContainers.TryGetValue(key, out var cached))
            {
                return cached;
            }

            ContainersCompared++;
            bool identical = FilesHaveIdenticalBytes(baselinePath, targetPath, ct)
                && StreamedCompanionsIdentical(baselinePath, targetPath, ct);
            _identicalContainers[key] = identical;
            return identical;
        }

        // A loose serialized file (level0, sharedassets0.assets, ...) may stream texture/audio/mesh/video data
        // from ANY sibling .resS/.resource file in its directory (for example level0 referencing sharedassets0.assets.resS
        // or resources.resource); bundles carry their streamed resources inside the archive.
        private bool StreamedCompanionsIdentical(string baselinePath, string targetPath, CancellationToken ct)
        {
            if (IsArchiveContainer(baselinePath) || IsArchiveContainer(targetPath))
            {
                return true;
            }

            var baselineDir = Path.GetDirectoryName(baselinePath);
            var targetDir = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(baselineDir) || string.IsNullOrEmpty(targetDir))
            {
                return true;
            }

            var dirKey = (baselineDir, targetDir);
            if (_identicalDirectoryStreamedResources.TryGetValue(dirKey, out var cached))
            {
                return cached;
            }

            var baselineCompanions = GetStreamedResourceMap(baselineDir);
            var targetCompanions = GetStreamedResourceMap(targetDir);
            bool identical = baselineCompanions.Count == targetCompanions.Count;
            if (identical)
            {
                foreach (var (name, path) in baselineCompanions)
                {
                    if (!targetCompanions.TryGetValue(name, out var targetCompanion)
                        || !FilesHaveIdenticalBytes(path, targetCompanion, ct))
                    {
                        identical = false;
                        break;
                    }
                }
            }

            _identicalDirectoryStreamedResources[dirKey] = identical;
            return identical;
        }

        // .resS/.resource files of a folder, listed once per folder.
        private Dictionary<string, string> GetStreamedResourceMap(string directory)
        {
            if (_streamedResourcesByDirectory.TryGetValue(directory, out var cached))
            {
                return cached;
            }

            var map = new Dictionary<string, string>(_pathComparer);
            if (Directory.Exists(directory))
            {
                foreach (var path in Directory.EnumerateFiles(directory))
                {
                    if (path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                    {
                        map[Path.GetFileName(path)] = path;
                    }
                }
            }

            _streamedResourcesByDirectory[directory] = map;
            return map;
        }

        // UnityFS/UnityWeb/UnityRaw/UnityArchive bundles and ZIP-based packages (APK, OBB) carry their streamed data inside.
        private static bool IsArchiveContainer(string path)
        {
            Span<byte> head = stackalloc byte[5];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            int read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return (read >= 5 && head.SequenceEqual("Unity"u8))
                || (read >= 2 && head[0] == (byte)'P' && head[1] == (byte)'K');
        }

        private ContainerDigests GetDigests(string containerPath, CancellationToken ct)
        {
            if (_digests.TryGetValue(containerPath, out var cached))
            {
                return cached;
            }

            ContainersOpened++;
            var digests = ContainerDigests.Read(containerPath, ct);
            _digests[containerPath] = digests;
            return digests;
        }

        private sealed class ContainerDigests
        {
            private readonly Dictionary<(string SerializedFileName, long PathId), string> _byObject = new();
            private readonly Dictionary<(string SerializedFileName, long PathId), string> _failures = new();
            private string? _error;

            public bool TryGet(string serializedFileName, long pathId, out string digest, out string reason)
            {
                var key = (Normalize(serializedFileName), pathId);
                if (_byObject.TryGetValue(key, out digest!))
                {
                    reason = string.Empty;
                    return true;
                }

                digest = string.Empty;
                reason = _failures.TryGetValue(key, out var failure)
                    ? failure
                    : _error ?? "asset was not found when the source file was reopened";
                return false;
            }

            public static ContainerDigests Read(string containerPath, CancellationToken ct)
            {
                var result = new ContainerDigests();
                try
                {
                    using var manager = new AssetsManager
                    {
                        LazyLoading = true,
                        AutoLoadCatalogDependencies = false,
                        AutoLoadExternalDependencies = false
                    };
                    manager.LoadFiles(containerPath);
                    foreach (var file in manager.assetsFileList)
                    {
                        var fileKey = Normalize(file.fileName);
                        for (int i = 0; i < file.m_Objects.Count; i++)
                        {
                            if ((i & 0xFF) == 0)
                            {
                                ct.ThrowIfCancellationRequested();
                            }

                            var info = file.m_Objects[i];
                            try
                            {
                                result._byObject[(fileKey, info.m_PathID)] = HashObject(file, info, ct);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                result._failures[(fileKey, info.m_PathID)] = $"could not read the asset bytes ({ex.Message})";
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    result._error = $"source file could not be opened ({ex.Message})";
                }

                return result;
            }

            private static string HashObject(SerializedFile file, ObjectInfo info, CancellationToken ct)
            {
                var reader = new ObjectReader(file.reader, file, info);
                reader.Reset();
                int size = checked((int)info.byteSize);
                if (info.byteStart < 0 || info.byteStart + size > reader.BaseStream.Length)
                {
                    throw new InvalidDataException("Serialized data lies outside the source file.");
                }

                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                AppendTag(hash, "object-v2");
                var buffer = ArrayPool<byte>.Shared.Rent(HashBufferSize);
                try
                {
                    int remaining = size;
                    while (remaining > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int chunk = Math.Min(remaining, buffer.Length);
                        reader.BaseStream.ReadExactly(buffer.AsSpan(0, chunk));
                        hash.AppendData(buffer, 0, chunk);
                        remaining -= chunk;
                    }

                    if (PortableBuildSnapshotBuilder.MayHaveExternalStreamedResource(reader.type, reader.assetsFile))
                    {
                        reader.Reset();
                        var parsedObject = AssetsManager.CreateObjectFromReader(reader);
                        if (PortableBuildSnapshotBuilder.TryGetExternalStreamedResourceInfo(
                                reader.assetsFile,
                                parsedObject,
                                out var resourceReader,
                                out var sourcePath,
                                out _,
                                out _))
                        {
                            if (resourceReader == null)
                            {
                                throw new FileNotFoundException(
                                    $"Streamed resource '{sourcePath}' referenced by {reader.type} could not be resolved.");
                            }

                            using var session = resourceReader.OpenReadSession();
                            AppendTag(hash, "stream-v1");
                            AppendTag(hash, session.Size.ToString(CultureInfo.InvariantCulture));
                            for (long offset = 0; offset < session.Size;)
                            {
                                ct.ThrowIfCancellationRequested();
                                int chunk = (int)Math.Min(session.Size - offset, buffer.Length);
                                session.ReadSegment(offset, buffer, 0, chunk);
                                hash.AppendData(buffer, 0, chunk);
                                offset += chunk;
                            }
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }

            private static void AppendTag(IncrementalHash hash, string value)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                Span<byte> lengthBytes = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, bytes.Length);
                hash.AppendData(lengthBytes);
                hash.AppendData(bytes);
            }

            private static string Normalize(string? value)
            {
                return string.IsNullOrEmpty(value) ? string.Empty : value.Trim().ToUpperInvariant();
            }
        }
    }
}
