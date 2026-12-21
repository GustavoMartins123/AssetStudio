using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Collections.Concurrent;
using static AssetStudio.AssetInputDiscovery;

namespace AssetStudio;

internal sealed class AssetFileRegistry(AssetsManager manager)
{
    private readonly ConcurrentDictionary<string, byte> assetsFileListHash = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, System.Threading.ManualResetEventSlim> assetsFileLoadEvents = new ConcurrentDictionary<string, System.Threading.ManualResetEventSlim>(StringComparer.OrdinalIgnoreCase);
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
            if (!string.IsNullOrEmpty(originalPath))
            {
                var leaf = Path.GetFileName(serializedFileName);
                result = manager.assetsFileList.FirstOrDefault(file =>
                    (string.IsNullOrEmpty(leaf) || string.Equals(file.fileName, leaf, StringComparison.OrdinalIgnoreCase))
                    && (IsSameAssetSource(file.originalPath, originalPath) || IsSameAssetSource(file.fullName, originalPath)))!;
                if (result != null)
                {
                    return true;
                }
            }

            if (string.IsNullOrEmpty(originalPath) && !string.IsNullOrEmpty(serializedFileName))
            {
                result = manager.assetsFileList.FirstOrDefault(file =>
                    string.Equals(file.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase))!;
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
