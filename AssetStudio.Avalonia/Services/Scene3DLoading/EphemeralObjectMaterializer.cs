#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

/// <summary>
/// Holds only lightweight thread-local cloned <see cref="FileReader"/> handles (~64 KB per open file)
/// against shared read-only <see cref="SerializedFile"/> metadata headers owned by the session or main
/// <see cref="AssetsManager"/>. Never re-parses <see cref="SerializedFile"/> object tables per thread.
/// </summary>
internal sealed class ThreadLocalMeshWorkerContext : IDisposable
{
    private readonly Dictionary<SerializedFile, FileReader> _clonedReaders = new(ReferenceEqualityComparer.Instance);

    public T? TryMaterializeFromSharedFile<T>(
        SerializedFile sf,
        long pathId,
        bool allowCachedObject,
        out bool decodedFromStream)
        where T : AssetStudio.Object
    {
        decodedFromStream = false;
        if (allowCachedObject && sf.TryGetObject(pathId, out var existing))
        {
            return existing as T;
        }

        var reader = sf.reader;
        if (reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
        {
            return null;
        }

        try
        {
            if (!_clonedReaders.TryGetValue(sf, out var localReader))
            {
                localReader = reader.Clone();
                _clonedReaders[sf] = localReader;
            }
            var objectReader = new ObjectReader(localReader, sf, info);
            var created = AssetsManager.CreateObjectFromReader(objectReader) as T;
            if (created != null)
            {
                decodedFromStream = true;
            }
            return created;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        foreach (var reader in _clonedReaders.Values)
        {
            try { reader.Dispose(); } catch { }
        }
        _clonedReaders.Clear();
    }
}

internal sealed class EphemeralObjectMaterializer
{
    private readonly AssetsManager _mainAssetsManager;
    private readonly AssetDiskPathResolver _diskPathResolver;
    private readonly EphemeralBundleStore _bundleStore;
    private readonly Scene3DShaderOutcomeTracker _outcomes;

    public EphemeralObjectMaterializer(
        AssetsManager mainAssetsManager,
        AssetDiskPathResolver diskPathResolver,
        EphemeralBundleStore bundleStore,
        Scene3DShaderOutcomeTracker outcomes)
    {
        _mainAssetsManager = mainAssetsManager;
        _diskPathResolver = diskPathResolver;
        _bundleStore = bundleStore;
        _outcomes = outcomes;
    }

    public static bool ShouldCacheObjectInEphemeralFile(ClassIDType type) => type is not (
        ClassIDType.Texture2D
        or ClassIDType.Cubemap
        or ClassIDType.Texture2DArray
        or ClassIDType.Texture3D
        or ClassIDType.Shader
        or ClassIDType.Mesh
        or ClassIDType.Material);

    public static T? TryGetObjectReadOnly<T>(
        AssetsManager manager,
        string? serializedFileName,
        long pathId,
        ClassIDType expectedClassId,
        string? originalPath = null)
        where T : AssetStudio.Object
    {
        if (string.IsNullOrWhiteSpace(serializedFileName) || pathId == 0)
        {
            return null;
        }

        var sf = FindSerializedFileReadOnly(manager, serializedFileName, pathId, expectedClassId, originalPath);
        if (sf == null)
        {
            return null;
        }

        return TryMaterializeFromSerializedFileReadOnly<T>(sf, pathId);
    }

    public static SerializedFile? FindSerializedFileReadOnly(
        AssetsManager manager,
        string serializedFileName,
        long pathId,
        ClassIDType expectedClassId,
        string? originalPath = null)
    {
        string leaf = AssetDiskPathResolver.ExtractLeafFileName(serializedFileName);
        if (string.IsNullOrEmpty(leaf))
        {
            return null;
        }

        if (manager.TryFindSerializedFile(leaf, originalPath, out var indexedMatch) && indexedMatch != null)
        {
            if (pathId == 0 || EphemeralBundleStore.MatchesObjectInfo(indexedMatch, pathId, expectedClassId))
            {
                return indexedMatch;
            }

            if (!string.IsNullOrEmpty(originalPath))
            {
                return null;
            }
        }

        SerializedFile? matchedByName = indexedMatch;
        string? matchedOriginalPath = !string.IsNullOrWhiteSpace(indexedMatch?.originalPath)
            ? indexedMatch.originalPath
            : null;

        SerializedFile[] list;
        lock (manager.loadLock)
        {
            list = manager.assetsFileList.ToArray();
        }

        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        for (int i = 0; i < list.Length; i++)
        {
            var candidate = list[i];
            if (candidate == null || ReferenceEquals(candidate, indexedMatch))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(originalPath)
                && !string.Equals(
                    string.IsNullOrEmpty(candidate.originalPath) ? candidate.fullName : candidate.originalPath,
                    originalPath,
                    pathComparison))
            {
                continue;
            }

            if (string.Equals(candidate.fileName, leaf, StringComparison.OrdinalIgnoreCase))
            {
                if (pathId == 0 || EphemeralBundleStore.MatchesObjectInfo(candidate, pathId, expectedClassId))
                {
                    return candidate;
                }

                matchedByName ??= candidate;
                if (matchedOriginalPath == null && !string.IsNullOrWhiteSpace(candidate.originalPath))
                {
                    matchedOriginalPath = candidate.originalPath;
                }
            }
        }

        // Sibling serialized file fallback inside the same loaded bundle.
        if (string.IsNullOrEmpty(originalPath) && pathId != 0 && !string.IsNullOrWhiteSpace(matchedOriginalPath))
        {
            for (int i = 0; i < list.Length; i++)
            {
                var sibling = list[i];
                if (sibling == null || ReferenceEquals(sibling, matchedByName))
                {
                    continue;
                }

                if (string.Equals(sibling.originalPath, matchedOriginalPath, pathComparison)
                    && EphemeralBundleStore.MatchesObjectInfo(sibling, pathId, expectedClassId))
                {
                    return sibling;
                }
            }
        }

        return null;
    }

    public static T? TryMaterializeFromSerializedFileReadOnly<T>(SerializedFile sf, long pathId)
        where T : AssetStudio.Object
    {
        if (sf.TryGetObject(pathId, out var existing))
        {
            return existing as T;
        }

        var reader = sf.reader;
        if (reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
        {
            return null;
        }

        try
        {
            using var localReader = reader.Clone();
            var objectReader = new ObjectReader(localReader, sf, info);
            return AssetsManager.CreateObjectFromReader(objectReader) as T;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    public static LightProbes? TryMaterializeLightProbesReadOnly(
        SerializedFile sf,
        long pathId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sf.TryGetObject(pathId, out var existing))
        {
            return existing as LightProbes;
        }

        var reader = sf.reader;
        if (reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
        {
            return null;
        }

        try
        {
            using var localReader = reader.Clone();
            var objectReader = new ObjectReader(localReader, sf, info);
            if (objectReader.type != ClassIDType.LightProbes)
            {
                return null;
            }

            return new LightProbes(objectReader, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    public bool TryResolveShaderInMainReadOnly(Material material, out Shader? shader)
    {
        shader = null;
        if (material.m_Shader == null || material.m_Shader.IsNull || material.assetsFile == null)
        {
            return false;
        }

        if (!material.m_Shader.TryGetAssetsFile(out var shaderFile) || shaderFile == null)
        {
            return false;
        }

        shader = TryMaterializeFromSerializedFileReadOnly<Shader>(shaderFile, material.m_Shader.m_PathID);
        return shader != null;
    }

    public AssetStudio.Object? ResolveHandleReadOnlyFromMain(AssetHandle handle)
    {
        if (handle == null)
        {
            return null;
        }

        if (handle.RealObject != null)
        {
            return handle.RealObject;
        }

        var sf = handle.SourceFile;
        if (sf == null && !string.IsNullOrWhiteSpace(handle.SerializedFileName))
        {
            sf = FindSerializedFileReadOnly(_mainAssetsManager, handle.SerializedFileName, handle.PathID, handle.Type, handle.OriginalPath);
        }

        if (sf == null)
        {
            return null;
        }

        return TryMaterializeFromSerializedFileReadOnly<AssetStudio.Object>(sf, handle.PathID);
    }

    public AssetStudio.Object? ResolveHandleEphemerally(AssetHandle handle)
    {
        if (handle == null || _bundleStore.IsDisposed)
        {
            return null;
        }

        if (handle.RealObject != null)
        {
            return handle.RealObject;
        }

        var sf = handle.SourceFile;
        if (sf == null)
        {
            return null;
        }

        bool cacheInFile = ShouldCacheObjectInEphemeralFile(handle.Type);
        return MaterializeFromEphemeralFile<AssetStudio.Object>(sf, handle.PathID, cacheInFile);
    }

    public T? MaterializeFromEphemeralFile<T>(SerializedFile sf, long pathId, bool cacheInFile)
        where T : AssetStudio.Object
    {
        if (sf.TryGetObject(pathId, out var existing))
        {
            return existing as T;
        }

        var reader = sf.reader;
        if (reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
        {
            return null;
        }

        try
        {
            using var localReader = reader.Clone();
            var objectReader = new ObjectReader(localReader, sf, info);
            var obj = AssetsManager.CreateObjectFromReader(objectReader);
            if (cacheInFile && ShouldCacheObjectInEphemeralFile((ClassIDType)info.classID))
            {
                obj.DetachTemporaryReader();
                sf.AddObject(obj);
            }
            return obj as T;
        }
        catch (Exception ex)
        {
            _outcomes.LogWarningOnce(
                $"{sf.fileName}#{pathId}",
                "ephemeral-read-skipped",
                $"Real shader ephemeral read skipped PathID={pathId} in '{sf.fileName}': {ex.Message}");
            return null;
        }
    }

    public T? ResolvePPtrEphemerally<T>(
        SerializedFile sourceFile,
        PPtr<T> reference,
        ClassIDType expectedClassId,
        bool cacheInFile,
        CancellationToken cancellationToken)
        where T : AssetStudio.Object
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.IsNull)
        {
            return null;
        }

        EphemeralBundleStore.CachedBundleEntry? loadedExternalEntry = null;
        if (reference.m_FileID > 0)
        {
            loadedExternalEntry = _bundleStore.EnsureSpecificExternalLoaded(sourceFile, reference.m_FileID, cancellationToken);
        }

        reference.ResetCache();
        if (reference.TryGetAssetsFile(out var target) && target != null)
        {
            var resolved = MaterializeFromEphemeralFile<T>(target, reference.m_PathID, cacheInFile);
            if (resolved != null
                || reference.m_FileID == 0
                || (reference.m_FileID > 0 && sourceFile.m_Externals != null && reference.m_FileID <= sourceFile.m_Externals.Count
                    && sourceFile.GetStandaloneExternalPath(sourceFile.m_Externals[reference.m_FileID - 1]) != null))
            {
                return resolved;
            }
        }

        // If the target bundle had multiple SerializedFiles, locate the exact SerializedFile
        // containing reference.m_PathID inside that opened bundle entry.
        if (loadedExternalEntry != null)
        {
            var fallbackSf = EphemeralBundleStore.TryFindSerializedFileInEntry(
                loadedExternalEntry,
                null,
                reference.m_PathID,
                expectedClassId);
            if (fallbackSf != null)
            {
                return MaterializeFromEphemeralFile<T>(fallbackSf, reference.m_PathID, cacheInFile);
            }
        }

        return null;
    }

    public T? TryLoadObjectEphemerally<T>(
        string? serializedFileName,
        long pathId,
        ClassIDType expectedClassId,
        CancellationToken cancellationToken,
        string? preferredDiskPath = null)
        where T : AssetStudio.Object
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_bundleStore.IsDisposed || pathId == 0)
        {
            return null;
        }

        string leafName = AssetDiskPathResolver.ExtractLeafFileName(serializedFileName);
        var sf = _bundleStore.TryFindSerializedFile(leafName, pathId, expectedClassId, preferredDiskPath);
        if (sf == null)
        {
            string? diskPath = preferredDiskPath ?? _diskPathResolver.ResolveDiskPathForSerializedFileName(serializedFileName);
            if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath))
            {
                return null;
            }

            var entry = _bundleStore.EnsureDiskFileLoaded(diskPath, cancellationToken);
            if (entry != null)
            {
                sf = EphemeralBundleStore.TryFindSerializedFileInEntry(
                    entry,
                    leafName,
                    pathId,
                    expectedClassId,
                    requireFileName: preferredDiskPath != null);
            }
        }

        if (sf == null)
        {
            return null;
        }

        bool cacheInFile = ShouldCacheObjectInEphemeralFile(expectedClassId)
            && !typeof(Texture).IsAssignableFrom(typeof(T))
            && typeof(T) != typeof(Shader)
            && typeof(T) != typeof(Mesh)
            && typeof(T) != typeof(Material);
        return MaterializeFromEphemeralFile<T>(sf, pathId, cacheInFile);
    }

    public bool TryExtractRendererMaterialRefReadOnly(
        GameObject go,
        int materialSlot,
        out SerializedFile rendererFile,
        out PPtr<Material> materialRef) =>
        TryExtractRendererMaterialRefCore(
            go,
            materialSlot,
            ephemeral: false,
            CancellationToken.None,
            out rendererFile,
            out materialRef);

    public bool TryExtractRendererMaterialRefEphemeral(
        GameObject go,
        int materialSlot,
        CancellationToken cancellationToken,
        out SerializedFile rendererFile,
        out PPtr<Material> materialRef) =>
        TryExtractRendererMaterialRefCore(
            go,
            materialSlot,
            ephemeral: true,
            cancellationToken,
            out rendererFile,
            out materialRef);

    private bool TryExtractRendererMaterialRefCore(
        GameObject go,
        int materialSlot,
        bool ephemeral,
        CancellationToken cancellationToken,
        out SerializedFile rendererFile,
        out PPtr<Material> materialRef)
    {
        rendererFile = null!;
        materialRef = null!;
        var sf = go.assetsFile;
        if (sf == null || go.m_Components == null || go.m_Components.Length == 0)
        {
            return false;
        }

        Renderer? renderer = (Renderer?)go.m_MeshRenderer ?? go.m_SkinnedMeshRenderer;
        if (renderer == null)
        {
            for (int i = 0; i < go.m_Components.Length; i++)
            {
                if (ephemeral)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var compPtr = go.m_Components[i];
                if (compPtr == null || compPtr.IsNull)
                {
                    continue;
                }

                SerializedFile? compFile = ResolveComponentSerializedFile(sf, compPtr, ephemeral, cancellationToken);
                if (compFile == null || compFile.ObjectInfoDic == null)
                {
                    continue;
                }

                if (!compFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var info) || info == null)
                {
                    continue;
                }

                if (info.classID == (int)ClassIDType.Terrain)
                {
                    var terrain = ephemeral
                        ? MaterializeFromEphemeralFile<Terrain>(compFile, compPtr.m_PathID, cacheInFile: false)
                        : TryMaterializeFromSerializedFileReadOnly<Terrain>(compFile, compPtr.m_PathID);
                    if (TrySelectTerrainMaterial(terrain, out rendererFile, out materialRef))
                    {
                        return true;
                    }
                    continue;
                }

                if (info.classID != (int)ClassIDType.MeshRenderer
                    && info.classID != (int)ClassIDType.SkinnedMeshRenderer)
                {
                    continue;
                }

                renderer = ephemeral
                    ? MaterializeFromEphemeralFile<Renderer>(compFile, compPtr.m_PathID, cacheInFile: false)
                    : TryMaterializeFromSerializedFileReadOnly<Renderer>(compFile, compPtr.m_PathID);
                if (renderer != null)
                {
                    break;
                }
            }
        }

        return TrySelectRendererMaterialSlot(renderer, materialSlot, out rendererFile, out materialRef);
    }

    private SerializedFile? ResolveComponentSerializedFile(
        SerializedFile ownerFile,
        PPtr<Component> compPtr,
        bool ephemeral,
        CancellationToken cancellationToken)
    {
        if (compPtr.m_FileID == 0)
        {
            return ownerFile;
        }

        if (!ephemeral)
        {
            return compPtr.TryGetAssetsFile(out var extFile) ? extFile : null;
        }

        var extEntry = _bundleStore.EnsureSpecificExternalLoaded(ownerFile, compPtr.m_FileID, cancellationToken);
        compPtr.ResetCache();
        if (compPtr.TryGetAssetsFile(out var compFile) && compFile != null)
        {
            return compFile;
        }

        return extEntry != null
            ? EphemeralBundleStore.TryFindSerializedFileInEntry(extEntry, null, compPtr.m_PathID, ClassIDType.UnknownType)
            : null;
    }

    public static bool TrySelectRendererMaterialSlot(
        Renderer? renderer,
        int materialSlot,
        out SerializedFile rendererFile,
        out PPtr<Material> materialRef)
    {
        rendererFile = null!;
        materialRef = null!;
        var materials = renderer?.m_Materials;
        if (renderer?.assetsFile == null || materials == null || materials.Length == 0)
        {
            return false;
        }

        int effectiveSlot = renderer.GetMaterialSlotForSubMesh(materialSlot);
        if (effectiveSlot < 0 || effectiveSlot >= materials.Length)
        {
            effectiveSlot = 0;
        }

        var selected = materials[effectiveSlot];
        if (selected == null || selected.IsNull)
        {
            selected = null;
            for (int i = 0; i < materials.Length; i++)
            {
                var candidate = materials[i];
                if (candidate != null && !candidate.IsNull)
                {
                    selected = candidate;
                    break;
                }
            }

            if (selected == null)
            {
                return false;
            }
        }

        rendererFile = renderer.assetsFile;
        materialRef = selected;
        return true;
    }

    private static bool TrySelectTerrainMaterial(
        Terrain? terrain,
        out SerializedFile rendererFile,
        out PPtr<Material> materialRef)
    {
        rendererFile = null!;
        materialRef = null!;
        if (terrain?.assetsFile == null
            || terrain.m_MaterialTemplate == null
            || terrain.m_MaterialTemplate.IsNull)
        {
            return false;
        }

        rendererFile = terrain.assetsFile;
        materialRef = terrain.m_MaterialTemplate;
        return true;
    }
}
