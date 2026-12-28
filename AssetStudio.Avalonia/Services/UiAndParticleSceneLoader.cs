#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

public sealed record UiOrParticleTargetDescriptor(
    string Label,
    SerializedFile SourceFile,
    long GameObjectPathId,
    long ComponentPathId,
    string SourceFileKey,
    bool IsActive,
    int RichnessScore);

/// <summary>
/// Fast, thread-safe, memory-less on-demand object materializer and target scanner
/// for UI Canvas and ParticleSystem previews and exports.
/// Avoids hydrating full scenes (20k+ objects) and resolves external files same-directory-first
/// so projects with duplicate filenames across base/DLC/mod directories never cross-contaminate.
/// </summary>
public static class UiAndParticleSceneLoader
{
    private const int DefaultMaxSubtreeNodes = int.MaxValue;

    private static readonly object ExternalLoadGate = new();
    private static readonly ConditionalWeakTable<AssetsManager, ConcurrentDictionary<string, Lazy<AssemblyLoader?>>> AutoAssemblyLoadersByManager = new();

    /// <summary>
    /// Locates the Unity Mono <c>Managed</c> assembly directory associated with <paramref name="sf"/>
    /// (checking the file's directory hierarchy, <c>AssetsManager.ProjectRoot</c>, <c>*_Data/Managed</c>,
    /// and <c>Data/Managed</c>). Returns <see langword="null"/> for IL2CPP builds or in-memory files.
    /// </summary>
    public static string? TryDiscoverManagedDirectory(SerializedFile? sf)
    {
        if (sf == null)
        {
            return null;
        }

        var searchRoots = new List<string>(6);
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddDirAndParents(string? startPath, bool isFilePath)
        {
            if (string.IsNullOrWhiteSpace(startPath))
            {
                return;
            }

            try
            {
                string? dir = isFilePath ? Path.GetDirectoryName(startPath) : startPath;
                for (int depth = 0; depth < 4 && !string.IsNullOrWhiteSpace(dir); depth++)
                {
                    string full = Path.GetFullPath(dir);
                    if (seenDirs.Add(full) && Directory.Exists(full))
                    {
                        searchRoots.Add(full);
                    }

                    var parent = Directory.GetParent(full);
                    if (parent == null || string.Equals(parent.FullName, full, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    dir = parent.FullName;
                }
            }
            catch
            {
                // Ignore invalid/virtual paths
            }
        }

        AddDirAndParents(sf.originalPath, isFilePath: true);
        AddDirAndParents(sf.assetsManager?.ProjectRoot, isFilePath: false);

        for (int i = 0; i < searchRoots.Count; i++)
        {
            string root = searchRoots[i];
            if (IsValidManagedAssemblyDirectory(root))
            {
                return root;
            }

            string directManaged = Path.Combine(root, "Managed");
            if (IsValidManagedAssemblyDirectory(directManaged))
            {
                return directManaged;
            }

            string dataManaged = Path.Combine(root, "Data", "Managed");
            if (IsValidManagedAssemblyDirectory(dataManaged))
            {
                return dataManaged;
            }

            try
            {
                foreach (var subDir in Directory.EnumerateDirectories(root, "*_Data"))
                {
                    string candidate = Path.Combine(subDir, "Managed");
                    if (IsValidManagedAssemblyDirectory(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch
            {
                // Ignore inaccessible directories
            }
        }

        return null;
    }

    /// <summary>
    /// Automatically discovers and caches a Mono <see cref="AssemblyLoader"/> scoped to the owning
    /// <see cref="AssetsManager"/> so Mono builds deserialize stripped <see cref="MonoBehaviour"/>
    /// components without manual wiring. Negative lookups (e.g. IL2CPP builds) are cached once per root.
    /// </summary>
    public static AssemblyLoader? TryGetOrLoadAutoAssemblyLoader(SerializedFile? sf)
    {
        if (sf == null)
        {
            return null;
        }

        string cacheKey = BuildManagedDiscoveryCacheKey(sf);
        if (sf.assetsManager is { } am)
        {
            var perManager = AutoAssemblyLoadersByManager.GetOrCreateValue(am);
            var lazy = perManager.GetOrAdd(cacheKey, _ => new Lazy<AssemblyLoader?>(() => LoadAutoAssemblyLoaderCore(sf), LazyThreadSafetyMode.ExecutionAndPublication));
            return lazy.Value;
        }

        return LoadAutoAssemblyLoaderCore(sf);
    }

    private static string BuildManagedDiscoveryCacheKey(SerializedFile sf)
    {
        if (!string.IsNullOrWhiteSpace(sf.assetsManager?.ProjectRoot))
        {
            try
            {
                return "root:" + Path.GetFullPath(sf.assetsManager.ProjectRoot);
            }
            catch
            {
                // Fall through to originalPath
            }
        }

        if (!string.IsNullOrWhiteSpace(sf.originalPath))
        {
            try
            {
                string? dir = Path.GetDirectoryName(sf.originalPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    return "dir:" + Path.GetFullPath(dir);
                }
            }
            catch
            {
                // Fall through to fileName
            }
        }

        return "file:" + (sf.fileName ?? string.Empty);
    }

    private static AssemblyLoader? LoadAutoAssemblyLoaderCore(SerializedFile sf)
    {
        string? managedDir = TryDiscoverManagedDirectory(sf);
        if (string.IsNullOrEmpty(managedDir))
        {
            return null;
        }

        try
        {
            var loader = new AssemblyLoader();
            loader.Load(managedDir);
            return loader.Loaded ? loader : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsValidManagedAssemblyDirectory(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return false;
            }

            // Require at least one managed DLL and verify this is actually a Managed/ folder
            // (not an arbitrary game root containing native DLLs like UnityPlayer.dll).
            string dirName = Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!dirName.Equals("Managed", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            foreach (var dll in Directory.EnumerateFiles(directoryPath, "*.dll"))
            {
                if (!string.IsNullOrEmpty(dll))
                {
                    return true;
                }
            }
            foreach (var dll in Directory.EnumerateFiles(directoryPath, "*.DLL"))
            {
                if (!string.IsNullOrEmpty(dll))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore unreadable directories
        }

        return false;
    }

    private sealed class ReaderScope : IDisposable
    {
        private readonly Dictionary<SerializedFile, FileReader> _readers = new(ReferenceEqualityComparer.Instance);

        public FileReader? GetOrClone(SerializedFile? sf)
        {
            if (sf?.reader == null)
            {
                return null;
            }

            if (_readers.TryGetValue(sf, out var existing))
            {
                return existing;
            }

            var cloned = sf.reader.Clone();
            _readers[sf] = cloned;
            return cloned;
        }

        public void Dispose()
        {
            foreach (var reader in _readers.Values)
            {
                try
                {
                    reader.Dispose();
                }
                catch
                {
                }
            }
            _readers.Clear();
        }
    }

    public static AssetStudio.Object? MaterializeSingleObject(SerializedFile? sf, long pathId) =>
        MaterializeSingleObject(sf, pathId, cacheInFile: true, sharedReader: null);

    public static AssetStudio.Object? ReadSingleObjectEphemeral(SerializedFile? sf, long pathId, FileReader? sharedReader = null) =>
        MaterializeSingleObject(sf, pathId, cacheInFile: false, sharedReader: sharedReader);

    public static AssetStudio.Object? MaterializeSingleObject(
        SerializedFile? sf,
        long pathId,
        bool cacheInFile,
        FileReader? sharedReader = null)
    {
        if (sf == null || pathId == 0)
        {
            return null;
        }

        if (sf.TryGetObject(pathId, out var existing) && existing != null)
        {
            if (cacheInFile && sf.assetsManager is { LazyLoading: true } existingAm)
            {
                var existingHandle = existingAm.ProjectIndex?.GetHandle(AssetHandle.BuildUniqueID(sf, pathId));
                if (existingHandle != null)
                {
                    existingAm.LruCache.RecordAccess(existingHandle);
                }
            }
            return existing;
        }

        var infoDic = sf.ObjectInfoDic;
        if ((sharedReader == null && sf.reader == null)
            || infoDic == null
            || !infoDic.TryGetValue(pathId, out var info)
            || info == null)
        {
            return null;
        }

        FileReader? ownedCloned = null;
        try
        {
            var activeReader = sharedReader ?? (ownedCloned = sf.reader.Clone());
            var objectReader = new ObjectReader(activeReader, sf, info);
            var created = AssetsManager.CreateObjectFromReader(objectReader);
            if (created == null)
            {
                return null;
            }

            created.DetachTemporaryReader();

            if (!cacheInFile)
            {
                return created;
            }

            if (sf.assetsManager is { LazyLoading: true } am)
            {
                var uniqueId = AssetHandle.BuildUniqueID(sf, pathId);
                var handle = am.ProjectIndex?.GetHandle(uniqueId);
                if (handle == null)
                {
                    handle = AssetHandle.CreateWithOrigin(
                        AssetHandleOrigin.Intern(sf),
                        uniqueId,
                        pathId,
                        type: created.type,
                        byteStart: info.byteStart,
                        byteSize: info.byteSize,
                        sourceFile: sf,
                        realObject: created);
                }

                lock (handle)
                {
                    if (sf.TryGetObject(pathId, out var canonical) && canonical != null)
                    {
                        handle.RealObject = canonical;
                        am.LruCache.RecordAccess(handle);
                        return canonical;
                    }

                    handle.RealObject = created;
                    sf.AddObject(created);
                    am.LruCache.RecordAccess(handle);
                    return created;
                }
            }

            sf.AddObject(created);
            return sf.TryGetObject(pathId, out var cached) && cached != null ? cached : created;
        }
        catch
        {
            return null;
        }
        finally
        {
            ownedCloned?.Dispose();
        }
    }

    /// <summary>
    /// Reads just the m_GameObject PPtr header of a Component/Canvas/ParticleSystem without
    /// constructing the full component object, then materializes only the owner GameObject.
    /// </summary>
    public static GameObject? TryReadOwnerGameObjectFast(SerializedFile? sf, long componentPathId) =>
        TryReadOwnerGameObjectFast(sf, componentPathId, readerScope: null, cacheInFile: true);

    private static GameObject? TryReadOwnerGameObjectFast(
        SerializedFile? sf,
        long componentPathId,
        ReaderScope? readerScope,
        bool cacheInFile)
    {
        if (sf == null || componentPathId == 0)
        {
            return null;
        }

        if (sf.TryGetObject(componentPathId, out var existing) && existing != null)
        {
            if (existing is GameObject existingGo)
            {
                return existingGo;
            }

            if (existing is Component existingComp && existingComp.m_GameObject != null && !existingComp.m_GameObject.IsNull)
            {
                if (existingComp.m_GameObject.m_FileID == 0)
                {
                    return MaterializeSingleObject(sf, existingComp.m_GameObject.m_PathID, cacheInFile, readerScope?.GetOrClone(sf)) as GameObject;
                }

                return existingComp.m_GameObject.TryGet(out var resolvedGo) ? resolvedGo : null;
            }
        }

        var infoDic = sf.ObjectInfoDic;
        if (sf.reader == null || infoDic == null || !infoDic.TryGetValue(componentPathId, out var info) || info == null)
        {
            return null;
        }

        if (info.classID == (int)ClassIDType.GameObject)
        {
            return MaterializeSingleObject(sf, componentPathId, cacheInFile, readerScope?.GetOrClone(sf)) as GameObject;
        }

        FileReader? ownedCloned = null;
        try
        {
            var activeReader = readerScope?.GetOrClone(sf) ?? (ownedCloned = sf.reader.Clone());
            var objReader = new ObjectReader(activeReader, sf, info);
            objReader.Reset();
            if (objReader.platform == BuildTarget.NoTarget)
            {
                objReader.ReadUInt32();
            }

            int fileId = objReader.ReadInt32();
            long goPathId = objReader.m_Version < SerializedFileFormatVersion.Unknown_14
                ? objReader.ReadInt32()
                : objReader.ReadInt64();
            if (goPathId == 0)
            {
                return null;
            }

            if (fileId == 0)
            {
                return MaterializeSingleObject(sf, goPathId, cacheInFile, activeReader) as GameObject;
            }

            var ptr = new PPtr<GameObject>(fileId, goPathId, sf);
            return ptr.TryGet(out var extGo) ? extGo : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            ownedCloned?.Dispose();
        }
    }

    public static Transform? MaterializeGameObjectComponentsAndTransform(GameObject? go, bool includeAllComponents = true) =>
        MaterializeGameObjectComponentsAndTransform(go, includeAllComponents, readerScope: null, cacheInFile: true);

    private static Transform? MaterializeGameObjectComponentsAndTransform(
        GameObject? go,
        bool includeAllComponents,
        ReaderScope? readerScope,
        bool cacheInFile)
    {
        if (go == null)
        {
            return null;
        }

        var sf = go.assetsFile;
        Transform? transform = go.m_Transform;

        if (sf != null && go.m_Components != null)
        {
            var sharedReader = readerScope?.GetOrClone(sf);
            for (int i = 0; i < go.m_Components.Length; i++)
            {
                var ptr = go.m_Components[i];
                if (ptr == null || ptr.IsNull || ptr.m_FileID != 0)
                {
                    continue;
                }

                if (!includeAllComponents)
                {
                    if (sf.TryGetObjectClassId(ptr.m_PathID, out int cid)
                        && cid != (int)ClassIDType.Transform
                        && cid != (int)ClassIDType.RectTransform
                        && cid != (int)ClassIDType.Canvas
                        && cid != (int)ClassIDType.ParticleSystem)
                    {
                        continue;
                    }
                }

                var comp = MaterializeSingleObject(sf, ptr.m_PathID, cacheInFile, sharedReader);
                switch (comp)
                {
                    case Transform tr:
                        transform ??= tr;
                        go.m_Transform ??= tr;
                        break;
                    case MeshFilter mf:
                        go.m_MeshFilter ??= mf;
                        break;
                    case MeshRenderer mr:
                        go.m_MeshRenderer ??= mr;
                        break;
                    case SkinnedMeshRenderer smr:
                        go.m_SkinnedMeshRenderer ??= smr;
                        break;
                }
            }
        }

        return transform;
    }

    public static bool GameObjectHasClassIdFast(GameObject? go, ClassIDType targetClassId)
    {
        if (go?.assetsFile == null || go.m_Components == null)
        {
            return false;
        }

        var sf = go.assetsFile;
        int wanted = (int)targetClassId;
        for (int i = 0; i < go.m_Components.Length; i++)
        {
            var ptr = go.m_Components[i];
            if (ptr == null || ptr.IsNull || ptr.m_FileID != 0)
            {
                continue;
            }

            if (sf.TryGetObjectClassId(ptr.m_PathID, out int cid) && cid == wanted)
            {
                return true;
            }

            if (sf.TryGetObject(ptr.m_PathID, out var existing) && existing != null && existing.type == targetClassId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Materializes ONLY the targeted UI Canvas or ParticleSystem GameObject subtree (ancestors to root + descendants),
    /// linking Transform/Component references in O(subtree size) without hydrating unrelated scene objects.
    /// </summary>
    public static GameObject? MaterializeSubtreeOnly(
        AssetStudio.Object? seedObject,
        bool walkUpToCanvas,
        bool walkUpToParticleRoot,
        CancellationToken cancellationToken,
        int maxNodes = DefaultMaxSubtreeNodes)
    {
        if (seedObject == null)
        {
            return null;
        }

        using var readerScope = new ReaderScope();
        var sf = seedObject.assetsFile;
        bool isUiPreviewRootWalk = walkUpToCanvas && !walkUpToParticleRoot;
        GameObject? seedGo = seedObject as GameObject
            ?? (sf != null ? TryReadOwnerGameObjectFast(sf, seedObject.m_PathID, readerScope, cacheInFile: !isUiPreviewRootWalk) : null);
        if (seedGo == null)
        {
            return null;
        }

        var rootGo = seedGo;
        var currentTr = MaterializeGameObjectComponentsAndTransform(seedGo, includeAllComponents: false, readerScope, cacheInFile: !isUiPreviewRootWalk);

        if (currentTr != null && (walkUpToCanvas || walkUpToParticleRoot))
        {
            var visitedParents = new HashSet<(SerializedFile?, long)> { (currentTr.assetsFile, currentTr.m_PathID) };
            var visitedTransforms = new HashSet<Transform>(ReferenceEqualityComparer.Instance) { currentTr };
            var walkTr = currentTr;
            GameObject? highestCanvasGo = GameObjectHasClassIdFast(seedGo, ClassIDType.Canvas) ? seedGo : null;
            GameObject? highestParticleGo = GameObjectHasClassIdFast(seedGo, ClassIDType.ParticleSystem) ? seedGo : null;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (walkTr.m_Father == null || walkTr.m_Father.IsNull || walkTr.m_Father.m_FileID != 0)
                {
                    break;
                }

                long fatherPathId = walkTr.m_Father.m_PathID;
                if (!visitedParents.Add((walkTr.assetsFile, fatherPathId)))
                {
                    break;
                }

                var parentTr = MaterializeSingleObject(walkTr.assetsFile, fatherPathId, cacheInFile: false, readerScope.GetOrClone(walkTr.assetsFile)) as Transform;
                if (parentTr == null || !visitedTransforms.Add(parentTr))
                {
                    break;
                }

                var parentGo = TryReadOwnerGameObjectFast(parentTr.assetsFile, parentTr.m_PathID, readerScope, cacheInFile: false);
                if (parentGo == null)
                {
                    break;
                }

                parentGo.m_Transform ??= parentTr;

                if (walkUpToCanvas)
                {
                    if (GameObjectHasClassIdFast(parentGo, ClassIDType.Canvas))
                    {
                        highestCanvasGo = parentGo;
                    }
                    else if (highestCanvasGo != null && parentTr is not RectTransform)
                    {
                        break;
                    }
                }

                if (walkUpToParticleRoot)
                {
                    if (GameObjectHasClassIdFast(parentGo, ClassIDType.ParticleSystem))
                    {
                        highestParticleGo = parentGo;
                    }
                    else
                    {
                        break;
                    }
                }

                walkTr = parentTr;
            }

            if (walkUpToCanvas && highestCanvasGo != null)
            {
                rootGo = highestCanvasGo;
            }
            else if (walkUpToParticleRoot && highestParticleGo != null)
            {
                rootGo = highestParticleGo;
            }
        }

        // UI Canvas preview traverses 100% of descendants ephemerally with a shared FileReader inside
        // UiCanvasPreviewBuilder, so avoid pre-dumping thousands of UI nodes into SerializedFile/LruCache.
        if (isUiPreviewRootWalk)
        {
            MaterializeGameObjectComponentsAndTransform(rootGo, includeAllComponents: false, readerScope, cacheInFile: false);
            return rootGo;
        }

        // BFS materialize ONLY descendants of rootGo using the scoped shared FileReader(s).
        var queue = new Queue<GameObject>();
        var visitedGos = new HashSet<long> { rootGo.m_PathID };
        queue.Enqueue(rootGo);
        int processed = 0;

        while (queue.Count > 0 && processed < maxNodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var go = queue.Dequeue();
            processed++;

            var tr = MaterializeGameObjectComponentsAndTransform(go, includeAllComponents: true, readerScope, cacheInFile: true);
            if (tr?.m_Children == null || tr.m_Children.Length == 0)
            {
                continue;
            }

            var childSf = tr.assetsFile ?? go.assetsFile;
            var childReader = readerScope.GetOrClone(childSf);
            for (int i = 0; i < tr.m_Children.Length; i++)
            {
                var childPtr = tr.m_Children[i];
                if (childPtr == null || childPtr.IsNull || childPtr.m_FileID != 0)
                {
                    continue;
                }

                var childTr = MaterializeSingleObject(childSf, childPtr.m_PathID, cacheInFile: true, childReader) as Transform;
                if (childTr == null)
                {
                    continue;
                }

                var childGo = TryReadOwnerGameObjectFast(childTr.assetsFile, childTr.m_PathID, readerScope, cacheInFile: true);
                if (childGo != null && visitedGos.Add(childGo.m_PathID))
                {
                    childGo.m_Transform ??= childTr;
                    queue.Enqueue(childGo);
                }
            }
        }

        return rootGo;
    }

    /// <summary>
    /// Resolves an external SerializedFile prioritizing the EXACT same directory as <paramref name="sourceFile"/>
    /// so duplicate filenames across base game / DLC / mod tool folders never collide.
    /// Lazily loads only the missing sibling file on demand when present on disk.
    /// </summary>
    public static SerializedFile? ResolveExternalSerializedFileSameDirFirst(
        AssetsManager assetsManager,
        SerializedFile sourceFile,
        FileIdentifier ext,
        ConcurrentDictionary<string, byte>? missingPathsCache,
        Action<string>? beforeLoadFile,
        CancellationToken cancellationToken)
    {
        if (assetsManager == null || sourceFile == null || ext == null)
        {
            return null;
        }

        string? siblingPath = TryComputeStandaloneSiblingPath(sourceFile, ext);
        if (!string.IsNullOrWhiteSpace(siblingPath))
        {
            var exactLoaded = FindLoadedSerializedFileByExactPath(assetsManager, siblingPath, ext.fileName);
            if (exactLoaded != null)
            {
                return exactLoaded;
            }

            if (missingPathsCache == null || !missingPathsCache.ContainsKey(siblingPath))
            {
                if (File.Exists(siblingPath))
                {
                    lock (ExternalLoadGate)
                    {
                        exactLoaded = FindLoadedSerializedFileByExactPath(assetsManager, siblingPath, ext.fileName);
                        if (exactLoaded != null)
                        {
                            return exactLoaded;
                        }

                        try
                        {
                            beforeLoadFile?.Invoke(siblingPath);
                            assetsManager.LoadFilesForPreview(new[] { siblingPath }, cancellationToken, lazyBlockDecompression: assetsManager.LazyLoading);
                        }
                        catch
                        {
                            missingPathsCache?.TryAdd(siblingPath, 1);
                            return null;
                        }
                    }

                    exactLoaded = FindLoadedSerializedFileByExactPath(assetsManager, siblingPath, ext.fileName);
                    if (exactLoaded != null)
                    {
                        return exactLoaded;
                    }
                }
                else
                {
                    missingPathsCache?.TryAdd(siblingPath, 1);
                }
            }

            // A standalone player file referenced a same-directory sibling that does not exist there:
            // never cross-load a same-named file from another unrelated directory (e.g. DLC/Mod Tool).
            return null;
        }

        // Bundle / CAB external reference: prefer same directory if multiple files match fileName.
        string? sourceDir = !string.IsNullOrWhiteSpace(sourceFile.originalPath)
            ? Path.GetDirectoryName(sourceFile.originalPath)
            : null;
        SerializedFile? sameDirMatch = null;
        SerializedFile? anyMatch = null;

        lock (assetsManager.loadLock)
        {
            var list = assetsManager.assetsFileList;
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var cand = list[i];
                    if (cand == null || ReferenceEquals(cand, sourceFile))
                    {
                        continue;
                    }

                    bool nameMatches = (!string.IsNullOrWhiteSpace(ext.fileName)
                            && string.Equals(cand.fileName, ext.fileName, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(ext.pathName)
                            && string.Equals(cand.fileName, Path.GetFileName(ext.pathName), StringComparison.OrdinalIgnoreCase));
                    if (!nameMatches)
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(sourceDir)
                        && !string.IsNullOrWhiteSpace(cand.originalPath)
                        && string.Equals(Path.GetDirectoryName(cand.originalPath), sourceDir, StringComparison.OrdinalIgnoreCase))
                    {
                        sameDirMatch = cand;
                        break;
                    }

                    anyMatch ??= cand;
                }
            }
        }

        if (sameDirMatch != null)
        {
            return sameDirMatch;
        }

        if (anyMatch != null)
        {
            return anyMatch;
        }

        return assetsManager.TryFindSerializedFile(ext.fileName, ext.pathName, out var fallback) ? fallback : null;
    }

    public static SerializedFile? FindLoadedSerializedFileByExactPath(
        AssetsManager assetsManager,
        string? originalPath,
        string? serializedFileName)
    {
        if (assetsManager == null)
        {
            return null;
        }

        lock (assetsManager.loadLock)
        {
            var list = assetsManager.assetsFileList;
            if (list == null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(originalPath))
            {
                SerializedFile? pathOnlyMatch = null;
                for (int i = 0; i < list.Count; i++)
                {
                    var cand = list[i];
                    if (cand == null || string.IsNullOrWhiteSpace(cand.originalPath))
                    {
                        continue;
                    }

                    if (!string.Equals(cand.originalPath, originalPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(serializedFileName)
                        || string.Equals(cand.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        return cand;
                    }

                    pathOnlyMatch ??= cand;
                }

                if (pathOnlyMatch != null)
                {
                    return pathOnlyMatch;
                }
            }
        }

        return null;
    }

    public static string? TryComputeStandaloneSiblingPath(SerializedFile sourceFile, FileIdentifier ext)
    {
        var standard = sourceFile.GetStandaloneExternalPath(ext);
        if (!string.IsNullOrWhiteSpace(standard))
        {
            return standard;
        }

        if (string.IsNullOrWhiteSpace(sourceFile.originalPath)
            || !Path.IsPathFullyQualified(sourceFile.originalPath)
            || !string.Equals(sourceFile.fullName, sourceFile.originalPath, StringComparison.Ordinal))
        {
            return null;
        }

        string? extRaw = !string.IsNullOrWhiteSpace(ext.pathName) ? ext.pathName : ext.fileName;
        if (string.IsNullOrWhiteSpace(extRaw))
        {
            return null;
        }

        if (extRaw.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
            || extRaw.StartsWith("library/", StringComparison.OrdinalIgnoreCase)
            || extRaw.StartsWith("resources/", StringComparison.OrdinalIgnoreCase))
        {
            string trimmedName = Path.GetFileName(extRaw);
            if (!string.IsNullOrWhiteSpace(trimmedName))
            {
                string? dir = Path.GetDirectoryName(sourceFile.originalPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    string candidate = Path.Combine(dir, trimmedName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                    string resourcesCandidate = Path.Combine(dir, "Resources", trimmedName);
                    if (File.Exists(resourcesCandidate))
                    {
                        return resourcesCandidate;
                    }
                }
            }
            return null;
        }

        string candidateName = Path.GetFileName(extRaw);
        if (string.IsNullOrWhiteSpace(candidateName)
            || candidateName is "." or ".."
            || candidateName.IndexOfAny([':', '*', '?']) >= 0)
        {
            return null;
        }

        string? parentDir = Path.GetDirectoryName(sourceFile.originalPath);
        return string.IsNullOrWhiteSpace(parentDir) ? null : Path.Combine(parentDir, candidateName);
    }

    /// <summary>
    /// Scans the raw ObjectInfo table of scene SerializedFile(s) in sub-millisecond time
    /// to discover all root UI Canvases (or RectTransform roots if no Canvas exists).
    /// </summary>
    public static List<UiOrParticleTargetDescriptor> DiscoverUiTargets(
        IReadOnlyList<SerializedFile> sceneFiles,
        CancellationToken cancellationToken)
    {
        var results = new List<UiOrParticleTargetDescriptor>();
        if (sceneFiles == null || sceneFiles.Count == 0)
        {
            return results;
        }

        using var readerScope = new ReaderScope();
        var canvasRoots = new Dictionary<(SerializedFile File, long GoPathId), (long CompPathId, GameObject Go, int ChildCount)>();
        var allCanvasGoIds = new HashSet<(SerializedFile File, long GoPathId)>();
        var candidateCanvases = new List<(SerializedFile File, long CompPathId, GameObject Go)>();

        for (int f = 0; f < sceneFiles.Count; f++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sf = sceneFiles[f];
            if (sf?.m_Objects == null)
            {
                continue;
            }

            int objCount = sf.m_Objects.Count;
            for (int i = 0; i < objCount; i++)
            {
                if ((i & 1023) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var info = sf.m_Objects[i];
                if (info.classID != (int)ClassIDType.Canvas)
                {
                    continue;
                }

                var ownerGo = TryReadOwnerGameObjectFast(sf, info.m_PathID, readerScope, cacheInFile: false);
                if (ownerGo == null)
                {
                    continue;
                }

                MaterializeGameObjectComponentsAndTransform(ownerGo, includeAllComponents: false, readerScope, cacheInFile: false);
                allCanvasGoIds.Add((sf, ownerGo.m_PathID));
                candidateCanvases.Add((sf, info.m_PathID, ownerGo));
            }
        }

        // Deduplicate nested sub-Canvases whose ancestor is already a Canvas in the same scene.
        for (int i = 0; i < candidateCanvases.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (sf, compPathId, go) = candidateCanvases[i];
            if (HasAncestorInSet(go, sf, allCanvasGoIds, readerScope))
            {
                continue;
            }

            var key = (sf, go.m_PathID);
            if (!canvasRoots.ContainsKey(key))
            {
                int childCount = go.m_Transform?.m_Children?.Length ?? 0;
                canvasRoots[key] = (compPathId, go, childCount);
            }
        }

        foreach (var kv in canvasRoots)
        {
            var (sf, goPathId) = kv.Key;
            var (compPathId, go, childCount) = kv.Value;
            string name = string.IsNullOrWhiteSpace(go.m_Name) ? $"Canvas_{goPathId}" : go.m_Name;
            string stateTag = go.m_IsActive ? string.Empty : " [Inactive]";
            string label = childCount > 0
                ? $"{name}{stateTag} ({childCount} direct)"
                : $"{name}{stateTag}";
            int score = (go.m_IsActive ? 100_000 : 0) + childCount * 10;
            results.Add(new UiOrParticleTargetDescriptor(
                Label: label,
                SourceFile: sf,
                GameObjectPathId: goPathId,
                ComponentPathId: compPathId,
                SourceFileKey: BuildSourceFileKey(sf),
                IsActive: go.m_IsActive,
                RichnessScore: score));
        }

        // Fallback: if no Canvas component exists, look for top-most RectTransform roots.
        if (results.Count == 0)
        {
            for (int f = 0; f < sceneFiles.Count && results.Count < 16; f++)
            {
                var sf = sceneFiles[f];
                if (sf?.m_Objects == null)
                {
                    continue;
                }

                var sharedReader = readerScope.GetOrClone(sf);
                int objCount = sf.m_Objects.Count;
                for (int i = 0; i < objCount && results.Count < 16; i++)
                {
                    var info = sf.m_Objects[i];
                    if (info.classID != (int)ClassIDType.RectTransform)
                    {
                        continue;
                    }

                    var rt = MaterializeSingleObject(sf, info.m_PathID, cacheInFile: false, sharedReader) as RectTransform;
                    if (rt == null || (rt.m_Father != null && !rt.m_Father.IsNull))
                    {
                        continue;
                    }

                    var ownerGo = TryReadOwnerGameObjectFast(sf, info.m_PathID, readerScope, cacheInFile: false);
                    if (ownerGo == null)
                    {
                        continue;
                    }

                    string name = string.IsNullOrWhiteSpace(ownerGo.m_Name) ? $"RectTransform_{ownerGo.m_PathID}" : ownerGo.m_Name;
                    results.Add(new UiOrParticleTargetDescriptor(
                        Label: name,
                        SourceFile: sf,
                        GameObjectPathId: ownerGo.m_PathID,
                        ComponentPathId: info.m_PathID,
                        SourceFileKey: BuildSourceFileKey(sf),
                        IsActive: ownerGo.m_IsActive,
                        RichnessScore: (ownerGo.m_IsActive ? 10_000 : 0) + (rt.m_Children?.Length ?? 0)));
                }
            }
        }

        results.Sort(static (a, b) =>
        {
            int cmp = b.RichnessScore.CompareTo(a.RichnessScore);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label);
        });
        return results;
    }

    /// <summary>
    /// Scans the raw ObjectInfo table of scene SerializedFile(s) in sub-millisecond time
    /// to discover all top-most ParticleSystem VFX roots (grouping nested child emitters under their parent VFX).
    /// </summary>
    public static List<UiOrParticleTargetDescriptor> DiscoverParticleTargets(
        IReadOnlyList<SerializedFile> sceneFiles,
        CancellationToken cancellationToken)
    {
        var results = new List<UiOrParticleTargetDescriptor>();
        if (sceneFiles == null || sceneFiles.Count == 0)
        {
            return results;
        }

        using var readerScope = new ReaderScope();
        var psByGo = new Dictionary<(SerializedFile File, long GoPathId), (long CompPathId, GameObject Go)>();
        var psGoSet = new HashSet<(SerializedFile File, long GoPathId)>();

        for (int f = 0; f < sceneFiles.Count; f++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sf = sceneFiles[f];
            if (sf?.m_Objects == null)
            {
                continue;
            }

            int objCount = sf.m_Objects.Count;
            for (int i = 0; i < objCount; i++)
            {
                if ((i & 1023) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var info = sf.m_Objects[i];
                if (info.classID != (int)ClassIDType.ParticleSystem)
                {
                    continue;
                }

                var ownerGo = TryReadOwnerGameObjectFast(sf, info.m_PathID, readerScope, cacheInFile: false);
                if (ownerGo == null)
                {
                    continue;
                }

                MaterializeGameObjectComponentsAndTransform(ownerGo, includeAllComponents: false, readerScope, cacheInFile: false);
                var key = (sf, ownerGo.m_PathID);
                psGoSet.Add(key);
                psByGo.TryAdd(key, (info.m_PathID, ownerGo));
            }
        }

        // Group child ParticleSystems under their highest ancestor that also has a ParticleSystem (or direct parent VFX root).
        var rootEmitterCounts = new Dictionary<(SerializedFile File, long GoPathId), (long CompPathId, GameObject Go, int EmitterCount)>();

        foreach (var kv in psByGo)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (sf, _) = kv.Key;
            var (compPathId, go) = kv.Value;

            GameObject rootGo = go;
            long rootCompPathId = compPathId;
            var tr = go.m_Transform;
            var visited = new HashSet<long>();
            var visitedTransforms = new HashSet<Transform>(ReferenceEqualityComparer.Instance);
            if (tr != null)
            {
                visited.Add(tr.m_PathID);
                visitedTransforms.Add(tr);
                var cur = tr;
                var sharedReader = readerScope.GetOrClone(sf);
                while (true)
                {
                    if (cur.m_Father == null || cur.m_Father.IsNull || cur.m_Father.m_FileID != 0)
                    {
                        break;
                    }

                    if (!visited.Add(cur.m_Father.m_PathID))
                    {
                        break;
                    }

                    var parentTr = MaterializeSingleObject(sf, cur.m_Father.m_PathID, cacheInFile: false, sharedReader) as Transform;
                    if (parentTr == null || !visitedTransforms.Add(parentTr))
                    {
                        break;
                    }

                    var parentGo = TryReadOwnerGameObjectFast(sf, parentTr.m_PathID, readerScope, cacheInFile: false);
                    if (parentGo == null)
                    {
                        break;
                    }

                    if (psByGo.TryGetValue((sf, parentGo.m_PathID), out var parentPs))
                    {
                        rootGo = parentGo;
                        rootCompPathId = parentPs.CompPathId;
                    }

                    cur = parentTr;
                }
            }

            var rootKey = (sf, rootGo.m_PathID);
            if (rootEmitterCounts.TryGetValue(rootKey, out var agg))
            {
                rootEmitterCounts[rootKey] = (agg.CompPathId, agg.Go, agg.EmitterCount + 1);
            }
            else
            {
                rootEmitterCounts[rootKey] = (rootCompPathId, rootGo, 1);
            }
        }

        foreach (var kv in rootEmitterCounts)
        {
            var (sf, goPathId) = kv.Key;
            var (compPathId, go, emitterCount) = kv.Value;
            string name = string.IsNullOrWhiteSpace(go.m_Name) ? $"ParticleSystem_{goPathId}" : go.m_Name;
            string stateTag = go.m_IsActive ? string.Empty : " [Inactive]";
            string label = emitterCount > 1
                ? $"{name}{stateTag} ({emitterCount} emitters)"
                : $"{name}{stateTag}";
            int score = (go.m_IsActive ? 100_000 : 0) + emitterCount * 100;
            results.Add(new UiOrParticleTargetDescriptor(
                Label: label,
                SourceFile: sf,
                GameObjectPathId: goPathId,
                ComponentPathId: compPathId,
                SourceFileKey: BuildSourceFileKey(sf),
                IsActive: go.m_IsActive,
                RichnessScore: score));
        }

        results.Sort(static (a, b) =>
        {
            int cmp = b.RichnessScore.CompareTo(a.RichnessScore);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label);
        });
        return results;
    }

    public static string BuildSourceFileKey(SerializedFile? sf)
    {
        if (sf == null)
        {
            return string.Empty;
        }

        return !string.IsNullOrWhiteSpace(sf.originalPath)
            ? $"{sf.originalPath}|{sf.fileName}"
            : sf.fileName ?? string.Empty;
    }

    private static bool HasAncestorInSet(
        GameObject go,
        SerializedFile sf,
        HashSet<(SerializedFile File, long GoPathId)> set,
        ReaderScope readerScope)
    {
        var tr = go.m_Transform;
        if (tr == null)
        {
            return false;
        }

        var sharedReader = readerScope.GetOrClone(sf);
        var visited = new HashSet<long> { tr.m_PathID };
        var visitedTransforms = new HashSet<Transform>(ReferenceEqualityComparer.Instance) { tr };
        var cur = tr;
        while (true)
        {
            if (cur.m_Father == null || cur.m_Father.IsNull || cur.m_Father.m_FileID != 0)
            {
                return false;
            }

            if (!visited.Add(cur.m_Father.m_PathID))
            {
                return false;
            }

            var parentTr = MaterializeSingleObject(sf, cur.m_Father.m_PathID, cacheInFile: false, sharedReader) as Transform;
            if (parentTr == null || !visitedTransforms.Add(parentTr))
            {
                return false;
            }

            var parentGo = TryReadOwnerGameObjectFast(sf, parentTr.m_PathID, readerScope, cacheInFile: false);
            if (parentGo == null)
            {
                return false;
            }

            if (set.Contains((sf, parentGo.m_PathID)))
            {
                return true;
            }

            cur = parentTr;
        }
    }
}
