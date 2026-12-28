using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Collections.Concurrent;
using static AssetStudio.AssetInputDiscovery;

namespace AssetStudio;

internal sealed class AssetFileRegistry(AssetsManager manager)
{
    private const int AmbiguousFileIndex = -2;
    private static readonly StringComparer OsPathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed class PlayerLeafComparer : IEqualityComparer<(string PlayerDir, string Leaf)>
    {
        public bool Equals((string PlayerDir, string Leaf) x, (string PlayerDir, string Leaf) y) =>
            OsPathComparer.Equals(x.PlayerDir, y.PlayerDir)
            && StringComparer.OrdinalIgnoreCase.Equals(x.Leaf, y.Leaf);

        public int GetHashCode((string PlayerDir, string Leaf) obj) =>
            HashCode.Combine(
                OsPathComparer.GetHashCode(obj.PlayerDir),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Leaf));
    }

    private readonly ConcurrentDictionary<string, byte> assetsFileListHash = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, System.Threading.ManualResetEventSlim> assetsFileLoadEvents = new ConcurrentDictionary<string, System.Threading.ManualResetEventSlim>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _indexByOriginalPath = new(OsPathComparer);
    private readonly Dictionary<string, List<int>> _indicesByLeaf = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string PlayerDir, string Leaf), int> _indexByPlayerAndLeaf = new(new PlayerLeafComparer());
    private int _indexedRevision = -1;
    private int _indexedFileCount;

    internal void InvalidateIndices()
    {
        _indexByOriginalPath.Clear();
        _indicesByLeaf.Clear();
        _indexByPlayerAndLeaf.Clear();
        _indexedFileCount = 0;
        _indexedRevision = -1;
    }

    private static string NormalizeLeafName(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;

        int end = path.Length;
        while (end > 0 && path[end - 1] is '/' or '\\')
            end--;
        if (end == 0)
            return string.Empty;

        int start = path.AsSpan(0, end).LastIndexOfAny('/', '\\') + 1;
        return start == 0 && end == path.Length ? path : path.Substring(start, end - start);
    }

    private void EnsureFileLookupIndicesUnlocked()
    {
        var list = manager.assetsFileList;
        int currentRevision = manager.FileListRevision;
        if (_indexedRevision != currentRevision || _indexedFileCount > list.Count)
        {
            _indexByOriginalPath.Clear();
            _indicesByLeaf.Clear();
            _indexByPlayerAndLeaf.Clear();
            _indexedFileCount = 0;
            _indexedRevision = currentRevision;
        }

        for (int i = _indexedFileCount; i < list.Count; i++)
        {
            IndexFileAtUnlocked(list[i], i);
        }

        _indexedFileCount = list.Count;
    }

    private void IndexFileAtUnlocked(SerializedFile? file, int fileIndex)
    {
        if (file == null)
            return;

        if (!string.IsNullOrEmpty(file.originalPath))
        {
            if (!_indexByOriginalPath.TryAdd(file.originalPath, fileIndex)
                && _indexByOriginalPath[file.originalPath] != fileIndex)
            {
                _indexByOriginalPath[file.originalPath] = AmbiguousFileIndex;
            }
        }

        var playerDir = UnityPlayerScope.GetDataDirectory(file.originalPath) ?? string.Empty;
        var leaf1 = NormalizeLeafName(file.fileName);
        var leaf2 = NormalizeLeafName(file.originalPath);
        var leaf3 = NormalizeLeafName(file.fullName);

        if (leaf1.Length > 0)
            RegisterLeafIndexUnlocked(playerDir, leaf1, fileIndex);
        if (leaf2.Length > 0 && !StringComparer.OrdinalIgnoreCase.Equals(leaf2, leaf1))
            RegisterLeafIndexUnlocked(playerDir, leaf2, fileIndex);
        if (leaf3.Length > 0
            && !StringComparer.OrdinalIgnoreCase.Equals(leaf3, leaf1)
            && !StringComparer.OrdinalIgnoreCase.Equals(leaf3, leaf2))
            RegisterLeafIndexUnlocked(playerDir, leaf3, fileIndex);
    }

    private void RegisterLeafIndexUnlocked(string playerDir, string leaf, int fileIndex)
    {
        if (!_indicesByLeaf.TryGetValue(leaf, out var list))
        {
            list = new List<int>(1);
            _indicesByLeaf[leaf] = list;
        }
        list.Add(fileIndex);

        var key = (playerDir, leaf);
        if (!_indexByPlayerAndLeaf.TryAdd(key, fileIndex) && _indexByPlayerAndLeaf[key] != fileIndex)
        {
            _indexByPlayerAndLeaf[key] = AmbiguousFileIndex;
        }
    }

    internal int ResolveStandaloneFileIndexUnlocked(string sibling)
    {
        EnsureFileLookupIndicesUnlocked();
        if (_indexByOriginalPath.TryGetValue(sibling, out int idx))
        {
            if (idx >= 0)
                return idx;

            var leaf = NormalizeLeafName(sibling);
            if (leaf.Length > 0 && _indicesByLeaf.TryGetValue(leaf, out var bucket))
            {
                var list = manager.assetsFileList;
                for (int i = 0; i < bucket.Count; i++)
                {
                    int candidateIdx = bucket[i];
                    if (candidateIdx < list.Count && OsPathComparer.Equals(list[candidateIdx].originalPath, sibling))
                        return candidateIdx;
                }
            }
        }

        return -1;
    }

    internal bool TryResolveExternalFileIndexUnlocked(
        SerializedFile ownerFile,
        FileIdentifier external,
        out int resolvedIndex,
        out string[]? candidatePaths,
        out int[]? candidateIndices,
        out int candidateCount)
    {
        EnsureFileLookupIndicesUnlocked();
        resolvedIndex = -1;
        candidatePaths = null;
        candidateIndices = null;
        candidateCount = 0;

        var extFileLeaf = NormalizeLeafName(external.fileName);
        var extPathLeaf = NormalizeLeafName(external.pathName);
        if (extFileLeaf.Length == 0 && extPathLeaf.Length == 0)
            return true;

        bool hasDistinctSecondLeaf = extFileLeaf.Length > 0
            && extPathLeaf.Length > 0
            && !StringComparer.OrdinalIgnoreCase.Equals(extFileLeaf, extPathLeaf);
        string? extPath = external.pathName;
        bool samePlayerOnly = string.IsNullOrEmpty(extPath)
            || extPath.AsSpan().IndexOfAny('/', '\\') < 0
            || extPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
            || extPath.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
            || extPath.StartsWith("Library\\", StringComparison.OrdinalIgnoreCase)
            || extPath.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
            || extPath.StartsWith("Resources\\", StringComparison.OrdinalIgnoreCase);

        if (samePlayerOnly)
        {
            var playerDir = UnityPlayerScope.GetDataDirectory(ownerFile.originalPath) ?? string.Empty;
            if (!hasDistinctSecondLeaf)
            {
                var leaf = extFileLeaf.Length > 0 ? extFileLeaf : extPathLeaf;
                if (_indexByPlayerAndLeaf.TryGetValue((playerDir, leaf), out int idx) && idx >= 0)
                    resolvedIndex = idx;
                return true;
            }

            int match = -1;
            if (_indexByPlayerAndLeaf.TryGetValue((playerDir, extFileLeaf), out int firstIdx))
            {
                if (firstIdx == AmbiguousFileIndex)
                    return true;
                match = firstIdx;
            }
            if (_indexByPlayerAndLeaf.TryGetValue((playerDir, extPathLeaf), out int secondIdx))
            {
                if (secondIdx == AmbiguousFileIndex || (match >= 0 && match != secondIdx))
                    return true;
                match = secondIdx;
            }
            resolvedIndex = match;
            return true;
        }

        List<int>? firstBucket = extFileLeaf.Length > 0 && _indicesByLeaf.TryGetValue(extFileLeaf, out var b1) ? b1 : null;
        List<int>? secondBucket = hasDistinctSecondLeaf && _indicesByLeaf.TryGetValue(extPathLeaf, out var b2) ? b2 : null;
        int totalCapacity = (firstBucket?.Count ?? 0) + (secondBucket?.Count ?? 0);
        if (totalCapacity == 0)
            return true;

        var list = manager.assetsFileList;
        var paths = ArrayPool<string>.Shared.Rent(totalCapacity);
        var indices = ArrayPool<int>.Shared.Rent(totalCapacity);
        int written = 0;

        if (firstBucket != null)
        {
            for (int i = 0; i < firstBucket.Count; i++)
            {
                int idx = firstBucket[i];
                if (idx < list.Count)
                {
                    paths[written] = list[idx].originalPath ?? string.Empty;
                    indices[written] = idx;
                    written++;
                }
            }
        }

        if (secondBucket != null)
        {
            for (int i = 0; i < secondBucket.Count; i++)
            {
                int idx = secondBucket[i];
                if (idx >= list.Count)
                    continue;
                bool duplicate = false;
                if (firstBucket != null)
                {
                    for (int j = 0; j < firstBucket.Count; j++)
                    {
                        if (firstBucket[j] == idx)
                        {
                            duplicate = true;
                            break;
                        }
                    }
                }
                if (!duplicate)
                {
                    paths[written] = list[idx].originalPath ?? string.Empty;
                    indices[written] = idx;
                    written++;
                }
            }
        }

        if (written == 0)
        {
            ArrayPool<string>.Shared.Return(paths, clearArray: true);
            ArrayPool<int>.Shared.Return(indices);
            return true;
        }

        candidatePaths = paths;
        candidateIndices = indices;
        candidateCount = written;
        return false;
    }
    private System.Threading.ManualResetEventSlim GetAssetsFileLoadEvent(string? fileName)
    {
        return assetsFileLoadEvents.GetOrAdd(fileName ?? string.Empty, _ => new System.Threading.ManualResetEventSlim(false));
    }

    internal bool WaitForAssetsFileLoaded(string? fileName, int timeoutMilliseconds)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        if (TryFindSerializedFile(fileName, Path.IsPathFullyQualified(fileName) ? fileName : null, out _))
        {
            return true;
        }

        if (assetsFileLoadEvents.TryGetValue(fileName, out var eventHandle))
        {
            try
            {
                return eventHandle.Wait(timeoutMilliseconds);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        return false;
    }

    internal SerializedFile[] SnapshotAssetsFiles()
    {
        lock (manager.loadLock)
        {
            return manager.assetsFileList.ToArray();
        }
    }

    internal bool TryFindSerializedFile(string? serializedFileName, string? originalPath, out SerializedFile result)
    {
        lock (manager.loadLock)
        {
            result = null!;
            var list = manager.assetsFileList;
            if (list.Count == 0)
            {
                return false;
            }

            EnsureFileLookupIndicesUnlocked();

            if (!string.IsNullOrEmpty(originalPath))
            {
                var leaf = Path.GetFileName(serializedFileName);
                if (_indexByOriginalPath.TryGetValue(originalPath, out int exactIdx)
                    && exactIdx >= 0
                    && exactIdx < list.Count)
                {
                    var exactFile = list[exactIdx];
                    if (exactFile != null
                        && (string.IsNullOrEmpty(leaf) || string.Equals(exactFile.fileName, leaf, StringComparison.OrdinalIgnoreCase)))
                    {
                        result = exactFile;
                        return true;
                    }
                }

                if (!string.IsNullOrEmpty(leaf))
                {
                    if (_indicesByLeaf.TryGetValue(leaf, out var leafIndices))
                    {
                        for (int i = 0; i < leafIndices.Count; i++)
                        {
                            int idx = leafIndices[i];
                            if (idx < 0 || idx >= list.Count)
                                continue;
                            var file = list[idx];
                            if (file != null
                                && string.Equals(file.fileName, leaf, StringComparison.OrdinalIgnoreCase)
                                && (IsSameAssetSource(file.originalPath, originalPath) || IsSameAssetSource(file.fullName, originalPath)))
                            {
                                result = file;
                                return true;
                            }
                        }
                    }

                    return false;
                }

                result = list.FirstOrDefault(file =>
                    file != null
                    && (IsSameAssetSource(file.originalPath, originalPath) || IsSameAssetSource(file.fullName, originalPath)))!;
                return result != null;
            }

            if (!string.IsNullOrEmpty(serializedFileName))
            {
                var leafKey = NormalizeLeafName(serializedFileName);
                if (!string.IsNullOrEmpty(leafKey))
                {
                    if (_indicesByLeaf.TryGetValue(leafKey, out var leafIndices))
                    {
                        for (int i = 0; i < leafIndices.Count; i++)
                        {
                            int idx = leafIndices[i];
                            if (idx < 0 || idx >= list.Count)
                                continue;
                            var file = list[idx];
                            if (file == null || !string.Equals(file.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (result != null)
                            {
                                result = null!;
                                return false;
                            }
                            result = file;
                        }
                    }

                    return result != null;
                }

                foreach (var file in list)
                {
                    if (file == null || !string.Equals(file.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (result != null)
                    {
                        result = null!;
                        return false;
                    }
                    result = file;
                }
            }
        }

        return result != null;
    }


    internal ManualResetEventSlim? Reserve(string key, LoadContext context)
    {
        lock (manager.loadLock)
        {
            if (manager.IsCanceledOrSuperseded(context) || !assetsFileListHash.TryAdd(key, 0))
                return null;
            var registration = GetAssetsFileLoadEvent(key);
            registration.Reset();
            return registration;
        }
    }

    internal void Publish(SerializedFile file, LoadContext context)
    {
        lock (manager.loadLock)
        {
            manager.ThrowIfCanceledOrSuperseded(context);
            manager.assetsFileList.Add(file);
            context.LoadedAssetsFiles.Add(file);
            if (_indexedRevision == manager.FileListRevision && _indexedFileCount == manager.assetsFileList.Count - 1)
            {
                IndexFileAtUnlocked(file, _indexedFileCount);
                _indexedFileCount = manager.assetsFileList.Count;
            }
            GetAssetsFileLoadEvent(file.fileName).Set();
        }
    }

    internal void EndRegistration(string key, ManualResetEventSlim registration, bool published)
    {
        lock (manager.loadLock)
        {
            // Clear can replace both the event and its owner before the old parser exits.
            if (!assetsFileLoadEvents.TryGetValue(key, out var current) || !ReferenceEquals(registration, current))
                return;
            if (!published)
                assetsFileListHash.TryRemove(key, out _);
            registration.Set();
        }
    }

    internal List<ManualResetEventSlim> Reset()
    {
        assetsFileListHash.Clear();
        var events = new List<ManualResetEventSlim>(assetsFileLoadEvents.Values);
        assetsFileLoadEvents.Clear();
        return events;
    }

    internal void Rollback(LoadContext context)
    {
        var readersToClose = new List<FileReader>();
        HashSet<BinaryReader> resourceReadersToClose;
        var eventsToDispose = new List<ManualResetEventSlim>();
        lock (manager.loadLock)
        {
            var removed = new List<SerializedFile>();
            foreach (var file in context.LoadedAssetsFiles)
            {
                if (!manager.assetsFileList.Remove(file))
                    continue;
                removed.Add(file);
                manager.ProjectIndex.Arena.DetachSourceFile(file);
                file.ClearMaterializedObjects();
                if (file.reader != null)
                    readersToClose.Add(file.reader);
            }
            if (removed.Count != 0)
            {
                var remainingNames = manager.assetsFileList.Select(f => f.fileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var file in removed)
                    RemoveRegistration(file, remainingNames, eventsToDispose);
                manager.InvalidateFileIndices();
            }

            resourceReadersToClose = manager.Resources.Rollback(context);
            if (!context.TrackedBundleStreams.IsEmpty)
            {
                var owned = new HashSet<Stream>(context.TrackedBundleStreams, ReferenceEqualityComparer.Instance);
                var keep = new List<Stream>();
                while (manager.bundleStreams.TryTake(out var stream))
                {
                    if (!owned.Contains(stream))
                        keep.Add(stream);
                }
                foreach (var stream in keep)
                    manager.bundleStreams.Add(stream);
            }
        }

        foreach (var reader in readersToClose)
        {
            try { reader.Close(); } catch { }
        }

        foreach (var resourceReader in resourceReadersToClose)
        {
            try { resourceReader.Close(); } catch { }
        }

        foreach (var evt in eventsToDispose)
        {
            try { evt.Dispose(); } catch { }
        }

        while (context.IsolatedResourceReaders.TryTake(out var isoReader))
        {
            try { isoReader?.Close(); } catch { }
        }

        while (context.TrackedBundleStreams.TryTake(out var stream))
        {
            try { stream?.Dispose(); } catch { }
        }

        while (context.BundleStreams.TryTake(out var stream))
        {
            try { stream?.Dispose(); } catch { }
        }
    }

    private static string GetFileLoadKey(SerializedFile file) =>
        file.fullName == file.originalPath ? file.fullName : file.fileName;

    // Caller holds loadLock. Standalone files signal both the physical path and the leaf name.
    private void RemoveRegistration(SerializedFile file, HashSet<string> remainingNames,
        List<ManualResetEventSlim> eventsToDispose)
    {
        var key = GetFileLoadKey(file);
        assetsFileListHash.TryRemove(key, out _);
        if (assetsFileLoadEvents.TryRemove(key, out var evt))
            eventsToDispose.Add(evt);
        if (!remainingNames.Contains(file.fileName) && !assetsFileListHash.ContainsKey(file.fileName)
            && assetsFileLoadEvents.TryRemove(file.fileName, out var nameEvent))
            eventsToDispose.Add(nameEvent);
    }

    public void ClearLoadedFilesKeepIndex()
    {
        var keptAnyFile = false;
        var readersToClose = new List<FileReader>();
        var eventsToDispose = new List<ManualResetEventSlim>();
        List<BinaryReader>? resourceReadersToClose = null;
        List<Stream>? streamsToDispose = null;

        lock (manager.loadLock)
        {
            var filesToRemove = new List<SerializedFile>();
            foreach (var assetsFile in manager.assetsFileList)
            {
                if (manager.ShouldKeepFileCallback != null && manager.ShouldKeepFileCallback(assetsFile.fileName))
                {
                    keptAnyFile = true;
                    continue;
                }

                manager.ProjectIndex.Arena.DetachSourceFile(assetsFile);

                assetsFile.ClearMaterializedObjects();
                if (assetsFile.reader != null)
                {
                    readersToClose.Add(assetsFile.reader);
                }
                filesToRemove.Add(assetsFile);
            }

            foreach (var file in filesToRemove)
            {
                manager.assetsFileList.Remove(file);
            }

            if (keptAnyFile)
            {
                if (filesToRemove.Count > 0)
                {
                    var remainingNames = manager.assetsFileList.Select(f => f.fileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var file in filesToRemove)
                    {
                        RemoveRegistration(file, remainingNames, eventsToDispose);
                    }
                }
            }
            else
            {
                foreach (var file in filesToRemove)
                {
                    assetsFileListHash.TryRemove(GetFileLoadKey(file), out _);
                }
                eventsToDispose = Reset();
                resourceReadersToClose = manager.Resources.DetachResourceReaders();
                streamsToDispose = new List<Stream>();
                while (manager.bundleStreams.TryTake(out var stream))
                {
                    if (stream != null)
                    {
                        streamsToDispose.Add(stream);
                    }
                }
            }

            manager.InvalidateFileIndices();
        }

        foreach (var reader in readersToClose)
        {
            try { reader.Close(); } catch { }
        }

        foreach (var eventHandle in eventsToDispose)
        {
            try { eventHandle.Dispose(); } catch { }
        }

        if (resourceReadersToClose != null)
        {
            foreach (var resourceReader in resourceReadersToClose)
            {
                try { resourceReader.Close(); } catch { }
            }
        }

        if (streamsToDispose != null)
        {
            foreach (var stream in streamsToDispose)
            {
                try { stream.Dispose(); } catch { }
            }
        }

        if (!keptAnyFile)
        {
            manager.LruCache.Clear();
        }
        else
        {
            manager.LruCache.RemoveUnloaded();
        }
    }

    public List<SerializedFile> UnloadSerializedFiles(
        IEnumerable<SerializedFile> filesToUnload,
        Func<SerializedFile, bool>? shouldKeepFile = null)
    {
        var unloaded = new List<SerializedFile>();
        if (filesToUnload == null)
        {
            return unloaded;
        }

        var candidates = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
        foreach (var sf in filesToUnload)
        {
            if (sf != null)
            {
                candidates.Add(sf);
            }
        }

        if (candidates.Count == 0)
        {
            return unloaded;
        }

        var readersToClose = new List<FileReader>();
        var eventsToDispose = new List<ManualResetEventSlim>();

        lock (manager.loadLock)
        {
            foreach (var sf in candidates)
            {
                if (shouldKeepFile != null && shouldKeepFile(sf))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(sf.fileName)
                    && manager.ShouldKeepFileCallback != null
                    && manager.ShouldKeepFileCallback(sf.fileName))
                {
                    continue;
                }

                var materialized = sf.SnapshotObjects();
                for (int i = 0; i < materialized.Length; i++)
                {
                    if (materialized[i] is Mesh mesh)
                    {
                        mesh.ReleaseProcessedData();
                    }
                }

                manager.ProjectIndex.Arena.DetachSourceFile(sf);
                sf.ClearMaterializedObjects();
                sf.m_Objects?.Clear();
                sf.m_Objects?.TrimExcess();
                sf.ObjectInfoDic?.Clear();
                sf.ObjectInfoDic?.TrimExcess();

                bool removedFromList = manager.assetsFileList.Remove(sf);
                var loadKey = GetFileLoadKey(sf);
                assetsFileListHash.TryRemove(loadKey, out _);
                if (!string.IsNullOrEmpty(sf.fullName))
                {
                    assetsFileListHash.TryRemove(sf.fullName, out _);
                }

                if (assetsFileLoadEvents.TryRemove(loadKey, out var evt))
                {
                    eventsToDispose.Add(evt);
                }

                if (!string.IsNullOrEmpty(sf.fileName))
                {
                    bool anotherUsesName = false;
                    for (int i = 0; i < manager.assetsFileList.Count; i++)
                    {
                        if (string.Equals(manager.assetsFileList[i]?.fileName, sf.fileName, StringComparison.OrdinalIgnoreCase))
                        {
                            anotherUsesName = true;
                            break;
                        }
                    }

                    if (!anotherUsesName)
                    {
                        assetsFileListHash.TryRemove(sf.fileName, out _);
                        if (assetsFileLoadEvents.TryRemove(sf.fileName, out var nameEvt) && !ReferenceEquals(nameEvt, evt))
                        {
                            eventsToDispose.Add(nameEvt);
                        }
                    }
                }

                if (sf.reader != null)
                {
                    readersToClose.Add(sf.reader);
                }

                if (removedFromList || sf.reader != null)
                {
                    unloaded.Add(sf);
                }
            }

            if (unloaded.Count > 0)
            {
                manager.InvalidateFileIndices();
            }
        }

        foreach (var reader in readersToClose)
        {
            try
            {
                reader.Close();
            }
            catch
            {
            }
        }

        foreach (var evt in eventsToDispose)
        {
            try
            {
                evt.Dispose();
            }
            catch
            {
            }
        }

        if (unloaded.Count > 0)
        {
            manager.LruCache.RemoveUnloaded();
        }

        return unloaded;
    }

    internal void ReleaseIsolatedContextKeepIndex(LoadContext context)
    {
        var keptAnyFile = false;
        var readersToClose = new List<FileReader>();
        var eventsToDispose = new List<ManualResetEventSlim>();

        lock (manager.loadLock)
        {
            var removed = new List<SerializedFile>();
            foreach (var assetsFile in context.LoadedAssetsFiles)
            {
                if (assetsFile == null || !manager.assetsFileList.Contains(assetsFile))
                {
                    continue;
                }

                if (!manager.IsGenerationStale(context) && manager.ShouldKeepFileCallback?.Invoke(assetsFile.fileName) == true)
                {
                    keptAnyFile = true;
                    continue;
                }

                manager.ProjectIndex.Arena.DetachSourceFile(assetsFile);

                assetsFile.ClearMaterializedObjects();
                if (assetsFile.reader != null)
                {
                    readersToClose.Add(assetsFile.reader);
                }

                manager.assetsFileList.Remove(assetsFile);
                removed.Add(assetsFile);
            }
            if (removed.Count != 0)
            {
                var remainingNames = manager.assetsFileList.Select(f => f.fileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var file in removed)
                    RemoveRegistration(file, remainingNames, eventsToDispose);
                manager.InvalidateFileIndices();
            }
            if (keptAnyFile && !manager.IsGenerationStale(context))
            {
                while (context.BundleStreams.TryTake(out var stream))
                    manager.bundleStreams.Add(stream);
            }
        }

        foreach (var evt in eventsToDispose)
            evt.Dispose();
        foreach (var reader in readersToClose)
        {
            try { reader.Close(); }
            catch { /* Continue releasing the remaining isolated streams. */ }
        }

        while (context.IsolatedResourceReaders.TryTake(out var resourceReader))
        {
            try
            {
                resourceReader?.Close();
            }
            catch
            {
                // Ignore reader close failure
            }
        }

        while (context.BundleStreams.TryTake(out var stream))
        {
            try { stream.Dispose(); } catch { }
        }
    }
}
