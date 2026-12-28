using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Caching;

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
        private const int DefaultMaxCachedContainers = 64;
        private const int DefaultMaxCachedDigestEntries = 65_536;

        private readonly StringComparer _pathComparer;
        private readonly int _maxCachedContainers;
        private readonly int _maxCachedDigestEntries;
        private readonly Dictionary<(string Baseline, string Target), bool> _identicalRawFiles;
        private readonly Dictionary<(string BaselineDir, string TargetDir), bool> _identicalDirectoryStreamedResources;
        private readonly Dictionary<(string BaselineCompanion, string TargetCompanion), bool> _identicalCompanionFiles;
        private readonly Dictionary<string, LinkedListNode<DigestCacheEntry>> _digestsByPath;
        private readonly LinkedList<DigestCacheEntry> _digestsLru;
        private readonly Dictionary<string, HashSet<(string SerializedFileName, long PathId)>> _requestedByContainer;
        private readonly Dictionary<string, Dictionary<string, string>> _streamedResourcesByDirectory;
        private int _cachedDigestEntryCount;

        private sealed class DigestCacheEntry
        {
            public DigestCacheEntry(string path, ContainerDigests digests)
            {
                Path = path;
                Digests = digests;
            }

            public string Path { get; }
            public ContainerDigests Digests { get; }
        }

        public BuildDiffContentVerifier(
            bool caseSensitivePaths,
            int maxCachedContainers = DefaultMaxCachedContainers,
            int maxCachedDigestEntries = DefaultMaxCachedDigestEntries)
        {
            _pathComparer = caseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            _maxCachedContainers = Math.Max(2, maxCachedContainers);
            _maxCachedDigestEntries = Math.Max(2, maxCachedDigestEntries);
            _identicalRawFiles = new Dictionary<(string, string), bool>();
            _identicalDirectoryStreamedResources = new Dictionary<(string, string), bool>();
            _identicalCompanionFiles = new Dictionary<(string, string), bool>();
            _digestsByPath = new Dictionary<string, LinkedListNode<DigestCacheEntry>>(_pathComparer);
            _digestsLru = new LinkedList<DigestCacheEntry>();
            _requestedByContainer = new Dictionary<string, HashSet<(string, long)>>(_pathComparer);
            _streamedResourcesByDirectory = new Dictionary<string, Dictionary<string, string>>(_pathComparer);
        }

        public int ContainersCompared { get; private set; }
        public int ContainersOpened { get; private set; }

        public void RequestObject(string containerPath, string serializedFileName, long pathId)
        {
            if (string.IsNullOrWhiteSpace(containerPath))
            {
                return;
            }

            if (!_requestedByContainer.TryGetValue(containerPath, out var set))
            {
                set = new HashSet<(string, long)>();
                _requestedByContainer[containerPath] = set;
            }

            set.Add((ContainerDigests.Normalize(serializedFileName), pathId));
        }

        public BuildDiffContentVerdict TryCompareFast(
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

            bool checkStreamed = RequiresStreamedCompanionCheck(baseline.Type)
                || RequiresStreamedCompanionCheck(target.Type);
            var baselineKey = (ContainerDigests.Normalize(baseline.SerializedFileName), baseline.PathId);
            var targetKey = (ContainerDigests.Normalize(target.SerializedFileName), target.PathId);
            if (AreContainersIdentical(baseline.OriginalPath, target.OriginalPath, checkStreamed, baselineKey, targetKey, ct))
            {
                return BuildDiffContentVerdict.Identical;
            }

            return BuildDiffContentVerdict.Different;
        }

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

            bool checkStreamed = RequiresStreamedCompanionCheck(baseline.Type)
                || RequiresStreamedCompanionCheck(target.Type);
            var baselineKey = (ContainerDigests.Normalize(baseline.SerializedFileName), baseline.PathId);
            var targetKey = (ContainerDigests.Normalize(target.SerializedFileName), target.PathId);
            if (AreContainersIdentical(baseline.OriginalPath, target.OriginalPath, checkStreamed, baselineKey, targetKey, ct))
            {
                return BuildDiffContentVerdict.Identical;
            }

            var baselineDigests = GetDigests(baseline.OriginalPath, baselineKey, ct);
            var targetDigests = GetDigests(target.OriginalPath, targetKey, ct);
            if (!baselineDigests.TryGet(baselineKey, out var baselineDigest, out reason)
                || !targetDigests.TryGet(targetKey, out var targetDigest, out reason))
            {
                return BuildDiffContentVerdict.Unverified;
            }

            return string.Equals(baselineDigest, targetDigest, StringComparison.Ordinal)
                ? BuildDiffContentVerdict.Identical
                : BuildDiffContentVerdict.Different;
        }

        private static bool RequiresStreamedCompanionCheck(ClassIDType type) =>
            type == ClassIDType.UnknownType || PortableBuildSnapshotBuilder.MayHaveExternalStreamedResource(type);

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

        private bool AreContainersIdentical(
            string baselinePath,
            string targetPath,
            bool checkStreamedCompanions,
            (string SerializedFileName, long PathId) baselineKey,
            (string SerializedFileName, long PathId) targetKey,
            CancellationToken ct)
        {
            var key = (baselinePath, targetPath);
            if (!_identicalRawFiles.TryGetValue(key, out var rawIdentical))
            {
                ContainersCompared++;
                rawIdentical = FilesHaveIdenticalBytes(baselinePath, targetPath, ct);
                _identicalRawFiles[key] = rawIdentical;
            }

            if (!rawIdentical)
            {
                return false;
            }

            return !checkStreamedCompanions || StreamedCompanionsIdentical(baselinePath, targetPath, baselineKey, targetKey, ct);
        }

        // A loose serialized file may stream data from sibling .resS/.resource files in its directory;
        // bundles carry streamed resources inside the archive. When an object's referenced companion name
        // has already been recorded from a previous open, restrict the companion check to that resource.
        private bool StreamedCompanionsIdentical(
            string baselinePath,
            string targetPath,
            (string SerializedFileName, long PathId) baselineKey,
            (string SerializedFileName, long PathId) targetKey,
            CancellationToken ct)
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

            string? knownCompanion = null;
            bool knownObjectChecked = false;
            if (_digestsByPath.TryGetValue(baselinePath, out var baseNode)
                && baseNode.Value.Digests.TryGetObjectCompanion(baselineKey, out knownCompanion))
            {
                knownObjectChecked = true;
            }
            else if (_digestsByPath.TryGetValue(targetPath, out var targetNode)
                && targetNode.Value.Digests.TryGetObjectCompanion(targetKey, out knownCompanion))
            {
                knownObjectChecked = true;
            }

            if (knownObjectChecked)
            {
                if (string.IsNullOrEmpty(knownCompanion))
                {
                    return true;
                }

                var baselineMap = GetStreamedResourceMap(baselineDir);
                var targetMap = GetStreamedResourceMap(targetDir);
                bool hasBase = baselineMap.TryGetValue(knownCompanion, out var baseCompanion);
                bool hasTarget = targetMap.TryGetValue(knownCompanion, out var targetCompanion);
                if (hasBase != hasTarget)
                {
                    return false;
                }

                return !hasBase || AreCompanionFilesIdentical(baseCompanion!, targetCompanion!, ct);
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
                        || !AreCompanionFilesIdentical(path, targetCompanion, ct))
                    {
                        identical = false;
                        break;
                    }
                }
            }

            _identicalDirectoryStreamedResources[dirKey] = identical;
            return identical;
        }

        private bool AreCompanionFilesIdentical(string baselineCompanion, string targetCompanion, CancellationToken ct)
        {
            var pairKey = (baselineCompanion, targetCompanion);
            if (_identicalCompanionFiles.TryGetValue(pairKey, out var cached))
            {
                return cached;
            }

            bool identical = FilesHaveIdenticalBytes(baselineCompanion, targetCompanion, ct);
            _identicalCompanionFiles[pairKey] = identical;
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

        private ContainerDigests GetDigests(
            string containerPath,
            (string SerializedFileName, long PathId) requiredObject,
            CancellationToken ct)
        {
            _requestedByContainer.TryGetValue(containerPath, out var registered);

            if (_digestsByPath.TryGetValue(containerPath, out var existingNode))
            {
                _digestsLru.Remove(existingNode);
                _digestsLru.AddFirst(existingNode);

                var existing = existingNode.Value.Digests;
                if (existing.HasAttempted(requiredObject))
                {
                    CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Snapshot);
                    if (registered != null)
                    {
                        registered.Remove(requiredObject);
                        if (registered.Count == 0)
                        {
                            _requestedByContainer.Remove(containerPath);
                        }
                    }

                    return existing;
                }

                CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Snapshot);

                HashSet<(string SerializedFileName, long PathId)> extraTargets;
                if (registered != null && registered.Count > 0)
                {
                    registered.Add(requiredObject);
                    extraTargets = registered;
                }
                else
                {
                    extraTargets = new HashSet<(string, long)>(1) { requiredObject };
                }

                int previousCount = existing.EntryCount;
                try
                {
                    ContainersOpened++;
                    existing.ReadAdditional(containerPath, extraTargets, ct);
                }
                finally
                {
                    _cachedDigestEntryCount += existing.EntryCount - previousCount;
                    EvictIfOverBudget(keepPath: containerPath);
                    if (registered != null && registered.Count == 0)
                    {
                        _requestedByContainer.Remove(containerPath);
                    }
                }

                return existing;
            }

            HashSet<(string SerializedFileName, long PathId)> requestedSet;
            if (registered != null && registered.Count > 0)
            {
                registered.Add(requiredObject);
                requestedSet = registered;
            }
            else
            {
                requestedSet = new HashSet<(string, long)>(1) { requiredObject };
            }

            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Snapshot);
            var digests = new ContainerDigests();
            var newNode = new LinkedListNode<DigestCacheEntry>(new DigestCacheEntry(containerPath, digests));
            _digestsLru.AddFirst(newNode);
            _digestsByPath[containerPath] = newNode;
            try
            {
                ContainersOpened++;
                digests.ReadAdditional(containerPath, requestedSet, ct);
            }
            finally
            {
                _cachedDigestEntryCount += digests.EntryCount;
                EvictIfOverBudget(keepPath: containerPath);
                if (registered != null && registered.Count == 0)
                {
                    _requestedByContainer.Remove(containerPath);
                }
            }

            return digests;
        }

        private void EvictIfOverBudget(string keepPath)
        {
            while ((_digestsByPath.Count > _maxCachedContainers || _cachedDigestEntryCount > _maxCachedDigestEntries)
                && _digestsLru.Last is { } tail)
            {
                if (_digestsByPath.Count <= 1 || _pathComparer.Equals(tail.Value.Path, keepPath))
                {
                    break;
                }

                _digestsLru.RemoveLast();
                _digestsByPath.Remove(tail.Value.Path);
                _cachedDigestEntryCount -= tail.Value.Digests.EntryCount;
                CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Snapshot);
            }
        }

        private sealed class ContainerDigests
        {
            private readonly Dictionary<(string SerializedFileName, long PathId), string> _byObject = new();
            private readonly Dictionary<(string SerializedFileName, long PathId), string> _failures = new();
            private Dictionary<(string SerializedFileName, long PathId), string?>? _companionByObject;
            private bool _hasContainerError;
            private string? _error;

            public int EntryCount => _byObject.Count + _failures.Count;

            public bool TryGetObjectCompanion((string SerializedFileName, long PathId) key, out string? companionName)
            {
                if (_byObject.ContainsKey(key))
                {
                    companionName = null;
                    _companionByObject?.TryGetValue(key, out companionName);
                    return true;
                }

                companionName = null;
                return false;
            }

            public bool HasAttempted((string SerializedFileName, long PathId) key) =>
                _hasContainerError || _byObject.ContainsKey(key) || _failures.ContainsKey(key);

            public bool TryGet((string SerializedFileName, long PathId) key, out string digest, out string reason)
            {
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

            public static ContainerDigests Read(
                string containerPath,
                HashSet<(string SerializedFileName, long PathId)> requestedObjects,
                CancellationToken ct)
            {
                var result = new ContainerDigests();
                result.ReadAdditional(containerPath, requestedObjects, ct);
                return result;
            }

            public void ReadAdditional(
                string containerPath,
                HashSet<(string SerializedFileName, long PathId)> requestedObjects,
                CancellationToken ct)
            {
                try
                {
                    using var manager = new AssetsManager
                    {
                        LazyLoading = true,
                        AutoLoadCatalogDependencies = false,
                        AutoLoadExternalDependencies = false,
                        InstanceLogger = new DummyLogger()
                    };
                    manager.LoadFiles(containerPath);

                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = ArrayPool<byte>.Shared.Rent(HashBufferSize);
                    try
                    {
                        foreach (var file in manager.assetsFileList)
                        {
                            if (requestedObjects.Count == 0)
                            {
                                break;
                            }

                            var fileKey = Normalize(file.fileName);
                            for (int i = 0; i < file.m_Objects.Count; i++)
                            {
                                if ((i & 0xFF) == 0)
                                {
                                    ct.ThrowIfCancellationRequested();
                                }

                                var info = file.m_Objects[i];
                                var key = (fileKey, info.m_PathID);
                                if (!requestedObjects.Contains(key))
                                {
                                    continue;
                                }

                                if (_byObject.ContainsKey(key) || _failures.ContainsKey(key))
                                {
                                    requestedObjects.Remove(key);
                                    if (requestedObjects.Count == 0)
                                    {
                                        break;
                                    }

                                    continue;
                                }

                                try
                                {
                                    _byObject[key] = HashObject(file, info, hash, buffer, out var companionName, ct);
                                    if (!string.IsNullOrEmpty(companionName))
                                    {
                                        _companionByObject ??= new Dictionary<(string, long), string?>();
                                        _companionByObject[key] = companionName;
                                    }
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    _failures[key] = $"could not read the asset bytes ({ex.Message})";
                                }

                                requestedObjects.Remove(key);
                                if (requestedObjects.Count == 0)
                                {
                                    break;
                                }
                            }
                        }

                        if (requestedObjects.Count > 0)
                        {
                            foreach (var key in requestedObjects)
                            {
                                if (!_byObject.ContainsKey(key) && !_failures.ContainsKey(key))
                                {
                                    _failures[key] = "asset was not found when the source file was reopened";
                                }
                            }

                            requestedObjects.Clear();
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _hasContainerError = true;
                    _error = $"source file could not be opened ({ex.Message})";
                    requestedObjects.Clear();
                }
            }

            private static string HashObject(
                SerializedFile file,
                ObjectInfo info,
                IncrementalHash hash,
                byte[] buffer,
                out string? companionName,
                CancellationToken ct)
            {
                companionName = null;
                var reader = new ObjectReader(file.reader, file, info);
                reader.Reset();
                long size = info.byteSize;
                if (info.byteStart < 0 || size < 0 || info.byteStart > reader.BaseStream.Length - size)
                {
                    throw new InvalidDataException("Serialized data lies outside the source file.");
                }

                bool completed = false;
                Span<byte> digest = stackalloc byte[32];
                try
                {
                    AppendTag(hash, "object-v2");
                    long remaining = size;
                    while (remaining > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int chunk = (int)Math.Min(remaining, HashBufferSize);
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
                            if (!string.IsNullOrWhiteSpace(sourcePath))
                            {
                                companionName = ExtractCompanionFileName(sourcePath);
                            }

                            if (resourceReader == null)
                            {
                                throw new FileNotFoundException(
                                    $"Streamed resource '{sourcePath}' referenced by {reader.type} could not be resolved.");
                            }

                            using var session = resourceReader.OpenReadSession();
                            AppendTag(hash, "stream-v1");
                            AppendTag(hash, session.Size);
                            for (long offset = 0; offset < session.Size;)
                            {
                                ct.ThrowIfCancellationRequested();
                                int chunk = (int)Math.Min(session.Size - offset, HashBufferSize);
                                session.ReadSegment(offset, buffer, 0, chunk);
                                hash.AppendData(buffer, 0, chunk);
                                offset += chunk;
                            }
                        }
                    }

                    hash.TryGetHashAndReset(digest, out _);
                    completed = true;
                    return Convert.ToHexStringLower(digest);
                }
                finally
                {
                    if (!completed)
                    {
                        hash.TryGetHashAndReset(digest, out _);
                    }
                }
            }

            private static string ExtractCompanionFileName(string sourcePath)
            {
                var normalized = sourcePath.Trim().Replace('\\', '/');
                int slash = normalized.LastIndexOf('/');
                return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
            }

            private static void AppendTag(IncrementalHash hash, long value)
            {
                Span<byte> buf = stackalloc byte[36];
                Utf8Formatter.TryFormat(value, buf.Slice(4), out int written);
                BinaryPrimitives.WriteInt32LittleEndian(buf, written);
                hash.AppendData(buf.Slice(0, 4 + written));
            }

            private static void AppendTag(IncrementalHash hash, string value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    Span<byte> zeroLen = stackalloc byte[4];
                    zeroLen.Clear();
                    hash.AppendData(zeroLen);
                    return;
                }

                if (value.Length <= 128)
                {
                    Span<byte> buf = stackalloc byte[4 + (128 * 3)];
                    int byteCount = Encoding.UTF8.GetBytes(value, buf.Slice(4));
                    BinaryPrimitives.WriteInt32LittleEndian(buf, byteCount);
                    hash.AppendData(buf.Slice(0, 4 + byteCount));
                    return;
                }

                int totalUtf8Bytes = Encoding.UTF8.GetByteCount(value);
                Span<byte> lengthBytes = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, totalUtf8Bytes);
                hash.AppendData(lengthBytes);

                const int chunkByteSize = 16 * 1024;
                int rentSize = Math.Min(totalUtf8Bytes, chunkByteSize);
                byte[] rented = ArrayPool<byte>.Shared.Rent(rentSize);
                try
                {
                    var encoder = Encoding.UTF8.GetEncoder();
                    ReadOnlySpan<char> remaining = value.AsSpan();
                    while (!remaining.IsEmpty)
                    {
                        encoder.Convert(remaining, rented.AsSpan(0, rentSize), flush: true, out int charsUsed, out int bytesUsed, out bool completed);
                        if (bytesUsed > 0)
                        {
                            hash.AppendData(rented, 0, bytesUsed);
                        }

                        remaining = remaining.Slice(charsUsed);
                        if (completed)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            internal static string Normalize(string? value)
            {
                return string.IsNullOrEmpty(value) ? string.Empty : value.Trim().ToUpperInvariant();
            }
        }
    }
}
