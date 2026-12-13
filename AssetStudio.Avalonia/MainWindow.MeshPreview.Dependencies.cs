using AssetStudio;
using AssetStudio.Avalonia.Services;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

internal sealed class WeakPreviewTargetBox<T> where T : class
{
    public static readonly WeakPreviewTargetBox<T> ExplicitNull = new(null, isExplicitNull: true);

    private readonly WeakReference<T>? _weakRef;
    public bool IsExplicitNull { get; }

    private WeakPreviewTargetBox(T? target, bool isExplicitNull)
    {
        IsExplicitNull = isExplicitNull;
        _weakRef = target != null ? new WeakReference<T>(target) : null;
    }

    public static WeakPreviewTargetBox<T> Create(T? target)
    {
        return target == null ? ExplicitNull : new WeakPreviewTargetBox<T>(target, isExplicitNull: false);
    }

    public bool TryGetTarget(out T? target)
    {
        if (IsExplicitNull)
        {
            target = null;
            return true;
        }

        if (_weakRef != null && _weakRef.TryGetTarget(out var live))
        {
            target = live;
            return true;
        }

        target = null;
        return false;
    }
}

internal sealed class WeakPreviewValueCache<TKey, TValue>
    where TKey : class
    where TValue : class
{
    private readonly ConditionalWeakTable<TKey, TValue> _table = new();

    public bool TryGetValue(TKey key, [NotNullWhen(true)] out TValue? value)
    {
        if (key == null)
        {
            value = null;
            return false;
        }

        return _table.TryGetValue(key, out value);
    }

    public TValue this[TKey key]
    {
        set => _table.AddOrUpdate(key, value);
    }

    public bool Remove(TKey key) => key != null && _table.Remove(key);

    [return: NotNullIfNotNull(nameof(source))]
    public static implicit operator WeakPreviewValueCache<TKey, TValue>?(Dictionary<TKey, TValue>? source)
    {
        if (source == null)
        {
            return null;
        }

        var cache = new WeakPreviewValueCache<TKey, TValue>();
        foreach (var entry in source)
        {
            if (entry.Key != null && entry.Value != null)
            {
                cache._table.AddOrUpdate(entry.Key, entry.Value);
            }
        }

        return cache;
    }
}

