using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Collections.Concurrent;
using AssetStudio.Containers;

namespace AssetStudio;

internal sealed class ResourceReaderRegistry(AssetsManager manager)
{
    // Tracks every registered resource BinaryReader so Clear() disposes overwritten duplicates too.
    private readonly HashSet<LoadContext> pendingReplacements = new();
    private readonly ConcurrentBag<BinaryReader> ownedResourceReaders = new ConcurrentBag<BinaryReader>();
    private static string NormalizeResourceKey(string value)
    {
        return value.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
    }

    private static string? NormalizeBundleOwnerKey(string? bundleOriginalPath)
    {
        if (string.IsNullOrWhiteSpace(bundleOriginalPath))
        {
            return null;
        }

        try
        {
            return ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(bundleOriginalPath);
        }
        catch
        {
            return NormalizeResourceKey(bundleOriginalPath);
        }
    }

    internal bool TryGetBundleScopedResourceReader(
        string? bundleOriginalPath,
        string normalizedPath,
        string resourceFileName,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BinaryReader? reader)
    {
        reader = null;
        var ownerKey = NormalizeBundleOwnerKey(bundleOriginalPath);
        if (ownerKey == null)
        {
            return false;
        }

        if (TryLookupScopedReader(ownerKey, normalizedPath, resourceFileName, out reader))
        {
            return true;
        }

        // For archive virtual paths (e.g. game.apk!assets/bin/Data/data.unity3d),
        // also resolve sibling resources registered under the archive's directory scope or root scope.
        if (ArchiveContainerReader.TrySplitVirtualPath(ownerKey, out var archiveOwner, out var entryPath))
        {
            int lastSlash = entryPath.LastIndexOf('/');
            if (lastSlash > 0)
            {
                var siblingDirOwner = NormalizeBundleOwnerKey(
                    ArchiveContainerReader.FormatVirtualPath(archiveOwner, entryPath.Substring(0, lastSlash)));
                if (siblingDirOwner != null
                    && !string.Equals(siblingDirOwner, ownerKey, StringComparison.Ordinal)
                    && TryLookupScopedReader(siblingDirOwner, normalizedPath, resourceFileName, out reader))
                {
                    return true;
                }
            }

            var archiveOwnerKey = NormalizeBundleOwnerKey(archiveOwner);
            if (archiveOwnerKey != null && TryLookupScopedReader(archiveOwnerKey, normalizedPath, resourceFileName, out reader))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryLookupScopedReader(
        string ownerKey,
        string normalizedPath,
        string resourceFileName,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BinaryReader? reader)
    {
        reader = null;
        if (!manager.bundleResourceFileReaders.TryGetValue(ownerKey, out var scopedReaders))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(normalizedPath) && scopedReaders.TryGetValue(normalizedPath, out var directReader))
        {
            reader = directReader;
            return true;
        }

        if (!string.IsNullOrEmpty(resourceFileName) && scopedReaders.TryGetValue(resourceFileName, out var namedReader))
        {
            reader = namedReader;
            return true;
        }

        return false;
    }

    internal void RegisterResourceFileReader(BinaryReader? reader, LoadContext? context, string? bundleOwnerPath, params string?[] keys)
    {
        if (reader == null)
        {
            return;
        }

        if (context != null && context.IsolateStreams)
        {
            context.IsolatedResourceReaders.Add(reader);
            return;
        }

        void Store(ConcurrentDictionary<string, BinaryReader> index, string key)
        {
            if (context != null && index.TryGetValue(key, out var previous) && !ReferenceEquals(previous, reader))
            {
                pendingReplacements.Add(context);
                (context.ReplacedResources ??= new()).Push(new Replacement(index, key, previous, reader));
            }
            index[key] = reader;
        }

        void StoreKeys()
        {
            var ownerKey = NormalizeBundleOwnerKey(bundleOwnerPath);
            ConcurrentDictionary<string, BinaryReader>? scopedReaders = ownerKey != null
                ? manager.bundleResourceFileReaders.GetOrAdd(ownerKey, static _ => new ConcurrentDictionary<string, BinaryReader>(StringComparer.OrdinalIgnoreCase))
                : null;

            foreach (var key in keys)
            {
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                Store(manager.resourceFileReaders, key);
                var normalizedKey = NormalizeResourceKey(key);
                Store(manager.resourceFileReaders, normalizedKey);

                if (scopedReaders != null)
                {
                    Store(scopedReaders, key);
                    Store(scopedReaders, normalizedKey);
                    var leafName = Path.GetFileName(normalizedKey);
                    if (!string.IsNullOrEmpty(leafName))
                    {
                        Store(scopedReaders, leafName);
                    }
                }
            }
        }

        if (context != null)
        {
            lock (manager.loadLock)
            {
                if (manager.IsCanceledOrSuperseded(context))
                {
                    try { reader.Close(); } catch { }
                    return;
                }

                context.TrackedResourceReaders.Add(reader);
                ownedResourceReaders.Add(reader);
                StoreKeys();
            }
            return;
        }

        lock (manager.loadLock)
        {
            ownedResourceReaders.Add(reader);
            StoreKeys();
        }
    }

    internal List<BinaryReader> DetachResourceReaders()
    {
        var disposed = new HashSet<BinaryReader>(ReferenceEqualityComparer.Instance);
        var toClose = new List<BinaryReader>();
        while (ownedResourceReaders.TryTake(out var ownedReader))
        {
            if (ownedReader != null && disposed.Add(ownedReader))
            {
                toClose.Add(ownedReader);
            }
        }

        foreach (var resourceFileReader in manager.resourceFileReaders)
        {
            if (resourceFileReader.Value != null && disposed.Add(resourceFileReader.Value))
            {
                toClose.Add(resourceFileReader.Value);
            }
        }

        foreach (var scoped in manager.bundleResourceFileReaders)
        {
            foreach (var entry in scoped.Value)
            {
                if (entry.Value != null && disposed.Add(entry.Value))
                {
                    toClose.Add(entry.Value);
                }
            }
        }

        manager.resourceFileReaders.Clear();
        manager.bundleResourceFileReaders.Clear();
        ownedResourceReaders.Clear();
        pendingReplacements.Clear();
        return toClose;
    }

    internal void DisposeResourceReaders()
    {
        foreach (var reader in DetachResourceReaders())
        {
            reader.Close();
        }
    }


    internal sealed class Replacement(ConcurrentDictionary<string, BinaryReader> index, string key, BinaryReader previous, BinaryReader reader)
    {
        public readonly ConcurrentDictionary<string, BinaryReader> Index = index;
        public readonly string Key = key;
        public readonly BinaryReader ReplacementReader = reader;
        public BinaryReader? Previous = previous;
    }

    internal void Commit(LoadContext context)
    {
        if (context.ReplacedResources == null)
            return;
        lock (manager.loadLock)
        {
            pendingReplacements.Remove(context);
            context.ReplacedResources = null;
        }
    }

    internal HashSet<BinaryReader> Rollback(LoadContext context)
    {
        var resourceReadersToClose = new HashSet<BinaryReader>(ReferenceEqualityComparer.Instance);
        pendingReplacements.Remove(context);
        while (context.ReplacedResources != null && context.ReplacedResources.TryPop(out var entry))
        {
            if (entry.Previous != null && entry.Index.TryUpdate(entry.Key, entry.Previous, entry.ReplacementReader))
                continue;

            // A newer, still provisional registration can shadow this one. Splice the aborted
            // reader out of its undo chain so a second rollback never revives a closed stream.
            foreach (var pending in pendingReplacements)
            {
                foreach (var newer in pending.ReplacedResources!)
                {
                    if (ReferenceEquals(newer.Previous, entry.ReplacementReader)
                        && ReferenceEquals(newer.Index, entry.Index)
                        && StringComparer.OrdinalIgnoreCase.Equals(newer.Key, entry.Key))
                        newer.Previous = entry.Previous;
                }
            }
        }

        while (context.TrackedResourceReaders.TryTake(out var trackedReader))
        {
            if (trackedReader != null)
            {
                resourceReadersToClose.Add(trackedReader);
            }
        }

        if (resourceReadersToClose.Count > 0)
        {
            foreach (var pending in pendingReplacements)
            {
                foreach (var entry in pending.ReplacedResources!)
                {
                    if (entry.Previous != null && resourceReadersToClose.Contains(entry.Previous))
                        entry.Previous = null;
                }
            }
            foreach (var pair in manager.resourceFileReaders.ToArray())
            {
                if (resourceReadersToClose.Contains(pair.Value))
                {
                    ((ICollection<KeyValuePair<string, BinaryReader>>)manager.resourceFileReaders).Remove(pair);
                }
            }

            foreach (var ownerPair in manager.bundleResourceFileReaders.ToArray())
            {
                var scoped = ownerPair.Value;
                foreach (var entry in scoped.ToArray())
                {
                    if (resourceReadersToClose.Contains(entry.Value))
                    {
                        ((ICollection<KeyValuePair<string, BinaryReader>>)scoped).Remove(entry);
                    }
                }

                if (scoped.IsEmpty)
                {
                    manager.bundleResourceFileReaders.TryRemove(ownerPair.Key, out _);
                }
            }
        }

        if (resourceReadersToClose.Count > 0)
        {
            var keep = new List<BinaryReader>();
            while (ownedResourceReaders.TryTake(out var reader))
            {
                if (!resourceReadersToClose.Contains(reader))
                    keep.Add(reader);
            }
            foreach (var reader in keep)
                ownedResourceReaders.Add(reader);
        }
        return resourceReadersToClose;
    }
}
