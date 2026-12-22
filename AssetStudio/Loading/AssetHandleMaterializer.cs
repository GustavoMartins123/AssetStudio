using System;
using System.IO;
using static AssetStudio.AssetsManager;

namespace AssetStudio;

internal sealed class AssetHandleMaterializer(AssetsManager manager)
{
    internal Object? ResolveHandle(AssetHandle? handle, FileReader? sharedLocalReader)
    {
        if (handle == null) return null;
        var cachedObj = handle.RealObject;
        if (cachedObj != null)
        {
            if (manager.LazyLoading)
            {
                manager.LruCache.RecordLoadedAccess(handle, cachedObj);
            }
            return cachedObj;
        }

        bool shouldRecordAccess = false;
        Object? result;
        lock (handle.SyncRoot)
        {
            if (handle.RealObject != null)
            {
                shouldRecordAccess = manager.LazyLoading;
                result = handle.RealObject;
            }
            else
            {
                result = null;
                try
                {
                    var assetsFile = handle.SourceFile;
                    if (assetsFile == null)
                    {
                        return null;
                    }

                    // Check already-materialized objects BEFORE cloning FileReader / opening OS streams.
                    if (assetsFile.TryGetObject(handle.PathID, out var alreadyInFile) && alreadyInFile != null)
                    {
                        handle.RealObject = alreadyInFile;
                        shouldRecordAccess = manager.LazyLoading;
                        result = alreadyInFile;
                    }
                    else if (assetsFile.reader != null)
                    {
                        // Guard against duplicate filenames across directories (e.g., base game vs DLC/mod folder)
                        // so a handle is never materialized against a different SerializedFile with mismatched offsets.
                        if (string.IsNullOrEmpty(handle.OriginalPath)
                            || string.IsNullOrEmpty(assetsFile.originalPath)
                            || AssetInputDiscovery.IsSameAssetSource(handle.OriginalPath, assetsFile.originalPath))
                        {
                            if (handle.ByteSize < 0 || handle.ByteSize > uint.MaxValue)
                            {
                                throw new InvalidDataException($"Asset handle PathID={handle.PathID} has out-of-range byte size {handle.ByteSize}.");
                            }

                            assetsFile.ObjectInfoDic.TryGetValue(handle.PathID, out var existingObjectInfo);
                            if (existingObjectInfo == null
                                || (existingObjectInfo.classID == (int)handle.Type
                                    && (handle.ByteSize == 0 || (existingObjectInfo.byteStart == handle.ByteStart && existingObjectInfo.byteSize == (uint)handle.ByteSize))))
                            {
                                if (!assetsFile.IsTypeTreeEnabled
                                    && existingObjectInfo?.serializedType is { m_Type: null, HasEmbeddedTypeTree: false, m_OldTypeHash.Length: 16 } missingType
                                    && !manager.TypeTreeStore.TryGetLearnedTypeTree(missingType.classID, missingType.m_OldTypeHash, out _)
                                    && !manager.TypeTreeStore.IsUnlearnedProbeAttempted(missingType.classID, missingType.m_OldTypeHash)
                                    && manager.ProjectIndex.Arena.Count > 0)
                                {
                                    manager.EnsureLearnedTypeTreesForStrippedFiles(new[] { assetsFile }, new[] { handle.Type });
                                }

                                FileReader? ownedLocalReader = null;
                                try
                                {
                                    var activeReader = sharedLocalReader ?? (ownedLocalReader = assetsFile.reader.Clone());
                                    var objectInfo = existingObjectInfo ?? new ObjectInfo
                                    {
                                        m_PathID = handle.PathID,
                                        byteStart = handle.ByteStart,
                                        byteSize = (uint)handle.ByteSize,
                                        classID = (int)handle.Type,
                                        serializedType = null
                                    };

                                    var objectReader = new ObjectReader(activeReader, assetsFile, objectInfo);
                                    var obj = CreateObjectFromReader(objectReader);
                                    obj.DetachTemporaryReader();

                                    if (assetsFile.TryGetObject(obj.m_PathID, out var existing))
                                    {
                                        handle.RealObject = existing;
                                        shouldRecordAccess = manager.LazyLoading;
                                        result = existing;
                                    }
                                    else
                                    {
                                        handle.RealObject = obj;
                                        assetsFile.AddObject(obj);
                                        shouldRecordAccess = manager.LazyLoading;
                                        result = obj;
                                    }
                                }
                                finally
                                {
                                    ownedLocalReader?.Dispose();
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    manager.LogError($"Error materializing object {handle.TypeString} PathID={handle.PathID}", ex);
                    return null;
                }
            }
        }

        if (shouldRecordAccess && result != null)
        {
            manager.LruCache.RecordLoadedAccess(handle, result);
        }

        return result;
    }
}