internal sealed class WeakPreviewObjectCache<TKey, TValue> : IEnumerable<KeyValuePair<TKey, TValue?>>
    where TKey : class
    where TValue : class
{
    private readonly ConditionalWeakTable<TKey, WeakPreviewTargetBox<TValue>> _table = new();

    public bool TryGetValue(TKey key, out TValue? value)
    {
        if (key == null || !_table.TryGetValue(key, out var box))
        {
            value = null;
            return false;
        }

        if (box.TryGetTarget(out value))
        {
            return true;
        }

        _table.Remove(key);
        value = null;
        return false;
    }

    public TValue? this[TKey key]
    {
        get => TryGetValue(key, out var value) ? value : null;
        set
        {
            if (key != null)
            {
                _table.AddOrUpdate(key, WeakPreviewTargetBox<TValue>.Create(value));
            }
        }
    }

    public bool TryAdd(TKey key, TValue? value)
    {
        if (key == null || TryGetValue(key, out _))
        {
            return false;
        }

        _table.AddOrUpdate(key, WeakPreviewTargetBox<TValue>.Create(value));
        return true;
    }

    public bool Remove(TKey key) => key != null && _table.Remove(key);

    public int Count
    {
        get
        {
            int count = 0;
            foreach (var entry in _table)
            {
                if (entry.Value.TryGetTarget(out _))
                {
                    count++;
                }
            }

            return count;
        }
    }

    public IEnumerator<KeyValuePair<TKey, TValue?>> GetEnumerator()
    {
        foreach (var entry in _table)
        {
            if (entry.Value.TryGetTarget(out var target))
            {
                yield return new KeyValuePair<TKey, TValue?>(entry.Key, target);
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    [return: NotNullIfNotNull(nameof(source))]
    public static implicit operator WeakPreviewObjectCache<TKey, TValue>?(Dictionary<TKey, TValue?>? source)
    {
        if (source == null)
        {
            return null;
        }

        var cache = new WeakPreviewObjectCache<TKey, TValue>();
        foreach (var entry in source)
        {
            if (entry.Key != null)
            {
                cache._table.AddOrUpdate(entry.Key, WeakPreviewTargetBox<TValue>.Create(entry.Value));
            }
        }

        return cache;
    }
}

internal sealed class WeakPreviewNullableListCache<TKey, TItem>
    where TKey : class
    where TItem : class
{
    private readonly ConditionalWeakTable<TKey, WeakReference<TItem>?[]> _table = new();

    public bool TryGetValue(TKey key, [NotNullWhen(true)] out List<TItem?>? value)
    {
        if (key == null || !_table.TryGetValue(key, out var weakItems))
        {
            value = null;
            return false;
        }

        var list = new List<TItem?>(weakItems.Length);
        for (int i = 0; i < weakItems.Length; i++)
        {
            var weakRef = weakItems[i];
            if (weakRef == null)
            {
                list.Add(null);
            }
            else if (weakRef.TryGetTarget(out var target))
            {
                list.Add(target);
            }
            else
            {
                // An item in the cached list was evicted and collected; miss cleanly so caller re-resolves.
                _table.Remove(key);
                value = null;
                return false;
            }
        }

        value = list;
        return true;
    }

    public List<TItem?> this[TKey key]
    {
        set
        {
            if (key == null)
            {
                return;
            }

            if (value == null || value.Count == 0)
            {
                _table.AddOrUpdate(key, Array.Empty<WeakReference<TItem>?>());
                return;
            }

            var weakItems = new WeakReference<TItem>?[value.Count];
            for (int i = 0; i < value.Count; i++)
            {
                var item = value[i];
                weakItems[i] = item != null ? new WeakReference<TItem>(item) : null;
            }

            _table.AddOrUpdate(key, weakItems);
        }
    }

    public bool Remove(TKey key) => key != null && _table.Remove(key);

    [return: NotNullIfNotNull(nameof(source))]
    public static implicit operator WeakPreviewNullableListCache<TKey, TItem>?(Dictionary<TKey, List<TItem?>>? source)
    {
        if (source == null)
        {
            return null;
        }

        var cache = new WeakPreviewNullableListCache<TKey, TItem>();
        foreach (var entry in source)
        {
            if (entry.Key != null && entry.Value != null)
            {
                cache[entry.Key] = entry.Value;
            }
        }

        return cache;
    }
}

internal sealed class WeakPreviewObjectListCache<TKey, TItem>
    where TKey : class
    where TItem : class
{
    private readonly ConditionalWeakTable<TKey, List<WeakReference<TItem>>> _table = new();

    public bool TryGetValue(TKey key, [NotNullWhen(true)] out List<TItem>? value)
    {
        if (key == null || !_table.TryGetValue(key, out var weakList))
        {
            value = null;
            return false;
        }

        if (weakList.Count == 0)
        {
            value = new List<TItem>();
            return true;
        }

        var result = new List<TItem>(weakList.Count);
        for (int i = 0; i < weakList.Count; i++)
        {
            if (weakList[i].TryGetTarget(out var target))
            {
                result.Add(target);
            }
            else
            {
                _table.Remove(key);
                value = null;
                return false;
            }
        }

        value = result;
        return true;
    }

    public List<TItem> this[TKey key]
    {
        set
        {
            if (key == null)
            {
                return;
            }

            var weakList = new List<WeakReference<TItem>>(value?.Count ?? 0);
            if (value != null)
            {
                for (int i = 0; i < value.Count; i++)
                {
                    if (value[i] != null)
                    {
                        weakList.Add(new WeakReference<TItem>(value[i]));
                    }
                }
            }

            _table.AddOrUpdate(key, weakList);
        }
    }

    public void AddUnique(TKey key, TItem item, Func<TItem, TItem, bool> equals)
    {
        if (key == null || item == null)
        {
            return;
        }

        if (TryGetValue(key, out var existing))
        {
            for (int i = 0; i < existing.Count; i++)
            {
                if (equals(existing[i], item))
                {
                    return;
                }
            }

            existing.Add(item);
            this[key] = existing;
            return;
        }

        this[key] = new List<TItem> { item };
    }

    public bool Remove(TKey key) => key != null && _table.Remove(key);
}

internal sealed class WeakPreviewTextureSlotsCache
{
    private readonly ConditionalWeakTable<Material, Dictionary<string, WeakPreviewTargetBox<Texture2D>>> _table = new();

    public bool ContainsKey(Material material) => material != null && _table.TryGetValue(material, out _);

    public bool TryGetSlot(Material material, string slotName, out Texture2D? texture, out bool slotExists)
    {
        texture = null;
        slotExists = false;
        if (material == null || string.IsNullOrEmpty(slotName) || !_table.TryGetValue(material, out var slots))
        {
            return false;
        }

        lock (slots)
        {
            if (!slots.TryGetValue(slotName, out var box))
            {
                return false;
            }

            if (box.TryGetTarget(out texture))
            {
                slotExists = true;
                return true;
            }

            slots.Remove(slotName);
            return false;
        }
    }

    public void SetSlot(Material material, string slotName, Texture2D? texture)
    {
        if (material == null || string.IsNullOrEmpty(slotName))
        {
            return;
        }

        var slots = _table.GetValue(
            material,
            static _ => new Dictionary<string, WeakPreviewTargetBox<Texture2D>>(StringComparer.OrdinalIgnoreCase));
        lock (slots)
        {
            slots[slotName] = WeakPreviewTargetBox<Texture2D>.Create(texture);
        }
    }

    public bool TryGetLiveSlots(Material material, [NotNullWhen(true)] out Dictionary<string, Texture2D?>? result)
    {
        result = null;
        if (material == null || !_table.TryGetValue(material, out var slots))
        {
            return false;
        }

        var snapshot = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase);
        lock (slots)
        {
            List<string>? deadKeys = null;
            foreach (var entry in slots)
            {
                if (entry.Value.TryGetTarget(out var target))
                {
                    snapshot[entry.Key] = target;
                }
                else
                {
                    (deadKeys ??= new List<string>()).Add(entry.Key);
                }
            }

            if (deadKeys != null)
            {
                for (int i = 0; i < deadKeys.Count; i++)
                {
                    slots.Remove(deadKeys[i]);
                }
            }
        }

        result = snapshot;
        return true;
    }

    public void SetSlots(Material material, Dictionary<string, Texture2D?> slots)
    {
        if (material == null)
        {
            return;
        }

        var mapped = new Dictionary<string, WeakPreviewTargetBox<Texture2D>>(slots?.Count ?? 0, StringComparer.OrdinalIgnoreCase);
        if (slots != null)
        {
            foreach (var entry in slots)
            {
                mapped[entry.Key] = WeakPreviewTargetBox<Texture2D>.Create(entry.Value);
            }
        }

        _table.AddOrUpdate(material, mapped);
    }

    public void CopySlots(Material source, Material target)
    {
        if (source == null || target == null || ReferenceEquals(source, target))
        {
            return;
        }

        if (!_table.TryGetValue(source, out var sourceSlots))
        {
            return;
        }

        Dictionary<string, WeakPreviewTargetBox<Texture2D>> clone;
        lock (sourceSlots)
        {
            clone = new Dictionary<string, WeakPreviewTargetBox<Texture2D>>(sourceSlots, StringComparer.OrdinalIgnoreCase);
        }

        _table.AddOrUpdate(target, clone);
    }

    [return: NotNullIfNotNull(nameof(source))]
    public static implicit operator WeakPreviewTextureSlotsCache?(Dictionary<Material, Dictionary<string, Texture2D?>>? source)
    {
        if (source == null)
        {
            return null;
        }

        var cache = new WeakPreviewTextureSlotsCache();
        foreach (var entry in source)
        {
            if (entry.Key != null && entry.Value != null)
            {
                cache.SetSlots(entry.Key, entry.Value);
            }
        }

        return cache;
    }
}

public partial class MainWindow
{
    internal static List<ObjectInfo> CollectOffsetSortedObjectInfos(
        SerializedFile sourceFile,
        Func<ClassIDType, bool> predicate)
    {
        var result = new List<ObjectInfo>();
        if (sourceFile?.m_Objects == null || sourceFile.m_Objects.Count == 0)
        {
            return result;
        }

        long prevOffset = -1;
        bool outOfOrder = false;
        int count = sourceFile.m_Objects.Count;
        for (int i = 0; i < count; i++)
        {
            var info = sourceFile.m_Objects[i];
            if (!predicate(ClassIDTypeHelper.FromClassId(info.classID)))
            {
                continue;
            }

            if (info.byteStart < prevOffset)
            {
                outOfOrder = true;
            }

            prevOffset = info.byteStart;
            result.Add(info);
        }

        if (outOfOrder && result.Count > 1)
        {
            result.Sort(static (a, b) => a.byteStart.CompareTo(b.byteStart));
        }

        return result;
    }

    internal static AssetStudio.Object? ReadEphemeralObject(
        SerializedFile sourceFile,
        FileReader localReader,
        ObjectInfo info,
        bool useLightweight = true)
    {
        if (sourceFile == null || info == null)
        {
            return null;
        }

        if (sourceFile.TryGetObject(info.m_PathID, out var existing) && existing != null)
        {
            return existing;
        }

        try
        {
            var objectReader = new ObjectReader(localReader, sourceFile, info);
            var obj = useLightweight
                ? SemanticLightweightObjectFactory.CreateForSemanticGraph(objectReader)
                : AssetsManager.CreateObjectFromReader(objectReader);
            obj.DetachTemporaryReader();
            return obj;
        }
        catch
        {
            return null;
        }
    }

    internal static T? ReadEphemeralLocalObject<T>(
        SerializedFile sourceFile,
        FileReader localReader,
        long pathId,
        ClassIDType? expectedType = null,
        bool useLightweight = true)
        where T : AssetStudio.Object
    {
        if (sourceFile == null || pathId == 0)
        {
            return null;
        }

        if (sourceFile.TryGetObject(pathId, out var existing) && existing != null)
        {
            return existing as T;
        }

        if (sourceFile.ObjectInfoDic == null || !sourceFile.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
        {
            return null;
        }

        var classId = ClassIDTypeHelper.FromClassId(info.classID);
        if (expectedType.HasValue && classId != expectedType.Value)
        {
            return null;
        }

        if (!expectedType.HasValue && typeof(T) != typeof(AssetStudio.Object) && !AssetsManager.IsClassIdCompatibleWith<T>(classId))
        {
            return null;
        }

        return ReadEphemeralObject(sourceFile, localReader, info, useLightweight) as T;
    }

    private static bool TryPPtrMatchTarget(
        SerializedFile ownerFile,
        int fileId,
        long pathId,
        AssetStudio.Object targetObject,
        string targetAssetId)
    {
        if (pathId == 0 || fileId < 0 || ownerFile == null || targetObject == null)
        {
            return false;
        }

        if (fileId == 0)
        {
            return pathId == targetObject.m_PathID && ReferenceEquals(ownerFile, targetObject.assetsFile);
        }

        if (pathId != targetObject.m_PathID)
        {
            return false;
        }

        var resolved = Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(ownerFile, fileId, pathId);
        return !string.IsNullOrEmpty(resolved.AssetUniqueId)
            && !string.IsNullOrEmpty(targetAssetId)
            && string.Equals(resolved.AssetUniqueId, targetAssetId, StringComparison.Ordinal);
    }

    private SerializedFile? TryEnsureSingleExternalFileLoadedForPPtr(
        SerializedFile ownerFile,
        int fileId,
        CancellationToken cancellationToken = default)
    {
        if (ownerFile == null || fileId <= 0 || ownerFile.m_Externals == null || fileId - 1 >= ownerFile.m_Externals.Count)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var external = ownerFile.m_Externals[fileId - 1];
        if (external == null || (string.IsNullOrWhiteSpace(external.fileName) && string.IsNullOrWhiteSpace(external.pathName)))
        {
            return null;
        }

        var sibling = ownerFile.GetStandaloneExternalPath(external);
        if (TryGetLoadedExternalFile(external, sibling, out var loadedExternalFile))
        {
            return loadedExternalFile;
        }

        var sourcePath = sibling ?? ResolveIndexedExternalSourcePath(external);
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return null;
        }

        try
        {
            RemovePendingFileFromProgressiveQueue(sourcePath);
            assetsManager.LoadFilesForPreview(sourcePath);
            assetsManager.WaitForAssetsFileLoaded(sibling ?? external.fileName, 5000);
            if (TryGetLoadedExternalFile(external, sibling, out loadedExternalFile))
            {
                return loadedExternalFile;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to load external preview source {Path.GetFileName(sourcePath)}: {ex.Message}");
        }

        return null;
    }

    private T? ResolvePPtrOnDemandForPreview<T>(
        SerializedFile? ownerFile,
        PPtr<T>? ptr,
        ClassIDType? expectedType = null,
        FileReader? localReader = null,
        CancellationToken cancellationToken = default)
        where T : AssetStudio.Object
    {
        if (ownerFile == null || ptr == null || ptr.IsNull)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (ptr.m_FileID == 0)
        {
            if (ownerFile.TryGetObject(ptr.m_PathID, out var existingLocal))
            {
                return existingLocal as T;
            }

            if (assetsManager.ProjectIndex != null)
            {
                var localHandle = assetsManager.ProjectIndex.GetHandle(ownerFile, ptr.m_PathID)
                    ?? assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(ownerFile, ptr.m_PathID));
                if (localHandle != null
                    && (!expectedType.HasValue || localHandle.Type == expectedType.Value || localHandle.Type == ClassIDType.UnknownType))
                {
                    if (localHandle.SourceFile?.reader == null)
                    {
                        localHandle.SourceFile = ownerFile;
                    }

                    var activeReader = ReferenceEquals(localHandle.SourceFile, ownerFile) ? localReader : null;
                    var resolved = assetsManager.ResolveHandle(localHandle, activeReader);
                    if (resolved is T typedResolved)
                    {
                        ptr.ResetCache();
                        return typedResolved;
                    }
                }
            }

            if (ptr.TryGet(out var fallbackLocal) && fallbackLocal != null)
            {
                return fallbackLocal;
            }

            return null;
        }

        if (ptr.TryGetAssetsFile(out var alreadyLoadedTarget) && alreadyLoadedTarget != null)
        {
            if (alreadyLoadedTarget.TryGetObject(ptr.m_PathID, out var existingTarget))
            {
                return existingTarget as T;
            }

            var targetHandle = assetsManager.ProjectIndex?.GetHandle(alreadyLoadedTarget, ptr.m_PathID)
                ?? assetsManager.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(alreadyLoadedTarget, ptr.m_PathID));
            if (targetHandle != null
                && (!expectedType.HasValue || targetHandle.Type == expectedType.Value || targetHandle.Type == ClassIDType.UnknownType))
            {
                if (targetHandle.SourceFile?.reader == null)
                {
                    targetHandle.SourceFile = alreadyLoadedTarget;
                }

                var resolved = assetsManager.ResolveHandle(targetHandle);
                if (resolved is T typedResolved)
                {
                    ptr.ResetCache();
                    return typedResolved;
                }
            }
        }

        if (assetsManager.ProjectIndex != null)
        {
            var directRef = Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(ownerFile, ptr.m_FileID, ptr.m_PathID);
            if (!string.IsNullOrWhiteSpace(directRef.AssetUniqueId))
            {
                var indexedHandle = assetsManager.ProjectIndex.GetHandle(directRef.AssetUniqueId);
                if (indexedHandle != null
                    && (!expectedType.HasValue || indexedHandle.Type == expectedType.Value || indexedHandle.Type == ClassIDType.UnknownType))
                {
                    var resolved = ResolveSemanticRelationHandleForPreview(indexedHandle);
                    if (resolved is T typedResolved)
                    {
                        ptr.ResetCache();
                        return typedResolved;
                    }
                }
            }
        }

        // Load ONLY the single external file referenced by ptr.m_FileID if it was not yet loaded.
        var loadedExternal = TryEnsureSingleExternalFileLoadedForPPtr(ownerFile, ptr.m_FileID, cancellationToken);
        if (loadedExternal != null)
        {
            ptr.ResetCache();
            if (loadedExternal.TryGetObject(ptr.m_PathID, out var extObj))
            {
                return extObj as T;
            }

            var extHandle = assetsManager.ProjectIndex?.GetHandle(loadedExternal, ptr.m_PathID)
                ?? assetsManager.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(loadedExternal, ptr.m_PathID));
            if (extHandle != null)
            {
                if (extHandle.SourceFile?.reader == null)
                {
                    extHandle.SourceFile = loadedExternal;
                }

                if (assetsManager.ResolveHandle(extHandle) is T resolvedExt)
                {
                    ptr.ResetCache();
                    return resolvedExt;
                }
            }

            if (ptr.TryGet(out var extFallback) && extFallback != null)
            {
                return extFallback;
            }
        }

        return ptr.TryGet(out var finalTry) ? finalTry : null;
    }

    private void EnsureMeshPreviewDependenciesLoaded(Mesh mesh, CancellationToken cancellationToken = default)
    {
        if (!assetsManager.LazyLoading || mesh.assetsFile == null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        bool hasCachedMaterials = false;
        lock (previewCacheLock)
        {
            hasCachedMaterials = meshToMaterialsCache != null
                && meshToMaterialsCache.TryGetValue(mesh, out var cachedMats)
                && cachedMats != null
                && cachedMats.Any(m => m != null);
        }

        if (!hasCachedMaterials)
        {
            // Zero-limit, zero-retention streaming scan over 100% of local renderers without dumping
            // unrelated GameObjects/Transforms into SerializedFile.Objects or LruCache.
            TryResolveMaterialsFromLocalRenderersForPreview(mesh, cancellationToken: cancellationToken);
        }
    }

    private void EnsureMaterialPreviewDependenciesLoaded(Material material, CancellationToken cancellationToken = default)
    {
        if (!assetsManager.LazyLoading || material.assetsFile == null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Resolve ONLY the target material's m_Parent chain and m_SavedProperties.m_TexEnvs texture PPtrs
        // directly on demand via ProjectIndex — O(slots) instead of scanning the entire file.
        var visitedMaterials = new HashSet<string>(StringComparer.Ordinal);
        var localReaders = new Dictionary<SerializedFile, FileReader>(ReferenceEqualityComparer.Instance);
        try
        {
            FileReader? GetOrCloneLocalReader(SerializedFile? sf)
            {
                if (sf?.reader == null)
                {
                    return null;
                }

                if (!localReaders.TryGetValue(sf, out var cloned))
                {
                    cloned = sf.reader.Clone();
                    localReaders[sf] = cloned;
                }

                return cloned;
            }

            var current = material;
            while (current != null && current.assetsFile != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var matKey = AssetHandle.BuildUniqueID(current.assetsFile, current.m_PathID);
                if (!visitedMaterials.Add(matKey))
                {
                    break;
                }

                var texEnvs = current.m_SavedProperties?.m_TexEnvs;
                if (texEnvs != null && texEnvs.Length > 0)
                {
                    var seenPtrs = new HashSet<(int FileId, long PathId)>();
                    var localTexPtrs = new List<(PPtr<Texture> Ptr, long ByteStart)>();
                    var externalTexPtrs = new List<PPtr<Texture>>();

                    for (int i = 0; i < texEnvs.Length; i++)
                    {
                        var texPtr = texEnvs[i].Value?.m_Texture;
                        if (texPtr == null || texPtr.IsNull || !seenPtrs.Add((texPtr.m_FileID, texPtr.m_PathID)))
                        {
                            continue;
                        }

                        if (texPtr.m_FileID == 0
                            && current.assetsFile.ObjectInfoDic != null
                            && current.assetsFile.ObjectInfoDic.TryGetValue(texPtr.m_PathID, out var texInfo)
                            && texInfo != null)
                        {
                            localTexPtrs.Add((texPtr, texInfo.byteStart));
                        }
                        else
                        {
                            externalTexPtrs.Add(texPtr);
                        }
                    }

                    if (localTexPtrs.Count > 1)
                    {
                        localTexPtrs.Sort(static (a, b) => a.ByteStart.CompareTo(b.ByteStart));
                    }

                    var localReader = localTexPtrs.Count > 0 ? GetOrCloneLocalReader(current.assetsFile) : null;
                    for (int i = 0; i < localTexPtrs.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        _ = ResolvePPtrOnDemandForPreview(
                            current.assetsFile,
                            localTexPtrs[i].Ptr,
                            expectedType: null,
                            localReader: localReader,
                            cancellationToken: cancellationToken);
                    }

                    for (int i = 0; i < externalTexPtrs.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        _ = ResolvePPtrOnDemandForPreview(
                            current.assetsFile,
                            externalTexPtrs[i],
                            expectedType: null,
                            localReader: null,
                            cancellationToken: cancellationToken);
                    }
                }

                if (current.m_Parent == null || current.m_Parent.IsNull)
                {
                    break;
                }

                var parentReader = current.m_Parent.m_FileID == 0 ? GetOrCloneLocalReader(current.assetsFile) : null;
                current = ResolvePPtrOnDemandForPreview(
                    current.assetsFile,
                    current.m_Parent,
                    expectedType: ClassIDType.Material,
                    localReader: parentReader,
                    cancellationToken: cancellationToken);
            }
        }
        finally
        {
            foreach (var reader in localReaders.Values)
            {
                reader.Dispose();
            }
        }
    }

    private void EnsureSpritePreviewDependenciesLoaded(Sprite sprite, CancellationToken cancellationToken = default)
    {
        if (!assetsManager.LazyLoading || sprite.assetsFile == null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        ResolveSingleSpriteDependenciesOnDemand(sprite, allowStreamingAtlasLookup: true, cancellationToken);
    }

    private void ResolveSingleSpriteDependenciesOnDemand(
        Sprite sprite,
        bool allowStreamingAtlasLookup,
        CancellationToken cancellationToken)
    {
        if (sprite?.assetsFile == null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        ResetSpriteReferenceCache(sprite);

        SpriteAtlas? resolvedAtlas = null;
        if (sprite.m_SpriteAtlas != null && !sprite.m_SpriteAtlas.IsNull)
        {
            resolvedAtlas = ResolvePPtrOnDemandForPreview(
                sprite.assetsFile,
                sprite.m_SpriteAtlas,
                expectedType: ClassIDType.SpriteAtlas,
                localReader: null,
                cancellationToken: cancellationToken);
        }

        Texture2D? directTexture = null;
        if (sprite.m_RD != null)
        {
            if (sprite.m_RD.texture != null && !sprite.m_RD.texture.IsNull)
            {
                directTexture = ResolvePPtrOnDemandForPreview(
                    sprite.assetsFile,
                    sprite.m_RD.texture,
                    expectedType: ClassIDType.Texture2D,
                    localReader: null,
                    cancellationToken: cancellationToken);
            }

            if (sprite.m_RD.alphaTexture != null && !sprite.m_RD.alphaTexture.IsNull)
            {
                _ = ResolvePPtrOnDemandForPreview(
                    sprite.assetsFile,
                    sprite.m_RD.alphaTexture,
                    expectedType: ClassIDType.Texture2D,
                    localReader: null,
                    cancellationToken: cancellationToken);
            }

            if (sprite.m_RD.secondaryTextures != null)
            {
                for (int i = 0; i < sprite.m_RD.secondaryTextures.Length; i++)
                {
                    var secondaryPtr = sprite.m_RD.secondaryTextures[i]?.texture;
                    if (secondaryPtr != null && !secondaryPtr.IsNull)
                    {
                        _ = ResolvePPtrOnDemandForPreview(
                            sprite.assetsFile,
                            secondaryPtr,
                            expectedType: ClassIDType.Texture2D,
                            localReader: null,
                            cancellationToken: cancellationToken);
                    }
                }
            }
        }

        bool needsAtlasDiscovery = allowStreamingAtlasLookup
            && (resolvedAtlas == null || resolvedAtlas.m_IsVariant)
            && (sprite.m_RenderDataKey.Key != Guid.Empty || directTexture == null);

        if (needsAtlasDiscovery)
        {
            var discovered = FindOwningSpriteAtlasStreamingForSprites(
                new[] { sprite },
                cancellationToken);
            if (discovered.TryGetValue(sprite, out var matchedAtlas) && matchedAtlas != null)
            {
                if (resolvedAtlas == null || (resolvedAtlas.m_IsVariant && !matchedAtlas.m_IsVariant))
                {
                    resolvedAtlas = matchedAtlas;
                    sprite.m_SpriteAtlas?.Set(matchedAtlas);
                }
            }
        }

        if (resolvedAtlas != null)
        {
            ResolveSpriteAtlasEntryTexturesForSprite(resolvedAtlas, sprite, cancellationToken);
        }
    }

    private void ResolveSpriteAtlasEntryTexturesForSprite(
        SpriteAtlas atlas,
        Sprite sprite,
        CancellationToken cancellationToken)
    {
        if (atlas?.assetsFile == null || atlas.m_RenderDataMap == null)
        {
            return;
        }

        if (!atlas.m_RenderDataMap.TryGetValue(sprite.m_RenderDataKey, out var atlasData) || atlasData == null)
        {
            return;
        }

        atlasData.texture?.ResetCache();
        atlasData.alphaTexture?.ResetCache();
        if (atlasData.texture != null && !atlasData.texture.IsNull)
        {
            _ = ResolvePPtrOnDemandForPreview(
                atlas.assetsFile,
                atlasData.texture,
                expectedType: ClassIDType.Texture2D,
                localReader: null,
                cancellationToken: cancellationToken);
        }

        if (atlasData.alphaTexture != null && !atlasData.alphaTexture.IsNull)
        {
            _ = ResolvePPtrOnDemandForPreview(
                atlas.assetsFile,
                atlasData.alphaTexture,
                expectedType: ClassIDType.Texture2D,
                localReader: null,
                cancellationToken: cancellationToken);
        }

        if (atlasData.secondaryTextures != null)
        {
            for (int i = 0; i < atlasData.secondaryTextures.Length; i++)
            {
                var secondaryPtr = atlasData.secondaryTextures[i]?.texture;
                if (secondaryPtr != null && !secondaryPtr.IsNull)
                {
                    secondaryPtr.ResetCache();
                    _ = ResolvePPtrOnDemandForPreview(
                        atlas.assetsFile,
                        secondaryPtr,
                        expectedType: ClassIDType.Texture2D,
                        localReader: null,
                        cancellationToken: cancellationToken);
                }
            }
        }
    }

    private Dictionary<Sprite, SpriteAtlas> FindOwningSpriteAtlasStreamingForSprites(
        IReadOnlyList<Sprite> sprites,
        CancellationToken cancellationToken)
    {
        var matchedBySprite = new Dictionary<Sprite, SpriteAtlas>(ReferenceEqualityComparer.Instance);
        if (sprites == null || sprites.Count == 0)
        {
            return matchedBySprite;
        }

        var spriteByRenderKey = new Dictionary<KeyValuePair<Guid, long>, List<Sprite>>();
        var spriteByUniqueId = new Dictionary<string, Sprite>(StringComparer.Ordinal);
        var candidateFiles = new List<SerializedFile>();
        var seenFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);

        for (int i = 0; i < sprites.Count; i++)
        {
            var sprite = sprites[i];
            if (sprite?.assetsFile == null)
            {
                continue;
            }

            if (sprite.m_RenderDataKey.Key != Guid.Empty)
            {
                if (!spriteByRenderKey.TryGetValue(sprite.m_RenderDataKey, out var bucket))
                {
                    bucket = new List<Sprite>();
                    spriteByRenderKey[sprite.m_RenderDataKey] = bucket;
                }

                bucket.Add(sprite);
            }

            var spriteId = AssetHandle.BuildUniqueID(sprite.assetsFile, sprite.m_PathID);
            if (!string.IsNullOrWhiteSpace(spriteId))
            {
                spriteByUniqueId[spriteId] = sprite;
            }

            if (seenFiles.Add(sprite.assetsFile))
            {
                candidateFiles.Add(sprite.assetsFile);
            }
        }

        foreach (var loadedFile in GetLoadedFilesSnapshot())
        {
            if (loadedFile != null && seenFiles.Add(loadedFile))
            {
                candidateFiles.Add(loadedFile);
            }
        }

        var remainingNonVariant = new HashSet<Sprite>(sprites.Where(s => s?.assetsFile != null), ReferenceEqualityComparer.Instance);
        var bestMatchInfo = new Dictionary<Sprite, (SerializedFile File, long PathId, bool IsVariant)>(ReferenceEqualityComparer.Instance);

        foreach (var file in candidateFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (remainingNonVariant.Count == 0)
            {
                break;
            }

            if (file?.reader == null)
            {
                continue;
            }

            var atlasInfos = CollectOffsetSortedObjectInfos(file, static t => t == ClassIDType.SpriteAtlas);
            if (atlasInfos.Count == 0)
            {
                continue;
            }

            using var localReader = file.reader.Clone();
            for (int i = 0; i < atlasInfos.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (remainingNonVariant.Count == 0)
                {
                    break;
                }

                var info = atlasInfos[i];
                if (ReadEphemeralObject(file, localReader, info, useLightweight: false) is not SpriteAtlas atlas)
                {
                    continue;
                }

                List<Sprite>? hits = null;
                if (atlas.m_RenderDataMap != null && spriteByRenderKey.Count > 0)
                {
                    foreach (var keyEntry in spriteByRenderKey)
                    {
                        if (atlas.m_RenderDataMap.ContainsKey(keyEntry.Key))
                        {
                            hits ??= new List<Sprite>();
                            hits.AddRange(keyEntry.Value);
                        }
                    }
                }

                if (atlas.m_PackedSprites != null && atlas.m_PackedSprites.Length > 0 && spriteByUniqueId.Count > 0)
                {
                    for (int p = 0; p < atlas.m_PackedSprites.Length; p++)
                    {
                        var packedPtr = atlas.m_PackedSprites[p];
                        if (packedPtr == null || packedPtr.IsNull)
                        {
                            continue;
                        }

                        var packedId = packedPtr.m_FileID == 0
                            ? AssetHandle.BuildUniqueID(file, packedPtr.m_PathID)
                            : Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(file, packedPtr.m_FileID, packedPtr.m_PathID).AssetUniqueId;
                        if (!string.IsNullOrEmpty(packedId) && spriteByUniqueId.TryGetValue(packedId, out var matchedSprite))
                        {
                            hits ??= new List<Sprite>();
                            hits.Add(matchedSprite);
                        }
                    }
                }

                if (hits == null)
                {
                    continue;
                }

                for (int h = 0; h < hits.Count; h++)
                {
                    var sprite = hits[h];
                    if (!bestMatchInfo.TryGetValue(sprite, out var existing) || (existing.IsVariant && !atlas.m_IsVariant))
                    {
                        bestMatchInfo[sprite] = (file, info.m_PathID, atlas.m_IsVariant);
                        if (!atlas.m_IsVariant)
                        {
                            remainingNonVariant.Remove(sprite);
                        }
                    }
                }
            }
        }

        // Materialize ONLY the winning SpriteAtlas object(s) via ProjectIndex so PPtr<SpriteAtlas>.TryGet works seamlessly.
        var materializedAtlasCache = new Dictionary<(SerializedFile File, long PathId), SpriteAtlas?>();
        foreach (var entry in bestMatchInfo)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = (entry.Value.File, entry.Value.PathId);
            if (!materializedAtlasCache.TryGetValue(key, out var materializedAtlas))
            {
                if (key.File.TryGetObject(key.PathId, out var existingObj) && existingObj is SpriteAtlas existingAtlas)
                {
                    materializedAtlas = existingAtlas;
                }
                else
                {
                    var atlasHandle = assetsManager.ProjectIndex?.GetHandle(key.File, key.PathId)
                        ?? assetsManager.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(key.File, key.PathId));
                    if (atlasHandle != null)
                    {
                        if (atlasHandle.SourceFile?.reader == null)
                        {
                            atlasHandle.SourceFile = key.File;
                        }

                        materializedAtlas = assetsManager.ResolveHandle(atlasHandle) as SpriteAtlas;
                    }
                }

                materializedAtlasCache[key] = materializedAtlas;
            }

            if (materializedAtlas != null)
            {
                matchedBySprite[entry.Key] = materializedAtlas;
            }
        }

        return matchedBySprite;
    }

    private void EnsureAnimationClip2DPreviewDependenciesLoaded(AnimationClip clip, CancellationToken cancellationToken = default)
    {
        if (!assetsManager.LazyLoading || clip.assetsFile == null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var curves = clip.m_PPtrCurves;
        if (curves == null || curves.Length == 0)
        {
            return;
        }

        // Resolve ONLY the Sprite/Texture2D PPtrs referenced by clip.m_PPtrCurves (ZERO bulk file scan!).
        var seenPtrs = new HashSet<(int FileId, long PathId)>();
        var localPtrs = new List<(PPtr<AssetStudio.Object> Ptr, long ByteStart)>();
        var externalPtrs = new List<PPtr<AssetStudio.Object>>();
        var allPtrs = new List<PPtr<AssetStudio.Object>>();

        for (int c = 0; c < curves.Length; c++)
        {
            var curve = curves[c]?.curve;
            if (curve == null)
            {
                continue;
            }

            for (int k = 0; k < curve.Length; k++)
            {
                var ptr = curve[k]?.value;
                if (ptr == null || ptr.IsNull)
                {
                    continue;
                }

                allPtrs.Add(ptr);
                if (!seenPtrs.Add((ptr.m_FileID, ptr.m_PathID)))
                {
                    continue;
                }

                if (ptr.m_FileID == 0
                    && clip.assetsFile.ObjectInfoDic != null
                    && clip.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var info)
                    && info != null)
                {
                    localPtrs.Add((ptr, info.byteStart));
                }
                else
                {
                    externalPtrs.Add(ptr);
                }
            }
        }

        if (localPtrs.Count == 0 && externalPtrs.Count == 0)
        {
            return;
        }

        var resolvedSprites = new List<Sprite>();
        var seenSprites = new HashSet<Sprite>(ReferenceEqualityComparer.Instance);

        if (localPtrs.Count > 1)
        {
            localPtrs.Sort(static (a, b) => a.ByteStart.CompareTo(b.ByteStart));
        }

        if (localPtrs.Count > 0 && clip.assetsFile.reader != null)
        {
            using var localReader = clip.assetsFile.reader.Clone();
            for (int i = 0; i < localPtrs.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var obj = ResolvePPtrOnDemandForPreview(
                    clip.assetsFile,
                    localPtrs[i].Ptr,
                    expectedType: null,
                    localReader: localReader,
                    cancellationToken: cancellationToken);
                if (obj is Sprite sprite && seenSprites.Add(sprite))
                {
                    resolvedSprites.Add(sprite);
                }
            }
        }

        for (int i = 0; i < externalPtrs.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var obj = ResolvePPtrOnDemandForPreview(
                clip.assetsFile,
                externalPtrs[i],
                expectedType: null,
                localReader: null,
                cancellationToken: cancellationToken);
            if (obj is Sprite sprite && seenSprites.Add(sprite))
            {
                resolvedSprites.Add(sprite);
            }
        }

        for (int i = 0; i < allPtrs.Count; i++)
        {
            allPtrs[i].ResetCache();
        }

        if (resolvedSprites.Count == 0)
        {
            return;
        }

        var spritesNeedingAtlas = new List<Sprite>();
        for (int i = 0; i < resolvedSprites.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sprite = resolvedSprites[i];
            ResolveSingleSpriteDependenciesOnDemand(sprite, allowStreamingAtlasLookup: false, cancellationToken);

            bool hasResolvedNonVariantAtlas = sprite.m_SpriteAtlas != null
                && !sprite.m_SpriteAtlas.IsNull
                && sprite.m_SpriteAtlas.TryGet(out var existingAtlas)
                && existingAtlas != null
                && !existingAtlas.m_IsVariant;
            bool hasDirectTexture = sprite.m_RD?.texture != null
                && !sprite.m_RD.texture.IsNull
                && sprite.m_RD.texture.TryGet(out var directTex)
                && directTex != null;

            if (!hasResolvedNonVariantAtlas && (sprite.m_RenderDataKey.Key != Guid.Empty || !hasDirectTexture))
            {
                spritesNeedingAtlas.Add(sprite);
            }
        }

        if (spritesNeedingAtlas.Count > 0)
        {
            var matchedAtlases = FindOwningSpriteAtlasStreamingForSprites(spritesNeedingAtlas, cancellationToken);
            foreach (var entry in matchedAtlases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entry.Key.m_SpriteAtlas?.Set(entry.Value);
                ResolveSpriteAtlasEntryTexturesForSprite(entry.Value, entry.Key, cancellationToken);
            }
        }
    }

    private void EnsureIndexedExternalSourcesLoaded(SerializedFile sourceFile, CancellationToken cancellationToken = default)
    {
        if (sourceFile == null)
        {
            return;
        }

        var pending = new Queue<SerializedFile>();
        var processedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var processedExternals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Enqueue(sourceFile);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentFile = pending.Dequeue();
            if (currentFile == null || !processedFiles.Add(GetSerializedFileDependencyKey(currentFile)))
            {
                continue;
            }

            if (currentFile.m_Externals == null || currentFile.m_Externals.Count == 0)
            {
                continue;
            }

            foreach (var external in currentFile.m_Externals)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (external == null || (string.IsNullOrWhiteSpace(external.fileName) && string.IsNullOrWhiteSpace(external.pathName)))
                {
                    continue;
                }

                var sibling = currentFile.GetStandaloneExternalPath(external);
                var externalKey = sibling ?? $"{external.fileName}|{external.pathName}";
                if (!processedExternals.Add(externalKey))
                {
                    continue;
                }

                if (TryGetLoadedExternalFile(external, sibling, out var loadedExternalFile))
                {
                    pending.Enqueue(loadedExternalFile);
                    continue;
                }

                var sourcePath = sibling ?? ResolveIndexedExternalSourcePath(external);
                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    continue;
                }

                try
                {
                    RemovePendingFileFromProgressiveQueue(sourcePath);
                    assetsManager.LoadFilesForPreview(sourcePath);
                    assetsManager.WaitForAssetsFileLoaded(sibling ?? external.fileName, 5000);
                    if (TryGetLoadedExternalFile(external, sibling, out loadedExternalFile))
                    {
                        pending.Enqueue(loadedExternalFile);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to load external preview source {Path.GetFileName(sourcePath)}: {ex.Message}");
                }
            }
        }
    }

    private List<SerializedFile> GetLoadedFilesSnapshot()
    {
        lock (assetsManager.loadLock)
        {
            return assetsManager.assetsFileList.ToList();
        }
    }

    private bool TryGetLoadedExternalFile(FileIdentifier external, string? sibling, out SerializedFile sourceFile)
    {
        sourceFile = null!;
        if (external == null)
        {
            return false;
        }

        if (sibling != null)
            return assetsManager.TryFindSerializedFile(external.fileName, sibling, out sourceFile);

        if (!string.IsNullOrWhiteSpace(external.fileName)
            && ((assetsManager.TryFindSerializedFile(external.fileName, null, out sourceFile) && sourceFile != null)
                || (assetsManager.TryFindSerializedFile(external.fileName, external.pathName, out sourceFile) && sourceFile != null)))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(external.pathName)
            && assetsManager.TryFindSerializedFile(Path.GetFileName(external.pathName), external.pathName, out sourceFile)
            && sourceFile != null)
        {
            return true;
        }

        return false;
    }

    private string? ResolveIndexedExternalSourcePath(FileIdentifier external)
    {
        if (external == null)
        {
            return null;
        }

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddCandidateFileName(candidates, external.fileName);
        AddCandidateFileName(candidates, external.pathName);

        foreach (var candidate in candidates)
        {
            var direct = TryResolveExistingPath(candidate);
            if (!string.IsNullOrEmpty(direct))
            {
                return direct;
            }

            if (!string.IsNullOrEmpty(assetsManager.ProjectRoot))
            {
                direct = TryResolveExistingPath(Path.Combine(assetsManager.ProjectRoot, candidate));
                if (!string.IsNullOrEmpty(direct))
                {
                    return direct;
                }
            }

            if (lazySourcePathBySerializedFile.TryGetValue(candidate, out var mappedSourcePath))
            {
                direct = TryResolveExistingPath(mappedSourcePath);
                if (!string.IsNullOrEmpty(direct))
                {
                    return direct;
                }
            }

            var indexedPath = assetsManager.ProjectIndex
                .GetHandlesForFile(candidate)
                .Select(ResolveLazyHandleSourcePath)
                .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
            if (!string.IsNullOrEmpty(indexedPath))
            {
                return indexedPath;
            }
        }

        foreach (var candidate in candidates)
        {
            var found = FindSourceFileByNameInProjectRoot(candidate);
            if (!string.IsNullOrEmpty(found))
            {
                return found;
            }
        }

        return null;
    }

    private static string GetSerializedFileDependencyKey(SerializedFile file)
    {
        if (!string.IsNullOrWhiteSpace(file.originalPath))
        {
            return file.originalPath;
        }

        if (!string.IsNullOrWhiteSpace(file.fullName))
        {
            return file.fullName;
        }

        return file.fileName ?? string.Empty;
    }

    private static void PrepareLoadedSpriteAtlasReferencesForPreview(List<SerializedFile> filesSnapshot, CancellationToken cancellationToken = default)
    {
        if (filesSnapshot.Count == 0)
        {
            return;
        }

        var sprites = new List<Sprite>();
        var atlases = new List<SpriteAtlas>();
        foreach (var file in filesSnapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var objects = file.SnapshotObjects();

            foreach (var obj in objects)
            {
                if (obj is Sprite sprite)
                {
                    ResetSpriteReferenceCache(sprite);
                    sprites.Add(sprite);
                }
                else if (obj is SpriteAtlas atlas)
                {
                    ResetSpriteAtlasReferenceCache(atlas);
                    atlases.Add(atlas);
                }
            }
        }

        if (sprites.Count == 0 || atlases.Count == 0)
        {
            return;
        }

        var spriteAtlasCache = new Dictionary<KeyValuePair<Guid, long>, SpriteAtlas>();
        foreach (var atlas in atlases)
        {
            if (atlas.m_RenderDataMap != null)
            {
                foreach (var key in atlas.m_RenderDataMap.Keys)
                {
                    spriteAtlasCache[key] = atlas;
                }
            }

            foreach (var packedSprite in atlas.m_PackedSprites ?? Array.Empty<PPtr<Sprite>>())
            {
                if (packedSprite != null && packedSprite.TryGet(out var sprite) && sprite != null)
                {
                    if (sprite.m_SpriteAtlas == null || sprite.m_SpriteAtlas.IsNull)
                    {
                        sprite.m_SpriteAtlas?.Set(atlas);
                    }
                    else if (sprite.m_SpriteAtlas.TryGet(out var oldAtlas) && oldAtlas?.m_IsVariant == true)
                    {
                        sprite.m_SpriteAtlas.Set(atlas);
                    }
                }
            }
        }

        foreach (var sprite in sprites)
        {
            if (sprite.m_SpriteAtlas != null
                && !sprite.m_SpriteAtlas.IsNull
                && sprite.m_SpriteAtlas.TryGet(out _))
            {
                continue;
            }

            if (sprite.m_RenderDataKey.Key != Guid.Empty
                && spriteAtlasCache.TryGetValue(sprite.m_RenderDataKey, out var atlas)
                && sprite.m_SpriteAtlas != null)
            {
                sprite.m_SpriteAtlas.Set(atlas);
            }
        }
    }

    private static void ResetSpriteReferenceCache(Sprite sprite)
    {
        sprite.m_SpriteAtlas?.ResetCache();
        if (sprite.m_RD == null)
        {
            return;
        }

        sprite.m_RD.texture?.ResetCache();
        sprite.m_RD.alphaTexture?.ResetCache();
        foreach (var secondaryTexture in sprite.m_RD.secondaryTextures ?? Array.Empty<SecondarySpriteTexture>())
        {
            secondaryTexture?.texture?.ResetCache();
        }
    }

    private static void ResetSpriteAtlasReferenceCache(SpriteAtlas atlas)
    {
        foreach (var packedSprite in atlas.m_PackedSprites ?? Array.Empty<PPtr<Sprite>>())
        {
            packedSprite?.ResetCache();
        }

        if (atlas.m_RenderDataMap == null)
        {
            return;
        }

        foreach (var data in atlas.m_RenderDataMap.Values)
        {
            data.texture?.ResetCache();
            data.alphaTexture?.ResetCache();
            foreach (var secondaryTexture in data.secondaryTextures ?? Array.Empty<SecondarySpriteTexture>())
            {
                secondaryTexture?.texture?.ResetCache();
            }
        }
    }

    private void MaterializeReferenceObjects(
        SerializedFile sourceFile,
        HashSet<ClassIDType> referenceTypes,
        LazyConnectionBuildDiagnostics? diagnostics = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sourceFile?.reader == null || referenceTypes == null || referenceTypes.Count == 0)
        {
            return;
        }

        // Collect strictly from sourceFile.m_Objects sorted by byteStart and resolve only handles whose
        // origin matches sourceFile / OriginalPath so duplicate fileName origins never collide.
        var matchingInfos = CollectOffsetSortedObjectInfos(sourceFile, referenceTypes.Contains);
        if (matchingInfos.Count == 0)
        {
            return;
        }

        var handles = new List<AssetHandle>(matchingInfos.Count);
        for (int i = 0; i < matchingInfos.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = matchingInfos[i];
            var handle = assetsManager.ProjectIndex?.GetHandle(sourceFile, info.m_PathID)
                ?? assetsManager.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(sourceFile, info.m_PathID));
            if (handle == null)
            {
                continue;
            }

            if (!ReferenceEquals(handle.SourceFile, sourceFile)
                && !string.IsNullOrEmpty(handle.OriginalPath)
                && !string.IsNullOrEmpty(sourceFile.originalPath)
                && !IsSameLazySource(handle.OriginalPath, sourceFile.originalPath))
            {
                continue;
            }

            if (handle.ByteStart != info.byteStart || (uint)handle.ByteSize != info.byteSize)
            {
                continue;
            }

            handles.Add(handle);
        }

        diagnostics?.RecordMaterializationCandidateCount(handles.Count);
        if (handles.Count == 0)
        {
            return;
        }

        using var sharedReader = sourceFile.reader.Clone();
        for (int i = 0; i < handles.Count; i++)
        {
            var handle = handles[i];
            cancellationToken.ThrowIfCancellationRequested();
            if ((i & 0xFF) == 0)
            {
                AssetsManager.ThrowIfMemoryPressureTooHigh("materializing preview reference objects");
            }

            if (handle.SourceFile?.reader == null)
            {
                handle.SourceFile = sourceFile;
            }
            else if (!ReferenceEquals(handle.SourceFile, sourceFile))
            {
                continue;
            }

            var obj = assetsManager.ResolveHandle(handle, sharedReader);
            if (obj == null)
            {
                diagnostics?.RecordFailedObject();
                continue;
            }

            diagnostics?.RecordResolvedObject(handle.Type);
            if (handle.Tag is AssetItem item)
            {
                UpdateLazyAssetItemHandle(item, handle);
            }
        }
    }

    private void BuildLazyPreviewReferenceIndexes(List<SerializedFile> filesSnapshot)
    {
        BuildAssetReferenceIndexesBackground(
            filesSnapshot,
            new List<AssetItem>(),
            out _,
            out var localMeshToMaterialsCache,
            out var localMeshAssociatedRenderersCache,
            out var localMeshSourceTypesCache,
            out var localMaterialMainTextureCache,
            out var localMaterialPreviewMaterialCache,
            out var localMaterialTextureSlotsCache,
            out var localSemanticRelations);

        // Merge into existing weak RAM caches rather than wiping previously resolved entries.
        // Never cache all-null material lists so unresolved external PPtrs do not block on-demand cross-bundle lookup.
        lock (previewCacheLock)
        {
            meshToMaterialsCache ??= new WeakPreviewNullableListCache<Mesh, Material>();
            foreach (var entry in localMeshToMaterialsCache)
            {
                if (entry.Value != null && entry.Value.Any(m => m != null))
                {
                    meshToMaterialsCache[entry.Key] = entry.Value;
                }
            }

            meshAssociatedRenderersCache ??= new WeakPreviewValueCache<Mesh, List<string>>();
            foreach (var entry in localMeshAssociatedRenderersCache)
            {
                meshAssociatedRenderersCache[entry.Key] = entry.Value;
            }

            meshSourceTypesCache ??= new WeakPreviewValueCache<Mesh, HashSet<string>>();
            foreach (var entry in localMeshSourceTypesCache)
            {
                meshSourceTypesCache[entry.Key] = entry.Value;
            }

            materialMainTextureCache ??= new WeakPreviewObjectCache<Material, Texture2D>();
            foreach (var entry in localMaterialMainTextureCache)
            {
                materialMainTextureCache[entry.Key] = entry.Value;
            }

            materialPreviewMaterialCache ??= new WeakPreviewObjectCache<Material, Material>();
            foreach (var entry in localMaterialPreviewMaterialCache)
            {
                materialPreviewMaterialCache[entry.Key] = entry.Value;
            }

            materialTextureSlotsCache ??= new WeakPreviewTextureSlotsCache();
            foreach (var entry in localMaterialTextureSlotsCache)
            {
                materialTextureSlotsCache.SetSlots(entry.Key, entry.Value);
            }
        }

        EnqueueLazySemanticRelationsBackfill(localSemanticRelations);
    }

    private void EnqueueLazySemanticRelationsBackfill(SemanticAssetRelations? relations)
    {
        if (relations == null || !relations.HasRelations || currentScanResult == null)
        {
            return;
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }

        try
        {
            var signature = _sqliteCache.GetFolderSignature(currentScanResult);
            var backfill = new SemanticAssetRelations();
            backfill.MeshRenderers.AddRange(relations.MeshRenderers);
            backfill.MeshMaterials.AddRange(relations.MeshMaterials);
            foreach (var mt in relations.MaterialTextures)
            {
                backfill.MaterialTextures.Add(new SemanticMaterialTextureRelation(
                    mt.MaterialAssetId,
                    mt.PreviewMaterialAssetId,
                    mt.SlotName,
                    mt.SlotIndex,
                    mt.TextureAssetId,
                    mt.TextureFileId,
                    mt.TexturePathId,
                    mt.IsResolved,
                    mt.IsMainTexture,
                    mt.ScaleX,
                    mt.ScaleY,
                    mt.OffsetX,
                    mt.OffsetY,
                    "lazy_backfill"));
            }
            foreach (var mc in relations.MaterialCaches)
            {
                backfill.MaterialCaches.Add(new SemanticMaterialCacheEntry(
                    mc.MaterialAssetId,
                    mc.MaterialName,
                    mc.ParentMaterialAssetId,
                    mc.MainTextureAssetId,
                    mc.MainTextureSlotName,
                    mc.BaseColorR,
                    mc.BaseColorG,
                    mc.BaseColorB,
                    mc.BaseColorA,
                    mc.ShaderName,
                    mc.TextureSlotCount,
                    "lazy_backfill"));
            }
            foreach (var target in relations.AnimationClipTargets)
            {
                if (!string.IsNullOrEmpty(target.AvatarAssetId)
                    || !string.IsNullOrEmpty(target.MeshAssetId)
                    || !string.IsNullOrEmpty(target.ModelGroupId))
                {
                    backfill.AnimationClipTargets.Add(target);
                }
            }

            if (backfill.HasRelations)
            {
                _sqliteCache.EnqueueLazySemanticUpsert(folderPath, signature, backfill);
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to enqueue lazy semantic backfill: {ex.Message}");
        }
    }

    private static bool IsSameLazySource(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void BuildAssetReferenceIndexes()
    {
        BuildAssetReferenceIndexesBackground(
            assetsManager.assetsFileList,
            exportableAssets,
            out var localObjectToAssetItemCache,
            out var localMeshToMaterialsCache,
            out var localMeshAssociatedRenderersCache,
            out var localMeshSourceTypesCache,
            out var localMaterialMainTextureCache,
            out var localMaterialPreviewMaterialCache,
            out var localMaterialTextureSlotsCache,
            out var semanticRelations);

        lock (previewCacheLock)
        {
            objectToAssetItemCache = localObjectToAssetItemCache;
            meshToMaterialsCache = localMeshToMaterialsCache;
            meshAssociatedRenderersCache = localMeshAssociatedRenderersCache;
            meshSourceTypesCache = localMeshSourceTypesCache;
            materialMainTextureCache = localMaterialMainTextureCache;
            materialPreviewMaterialCache = localMaterialPreviewMaterialCache;
            materialTextureSlotsCache = localMaterialTextureSlotsCache;
        }

        if (!assetsManager.LazyLoading)
        {
            _ = Task.Run(() => TrySaveSemanticRelations(semanticRelations));
        }

        BuildAnimationPreviewIndexesBackground(
            assetsManager.assetsFileList,
            out var localAnimationClipAvatarCache,
            out var localAvatarMeshCache,
            out var localMeshAvatarCache,
            out var localAnimationClipTransformBindingsCache);

        lock (previewCacheLock)
        {
            animationClipAvatarCache = localAnimationClipAvatarCache;
            avatarMeshCache = localAvatarMeshCache;
            avatarMeshesCache = BuildAvatarMeshListCache(localAvatarMeshCache);
            meshAvatarCache = localMeshAvatarCache;
            animationClipTransformBindingsCache = localAnimationClipTransformBindingsCache;
        }
    }
}
