using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using static AssetStudio.AssetsManager;

namespace AssetStudio;

internal sealed class AssetHandleMaterializer(AssetsManager manager)
{
    internal readonly struct MaterializationKey : IEquatable<MaterializationKey>
    {
        public readonly SerializedFile File;
        public readonly long PathId;

        public MaterializationKey(SerializedFile file, long pathId)
        {
            File = file;
            PathId = pathId;
        }

        public bool Equals(MaterializationKey other) =>
            ReferenceEquals(File, other.File) && PathId == other.PathId;

        public override bool Equals(object? obj) => obj is MaterializationKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(File), PathId);
    }

    internal sealed class InFlightMaterialization
    {
        public readonly TaskCompletionSource<Object?> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsEviction;
        public bool RetryRequired;
    }

    internal readonly struct EvictionLease : IDisposable
    {
        private readonly ConcurrentDictionary<MaterializationKey, InFlightMaterialization>? _map;
        private readonly MaterializationKey _key;
        private readonly InFlightMaterialization? _entry;

        internal EvictionLease(
            ConcurrentDictionary<MaterializationKey, InFlightMaterialization> map,
            MaterializationKey key,
            InFlightMaterialization entry)
        {
            _map = map;
            _key = key;
            _entry = entry;
        }

        public void Dispose()
        {
            if (_map != null && _entry != null)
            {
                _map.TryRemove(new KeyValuePair<MaterializationKey, InFlightMaterialization>(_key, _entry));
                _entry.Completion.TrySetResult(null);
            }
        }
    }

    private readonly ConcurrentDictionary<MaterializationKey, InFlightMaterialization> _inFlight = new();
    private long _materializationDecodeCount;
    private long _coalescedMaterializationCount;

    internal long MaterializationDecodeCount => Interlocked.Read(ref _materializationDecodeCount);
    internal long CoalescedMaterializationCount => Interlocked.Read(ref _coalescedMaterializationCount);

    internal bool TryBeginEviction(SerializedFile? file, long pathId, out EvictionLease lease)
    {
        if (file == null)
        {
            lease = default;
            return true;
        }

        var key = new MaterializationKey(file, pathId);
        var entry = new InFlightMaterialization { IsEviction = true };
        if (!_inFlight.TryAdd(key, entry))
        {
            lease = default;
            return false;
        }

        lease = new EvictionLease(_inFlight, key, entry);
        return true;
    }

    internal Object? ResolveHandle(AssetHandle? handle, FileReader? sharedLocalReader)
    {
        if (handle == null) return null;
        var cachedObj = handle.RealObject;
        if (cachedObj != null)
        {
            if (handle.ArenaIndex < 0 && handle.SourceFile is { } cachedSourceFile)
            {
                if (!cachedSourceFile.TryGetObject(handle.PathID, out var liveObj) || !ReferenceEquals(liveObj, cachedObj))
                {
                    lock (handle.SyncRoot)
                    {
                        if (ReferenceEquals(handle.RealObject, cachedObj))
                        {
                            handle.RealObject = null;
                        }
                    }
                    cachedObj = null;
                }
            }

            if (cachedObj != null)
            {
                if (manager.LazyLoading)
                {
                    manager.LruCache.RecordLoadedAccess(handle, cachedObj);
                }
                return cachedObj;
            }
        }

        while (true)
        {
            var assetsFile = handle.SourceFile;
            if (assetsFile == null || manager.IsDisposed)
            {
                return null;
            }

            var key = new MaterializationKey(assetsFile, handle.PathID);
            var ownFlight = new InFlightMaterialization();
            var activeFlight = _inFlight.GetOrAdd(key, ownFlight);

            if (ReferenceEquals(activeFlight, ownFlight))
            {
                Object? result = null;
                bool shouldRecordAccess = false;
                bool retryRequired = false;
                bool ownerShouldRetry = false;
                try
                {
                    result = MaterializeAsOwner(handle, assetsFile, sharedLocalReader, out shouldRecordAccess, out retryRequired, out ownerShouldRetry);
                }
                finally
                {
                    ownFlight.RetryRequired = retryRequired;
                    _inFlight.TryRemove(new KeyValuePair<MaterializationKey, InFlightMaterialization>(key, ownFlight));
                    ownFlight.Completion.TrySetResult(result);
                }

                if (ownerShouldRetry)
                {
                    continue;
                }

                if (shouldRecordAccess && result != null)
                {
                    manager.LruCache.RecordLoadedAccess(handle, result);
                }

                return result;
            }

            if (activeFlight.IsEviction)
            {
                activeFlight.Completion.Task.GetAwaiter().GetResult();
                continue;
            }

            Interlocked.Increment(ref _coalescedMaterializationCount);
            var sharedResult = activeFlight.Completion.Task.GetAwaiter().GetResult();
            if (sharedResult == null)
            {
                if (activeFlight.RetryRequired)
                {
                    continue;
                }
                return null;
            }

            if (handle.ArenaIndex >= 0 && ReferenceEquals(handle.RealObject, sharedResult))
            {
                if (manager.LazyLoading)
                {
                    manager.LruCache.RecordLoadedAccess(handle, sharedResult);
                }
                return sharedResult;
            }

            // Distinct or standalone wrapper handle for the same (SerializedFile, PathID): attach only if still live.
            if (TryAttachIfLive(key, handle, assetsFile, sharedResult, out var liveResult, out bool retry))
            {
                if (manager.LazyLoading && liveResult != null)
                {
                    manager.LruCache.RecordLoadedAccess(handle, liveResult);
                }
                return liveResult;
            }

            if (!retry)
            {
                return null;
            }
        }
    }

    private bool TryAttachIfLive(
        MaterializationKey key,
        AssetHandle handle,
        SerializedFile assetsFile,
        Object expectedResult,
        out Object? liveResult,
        out bool retry)
    {
        liveResult = null;
        retry = false;
        var probe = new InFlightMaterialization();
        if (!_inFlight.TryAdd(key, probe))
        {
            retry = true;
            return false;
        }

        Object? attachedResult = null;
        bool probeRetry = false;
        try
        {
            long startEpoch = assetsFile.MaterializedClearEpoch;
            if (assetsFile.TryGetObject(handle.PathID, out var live) && live != null)
            {
                lock (handle.SyncRoot)
                {
                    if (!ReferenceEquals(handle.SourceFile, assetsFile))
                    {
                        probeRetry = true;
                        retry = true;
                        return false;
                    }
                    if (assetsFile.MaterializedClearEpoch != startEpoch)
                    {
                        probeRetry = true;
                        retry = !manager.IsDisposed && assetsFile.reader != null;
                        return false;
                    }
                    handle.RealObject = live;
                    if (assetsFile.MaterializedClearEpoch != startEpoch)
                    {
                        if (ReferenceEquals(handle.RealObject, live))
                        {
                            handle.RealObject = null;
                        }
                        probeRetry = true;
                        retry = !manager.IsDisposed && assetsFile.reader != null;
                        return false;
                    }
                }
                attachedResult = live;
                liveResult = live;
                return true;
            }

            probeRetry = true;
            retry = !manager.IsDisposed && assetsFile.reader != null;
            return false;
        }
        finally
        {
            probe.RetryRequired = probeRetry;
            _inFlight.TryRemove(new KeyValuePair<MaterializationKey, InFlightMaterialization>(key, probe));
            probe.Completion.TrySetResult(ReferenceEquals(attachedResult, expectedResult) ? expectedResult : attachedResult);
        }
    }

    private Object? MaterializeAsOwner(
        AssetHandle handle,
        SerializedFile assetsFile,
        FileReader? sharedLocalReader,
        out bool shouldRecordAccess,
        out bool retryRequired,
        out bool ownerShouldRetry)
    {
        shouldRecordAccess = false;
        retryRequired = false;
        ownerShouldRetry = false;
        try
        {
            long startEpoch = assetsFile.MaterializedClearEpoch;
            lock (handle.SyncRoot)
            {
                if (handle.RealObject is { } existingHandleObj)
                {
                    if (handle.ArenaIndex >= 0
                        || (assetsFile.TryGetObject(handle.PathID, out var liveHandleObj) && ReferenceEquals(liveHandleObj, existingHandleObj)))
                    {
                        shouldRecordAccess = manager.LazyLoading;
                        return existingHandleObj;
                    }
                    handle.RealObject = null;
                }

                if (!ReferenceEquals(handle.SourceFile, assetsFile))
                {
                    retryRequired = true;
                    return null;
                }

                if (assetsFile.TryGetObject(handle.PathID, out var alreadyInFile) && alreadyInFile != null)
                {
                    if (assetsFile.MaterializedClearEpoch != startEpoch)
                    {
                        retryRequired = true;
                        ownerShouldRetry = !manager.IsDisposed && assetsFile.reader != null;
                        return null;
                    }
                    handle.RealObject = alreadyInFile;
                    if (assetsFile.MaterializedClearEpoch != startEpoch)
                    {
                        if (ReferenceEquals(handle.RealObject, alreadyInFile))
                        {
                            handle.RealObject = null;
                        }
                        retryRequired = true;
                        ownerShouldRetry = !manager.IsDisposed && assetsFile.reader != null;
                        return null;
                    }
                    shouldRecordAccess = manager.LazyLoading;
                    return alreadyInFile;
                }
            }

            if (assetsFile.reader == null)
            {
                return null;
            }

            // Guard against duplicate filenames across directories (e.g., base game vs DLC/mod folder)
            // so a handle is never materialized against a different SerializedFile with mismatched offsets.
            if (!string.IsNullOrEmpty(handle.OriginalPath)
                && !string.IsNullOrEmpty(assetsFile.originalPath)
                && !AssetInputDiscovery.IsSameAssetSource(handle.OriginalPath, assetsFile.originalPath))
            {
                retryRequired = true;
                return null;
            }

            if (handle.ByteSize < 0 || handle.ByteSize > uint.MaxValue)
            {
                throw new InvalidDataException($"Asset handle PathID={handle.PathID} has out-of-range byte size {handle.ByteSize}.");
            }

            bool hasMetadata = assetsFile.TryGetObjectMetadata(
                handle.PathID,
                out long metaByteStart,
                out uint metaByteSize,
                out int metaClassId,
                out int metaTypeId);

            if (hasMetadata
                && (metaClassId != (int)handle.Type
                    || (handle.ByteSize != 0 && (metaByteStart != handle.ByteStart || metaByteSize != (uint)handle.ByteSize))))
            {
                retryRequired = true;
                return null;
            }

            SerializedType? existingSerializedType = hasMetadata
                ? assetsFile.ResolveSerializedTypeForObject(metaTypeId, metaClassId, handle.PathID)
                : null;

            var schemaContext = TypeTreeSchemaContext.FromSerializedFile(assetsFile);
            if (!assetsFile.IsTypeTreeEnabled
                && existingSerializedType is { m_Type: null, HasEmbeddedTypeTree: false, m_OldTypeHash.Length: 16 } missingType
                && !manager.TypeTreeStore.TryGetLearnedTypeTree(missingType.classID, missingType.m_OldTypeHash, schemaContext, out _)
                && !manager.TypeTreeStore.IsUnlearnedProbeAttempted(missingType.classID, missingType.m_OldTypeHash, schemaContext)
                && manager.ProjectIndex.Arena.Count > 0)
            {
                manager.EnsureLearnedTypeTreesForStrippedFiles(new[] { assetsFile }, new[] { handle.Type });
            }

            FileReader? ownedLocalReader = null;
            try
            {
                var activeReader = sharedLocalReader ?? (ownedLocalReader = assetsFile.reader.Clone());
                var objectInfo = hasMetadata
                    ? new ObjectInfo
                    {
                        m_PathID = handle.PathID,
                        byteStart = metaByteStart,
                        byteSize = metaByteSize,
                        classID = metaClassId,
                        typeID = metaTypeId,
                        serializedType = existingSerializedType
                    }
                    : new ObjectInfo
                    {
                        m_PathID = handle.PathID,
                        byteStart = handle.ByteStart,
                        byteSize = (uint)handle.ByteSize,
                        classID = (int)handle.Type,
                        serializedType = null
                    };

                var objectReader = new ObjectReader(activeReader, assetsFile, objectInfo);
                var obj = CreateObjectFromReader(objectReader);
                Interlocked.Increment(ref _materializationDecodeCount);
                obj.DetachTemporaryReader();

                lock (handle.SyncRoot)
                {
                    if (!ReferenceEquals(handle.SourceFile, assetsFile))
                    {
                        retryRequired = true;
                        return null;
                    }

                    if (!assetsFile.TryAddObjectIfEpochMatches(obj, startEpoch, out var attached) || attached == null)
                    {
                        retryRequired = true;
                        ownerShouldRetry = !manager.IsDisposed && assetsFile.reader != null;
                        return null;
                    }

                    if (assetsFile.MaterializedClearEpoch != startEpoch)
                    {
                        retryRequired = true;
                        ownerShouldRetry = !manager.IsDisposed && assetsFile.reader != null;
                        return null;
                    }

                    handle.RealObject = attached;
                    if (assetsFile.MaterializedClearEpoch != startEpoch)
                    {
                        if (ReferenceEquals(handle.RealObject, attached))
                        {
                            handle.RealObject = null;
                        }
                        retryRequired = true;
                        ownerShouldRetry = !manager.IsDisposed && assetsFile.reader != null;
                        return null;
                    }

                    shouldRecordAccess = manager.LazyLoading;
                    return attached;
                }
            }
            finally
            {
                ownedLocalReader?.Dispose();
            }
        }
        catch (Exception ex)
        {
            manager.LogError($"Error materializing object {handle.TypeString} PathID={handle.PathID}", ex);
            return null;
        }
    }
}
