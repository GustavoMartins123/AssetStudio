#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Isolated, disposable single-file/single-bundle reader designed for memory-less Scene 3D preview streaming.
/// Never touches the main <see cref="AssetsManager"/> collections: opens one physical file at a time using
/// either <c>serializedFilesOnly</c> partial block reading (zero .resS I/O for hierarchy/materials) or
/// <see cref="UnityFsBlockStream"/> block-on-demand decompression (~1 MiB pooled LRU window for meshes/textures),
/// materializes ONLY the requested PathIDs, and releases 100% of streams, handles, and Unity objects on Dispose.
/// </summary>
public sealed class Scene3DEphemeralBundleScope : IDisposable
{
    private readonly AssetsManager _localManager;
    private readonly List<SerializedFile> _serializedFiles;
    private readonly Dictionary<SerializedFile, int> _fileOrderByFile;
    private readonly Dictionary<string, SerializedFile> _byFileName;
    private readonly Dictionary<SerializedFile, FileReader> _clonedReaders;
    private readonly List<UnityFsBlockStream> _lazyBlockStreams;
    private bool _disposed;

    internal Scene3DEphemeralBundleScope(
        string diskPath,
        AssetsManager localManager,
        List<SerializedFile> serializedFiles,
        List<UnityFsBlockStream> lazyBlockStreams)
    {
        DiskPath = diskPath;
        _localManager = localManager;
        _serializedFiles = serializedFiles;
        _fileOrderByFile = new Dictionary<SerializedFile, int>(serializedFiles.Count, ReferenceEqualityComparer.Instance);
        _lazyBlockStreams = lazyBlockStreams;
        _byFileName = new Dictionary<string, SerializedFile>(serializedFiles.Count, StringComparer.OrdinalIgnoreCase);
        _clonedReaders = new Dictionary<SerializedFile, FileReader>(serializedFiles.Count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < serializedFiles.Count; i++)
        {
            var sf = serializedFiles[i];
            _fileOrderByFile[sf] = i;
            if (!string.IsNullOrWhiteSpace(sf.fileName))
            {
                _byFileName.TryAdd(sf.fileName, sf);
                var normalized = AssetIndexArena.NormalizeSerializedFileName(sf.fileName);
                if (!string.IsNullOrWhiteSpace(normalized))
                {
                    _byFileName.TryAdd(normalized, sf);
                }
            }
        }
    }

    public string DiskPath { get; }
    public IReadOnlyList<SerializedFile> SerializedFiles => _serializedFiles;
    public bool UsedLazyBlockDecompression => _lazyBlockStreams.Count > 0;

    public long LazyDecompressedBlockReadCount
    {
        get
        {
            long sum = 0;
            for (int i = 0; i < _lazyBlockStreams.Count; i++)
            {
                sum += _lazyBlockStreams[i].DecompressedBlockReadCount;
            }
            return sum;
        }
    }

    public long TotalLazyDecompressedBytes
    {
        get
        {
            long sum = 0;
            for (int i = 0; i < _lazyBlockStreams.Count; i++)
            {
                sum += _lazyBlockStreams[i].TotalDecompressedBytes;
            }
            return sum;
        }
    }

    public SerializedFile? FindSerializedFile(string? serializedFileName)
    {
        if (_disposed || _serializedFiles.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(serializedFileName))
        {
            if (_byFileName.TryGetValue(serializedFileName, out var exact))
            {
                return exact;
            }

            var normalized = AssetIndexArena.NormalizeSerializedFileName(serializedFileName);
            if (!string.IsNullOrWhiteSpace(normalized)
                && _byFileName.TryGetValue(normalized, out var normalizedMatch))
            {
                return normalizedMatch;
            }
        }

        if (_serializedFiles.Count == 1)
        {
            return _serializedFiles[0];
        }

        return null;
    }

    /// <summary>
    /// Resolves an allocation-free physical sort key <c>(fileOrder, byteStart)</c> for an object
    /// inside this bundle scope so batch reads can be ordered monotonically forward, avoiding
    /// backward seeks and LRU cache thrashing in <see cref="UnityFsBlockStream"/>.
    /// </summary>
    public bool TryGetObjectSortKey(string? serializedFileName, long pathId, out int fileOrder, out long byteStart)
    {
        fileOrder = int.MaxValue;
        byteStart = long.MaxValue;
        if (_disposed || pathId == 0)
        {
            return false;
        }

        var sf = FindSerializedFile(serializedFileName);
        if (sf == null || !sf.TryGetObjectMetadata(pathId, out byteStart, out _, out _, out _))
        {
            return false;
        }

        fileOrder = _fileOrderByFile.TryGetValue(sf, out int order) ? order : int.MaxValue;
        return true;
    }

    /// <summary>
    /// Materializes a single Unity object by <paramref name="pathId"/> without loading or retaining any
    /// unrelated objects in the bundle. When <paramref name="cacheInSerializedFile"/> is false, the object
    /// is not stored in <see cref="SerializedFile.Objects"/> so GC can reclaim it immediately after use.
    /// </summary>
    public AssetStudio.Object? MaterializeObject(string? serializedFileName, long pathId, bool cacheInSerializedFile = false)
        => MaterializeObjectCore(serializedFileName, pathId, cacheInSerializedFile, requiredType: null);

    public T? MaterializeObject<T>(string? serializedFileName, long pathId, bool cacheInSerializedFile = false)
        where T : AssetStudio.Object
        => MaterializeObjectCore(serializedFileName, pathId, cacheInSerializedFile, typeof(T)) as T;

    private AssetStudio.Object? MaterializeObjectCore(
        string? serializedFileName,
        long pathId,
        bool cacheInSerializedFile,
        Type? requiredType)
    {
        if (_disposed || pathId == 0)
        {
            return null;
        }

        var sf = FindSerializedFile(serializedFileName);
        if (sf != null)
        {
            var obj = MaterializeObjectFromFile(sf, pathId, cacheInSerializedFile, requiredType);
            if (obj != null)
            {
                return obj;
            }
        }

        // Fallback across sibling serialized files inside the same bundle when fileName differs,
        // is omitted, or has a same-PathID object of a different Unity class.
        for (int i = 0; i < _serializedFiles.Count; i++)
        {
            var candidate = _serializedFiles[i];
            if (ReferenceEquals(candidate, sf))
            {
                continue;
            }

            var obj = MaterializeObjectFromFile(candidate, pathId, cacheInSerializedFile, requiredType);
            if (obj != null)
            {
                return obj;
            }
        }

        return null;
    }

    internal static bool IsClassIdCompatibleWithType(ClassIDType classId, Type targetType)
    {
        if (targetType == typeof(AssetStudio.Object))
        {
            return true;
        }

        Type runtimeType = classId switch
        {
            ClassIDType.Animation => typeof(Animation),
            ClassIDType.AnimationClip => typeof(AnimationClip),
            ClassIDType.Animator => typeof(Animator),
            ClassIDType.AnimatorController => typeof(AnimatorController),
            ClassIDType.AnimatorOverrideController => typeof(AnimatorOverrideController),
            ClassIDType.AssetBundle => typeof(AssetBundle),
            ClassIDType.AudioClip => typeof(AudioClip),
            ClassIDType.Avatar => typeof(Avatar),
            ClassIDType.BuildSettings => typeof(BuildSettings),
            ClassIDType.Camera => typeof(Camera),
            ClassIDType.Font => typeof(Font),
            ClassIDType.GameObject => typeof(GameObject),
            ClassIDType.Light => typeof(Light),
            ClassIDType.LightmapSettings => typeof(LightmapSettings),
            ClassIDType.LightProbes => typeof(LightProbes),
            ClassIDType.LightProbeProxyVolume => typeof(LightProbeProxyVolume),
            ClassIDType.LODGroup => typeof(LODGroup),
            ClassIDType.Material => typeof(Material),
            ClassIDType.Mesh => typeof(Mesh),
            ClassIDType.MeshFilter => typeof(MeshFilter),
            ClassIDType.MeshRenderer => typeof(MeshRenderer),
            ClassIDType.MonoBehaviour => typeof(MonoBehaviour),
            ClassIDType.MonoScript => typeof(MonoScript),
            ClassIDType.MovieTexture => typeof(MovieTexture),
            ClassIDType.PlayerSettings => typeof(PlayerSettings),
            ClassIDType.RectTransform => typeof(RectTransform),
            ClassIDType.ReflectionProbe => typeof(ReflectionProbe),
            ClassIDType.RenderSettings => typeof(RenderSettings),
            ClassIDType.Shader => typeof(Shader),
            ClassIDType.SkinnedMeshRenderer => typeof(SkinnedMeshRenderer),
            ClassIDType.Sprite => typeof(Sprite),
            ClassIDType.SpriteAtlas => typeof(SpriteAtlas),
            ClassIDType.Terrain => typeof(Terrain),
            ClassIDType.TerrainData => typeof(TerrainData),
            ClassIDType.TerrainLayer => typeof(TerrainLayer),
            ClassIDType.TextAsset => typeof(TextAsset),
            ClassIDType.Texture2D => typeof(Texture2D),
            ClassIDType.Texture2DArray => typeof(Texture2DArray),
            ClassIDType.Cubemap => typeof(Cubemap),
            ClassIDType.Transform => typeof(Transform),
            ClassIDType.VideoClip => typeof(VideoClip),
            ClassIDType.VideoPlayer => typeof(VideoPlayer),
            ClassIDType.ResourceManager => typeof(ResourceManager),
            _ => typeof(AssetStudio.Object)
        };

        return targetType.IsAssignableFrom(runtimeType);
    }

    public void MaterializeTypes(
        SerializedFile sf,
        HashSet<ClassIDType> types,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || sf == null || types == null || types.Count == 0)
        {
            return;
        }

        SceneHierarchyBuilderService.MaterializeSceneHierarchyObjectsFast(
            _localManager,
            sf,
            types,
            cancellationToken);
    }

    private AssetStudio.Object? MaterializeObjectFromFile(
        SerializedFile sf,
        long pathId,
        bool cacheInSerializedFile,
        Type? requiredType = null)
    {
        if (sf.TryGetObject(pathId, out var existing) && existing != null)
        {
            if (requiredType == null || requiredType.IsInstanceOfType(existing))
            {
                return existing;
            }
            return null;
        }

        if (sf.reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
        {
            return null;
        }

        if (requiredType != null && !IsClassIdCompatibleWithType((ClassIDType)info.classID, requiredType))
        {
            return null;
        }

        try
        {
            var localReader = GetOrCreateClonedReader(sf);
            var objectReader = new ObjectReader(localReader, sf, info);
            var obj = AssetsManager.CreateObjectFromReader(objectReader);
            if (cacheInSerializedFile)
            {
                sf.AddObject(obj);
            }
            if (requiredType != null && !requiredType.IsInstanceOfType(obj))
            {
                return null;
            }
            return obj;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Ephemeral bundle read skipped PathID={pathId} in '{sf.fileName}': {ex.Message}");
            return null;
        }
    }

    private FileReader GetOrCreateClonedReader(SerializedFile sf)
    {
        if (!_clonedReaders.TryGetValue(sf, out var cloned))
        {
            cloned = sf.reader.Clone();
            _clonedReaders[sf] = cloned;
        }
        return cloned;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        foreach (var reader in _clonedReaders.Values)
        {
            try { reader.Dispose(); } catch { }
        }
        _clonedReaders.Clear();
        _byFileName.Clear();
        _serializedFiles.Clear();
        _lazyBlockStreams.Clear();

        try
        {
            _localManager.Clear(resetSharedState: false);
        }
        catch
        {
            // Best-effort cleanup of isolated scope
        }
    }
}

public static class Scene3DEphemeralBundleReader
{
    public const long DefaultNonLazyLowMemoryThresholdBytes = 16L * 1024 * 1024; // 16 MiB temp-file spill for LZMA/non-seekable bundles

    /// <summary>
    /// Opens a single physical Unity file (bundle, serialized file, split0, gzip, brotli, webfile)
    /// into an isolated <see cref="Scene3DEphemeralBundleScope"/> that leaves the shared
    /// <see cref="AssetsManager"/> untouched and releases all RAM/handles upon disposal.
    /// </summary>
    public static Scene3DEphemeralBundleScope? Open(
        string diskPath,
        string? projectRoot = null,
        string? specifyUnityVersion = null,
        TypeTreeStore? externalTypeTreeStore = null,
        bool serializedFilesOnly = false,
        bool lazyBlockDecompression = true,
        long nonLazyLowMemoryThresholdBytes = DefaultNonLazyLowMemoryThresholdBytes,
        bool lazyFallbackWhenPartialSkipped = true)
    {
        if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath))
        {
            return null;
        }

        var localManager = new AssetsManager
        {
            LazyLoading = false,
            AutoLoadExternalDependencies = false,
            AutoLoadCatalogDependencies = false,
            InstanceLogger = new DummyLogger(),
            ProjectRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : Path.GetDirectoryName(Path.GetFullPath(diskPath)),
            SpecifyUnityVersion = specifyUnityVersion ?? string.Empty
        };

        var serializedFiles = new List<SerializedFile>(2);
        var lazyBlockStreams = new List<UnityFsBlockStream>(1);

        try
        {
            // Split files (.split0) or special wrappers delegate cleanly to the isolated disposable manager.
            if (diskPath.EndsWith(".split0", StringComparison.OrdinalIgnoreCase))
            {
                localManager.LazyLoading = true;
                localManager.LoadFilesForPreview(diskPath);
                CollectFilesFromLocalManager(localManager, serializedFiles, externalTypeTreeStore, specifyUnityVersion);
                return new Scene3DEphemeralBundleScope(diskPath, localManager, serializedFiles, lazyBlockStreams);
            }

            var reader = new FileReader(diskPath);
            switch (reader.FileType)
            {
                case FileType.BundleFile:
                    try
                    {
                        LoadBundleIntoScope(
                            reader,
                            diskPath,
                            localManager,
                            serializedFiles,
                            lazyBlockStreams,
                            externalTypeTreeStore,
                            specifyUnityVersion,
                            serializedFilesOnly,
                            lazyBlockDecompression,
                            nonLazyLowMemoryThresholdBytes,
                            lazyFallbackWhenPartialSkipped);
                    }
                    finally
                    {
                        reader.Dispose();
                    }
                    break;

                case FileType.AssetsFile:
                    try
                    {
                        var sf = new SerializedFile(reader, localManager);
                        sf.originalPath = diskPath;
                        ApplyStrippedVersionFallback(sf, bundleUnityRevision: null, specifyUnityVersion);
                        ResolveExternalTypeTreesIfNeeded(sf, externalTypeTreeStore);
                        localManager.assetsFileList.Add(sf);
                        serializedFiles.Add(sf);
                    }
                    catch
                    {
                        reader.Dispose();
                        throw;
                    }
                    break;

                case FileType.WebFile:
                case FileType.GZipFile:
                case FileType.BrotliFile:
                case FileType.ZipFile:
                    reader.Dispose();
                    localManager.LazyLoading = true;
                    localManager.LoadFilesForPreview(diskPath);
                    CollectFilesFromLocalManager(localManager, serializedFiles, externalTypeTreeStore, specifyUnityVersion);
                    break;

                default:
                    reader.Dispose();
                    localManager.Clear(resetSharedState: false);
                    return null;
            }

            if (serializedFiles.Count == 0)
            {
                localManager.Clear(resetSharedState: false);
                return null;
            }

            return new Scene3DEphemeralBundleScope(diskPath, localManager, serializedFiles, lazyBlockStreams);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Ephemeral bundle open failed for '{Path.GetFileName(diskPath)}': {ex.Message}");
            try { localManager.Clear(resetSharedState: false); } catch { }
            return null;
        }
    }

    private static void LoadBundleIntoScope(
        FileReader reader,
        string originalPath,
        AssetsManager localManager,
        List<SerializedFile> serializedFiles,
        List<UnityFsBlockStream> lazyBlockStreams,
        TypeTreeStore? externalTypeTreeStore,
        string? specifyUnityVersion,
        bool serializedFilesOnly,
        bool lazyBlockDecompression,
        long nonLazyLowMemoryThresholdBytes,
        bool lazyFallbackWhenPartialSkipped)
    {
        bool effectiveLazyBlockDecompression = serializedFilesOnly
            ? (lazyBlockDecompression || lazyFallbackWhenPartialSkipped)
            : lazyBlockDecompression;
        var bundleFile = new BundleFile(
            reader,
            decompressionCache: null,
            allowParallelDecompression: false,
            lowMemoryThresholdOverride: nonLazyLowMemoryThresholdBytes,
            serializedFilesOnly: serializedFilesOnly,
            lazyBlockDecompression: effectiveLazyBlockDecompression);

        if (TypeTreeStore.IsTypeTreeArchive(bundleFile))
        {
            bundleFile.Dispose();
            return;
        }

        if (bundleFile.BlocksStream != null)
        {
            localManager.bundleStreams.Add(bundleFile.BlocksStream);
            if (bundleFile.BlocksStream is UnityFsBlockStream lazyStream)
            {
                lazyBlockStreams.Add(lazyStream);
            }
        }

        var baseDir = Path.GetDirectoryName(originalPath) ?? string.Empty;
        var seenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < serializedFiles.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(serializedFiles[i].fileName))
            {
                seenFileNames.Add(serializedFiles[i].fileName);
            }
        }

        for (int i = 0; i < bundleFile.fileList.Length; i++)
        {
            var entry = bundleFile.fileList[i];
            if (entry == null)
            {
                continue;
            }

            var entryName = entry.fileName ?? entry.path ?? string.Empty;
            if (serializedFilesOnly && IsKnownResourceFileName(entryName))
            {
                entry.stream.Dispose();
                continue;
            }

            var dummyPath = BuildSafeEntryPath(baseDir, entry.path);
            FileReader subReader;
            try
            {
                subReader = new FileReader(dummyPath, entry.stream);
            }
            catch
            {
                entry.stream.Dispose();
                continue;
            }

            if (subReader.FileType == FileType.AssetsFile)
            {
                if (!seenFileNames.Add(subReader.FileName))
                {
                    subReader.Dispose();
                    continue;
                }

                try
                {
                    var sf = new SerializedFile(subReader, localManager);
                    sf.originalPath = originalPath;
                    ApplyStrippedVersionFallback(sf, bundleFile.m_Header.unityRevision, specifyUnityVersion);
                    ResolveExternalTypeTreesIfNeeded(sf, externalTypeTreeStore);
                    localManager.assetsFileList.Add(sf);
                    serializedFiles.Add(sf);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Ephemeral bundle skipped assets entry '{entryName}' in '{Path.GetFileName(originalPath)}': {ex.Message}");
                    subReader.Dispose();
                }
            }
            else if (serializedFilesOnly)
            {
                subReader.Dispose();
            }
            else
            {
                localManager.RegisterResourceFileReader(subReader, entry.fileName, entry.path, subReader.FullPath);
            }
        }

        foreach (var segment in BundleFile.FindFollowingSegments(reader.BaseStream, bundleFile))
        {
            using var segReader = BundleFile.OpenSegmentReader(reader, segment);
            if (segReader.FileType != FileType.BundleFile)
            {
                continue;
            }

            LoadBundleIntoScope(
                segReader,
                originalPath,
                localManager,
                serializedFiles,
                lazyBlockStreams,
                externalTypeTreeStore,
                specifyUnityVersion,
                serializedFilesOnly,
                lazyBlockDecompression,
                nonLazyLowMemoryThresholdBytes,
                lazyFallbackWhenPartialSkipped);
        }
    }

    private static void CollectFilesFromLocalManager(
        AssetsManager localManager,
        List<SerializedFile> destination,
        TypeTreeStore? externalTypeTreeStore,
        string? specifyUnityVersion)
    {
        for (int i = 0; i < localManager.assetsFileList.Count; i++)
        {
            var sf = localManager.assetsFileList[i];
            if (sf == null) continue;
            ApplyStrippedVersionFallback(sf, bundleUnityRevision: null, specifyUnityVersion);
            ResolveExternalTypeTreesIfNeeded(sf, externalTypeTreeStore);
            destination.Add(sf);
        }
    }

    private static void ApplyStrippedVersionFallback(SerializedFile sf, string? bundleUnityRevision, string? specifyUnityVersion)
    {
        if (sf.header.m_Version < SerializedFileFormatVersion.Unknown_7 || sf.IsVersionStripped)
        {
            if (!string.IsNullOrWhiteSpace(bundleUnityRevision))
            {
                sf.SetVersion(bundleUnityRevision);
            }
            else if (!string.IsNullOrWhiteSpace(specifyUnityVersion))
            {
                sf.SetVersion(specifyUnityVersion);
            }
        }
    }

    private static void ResolveExternalTypeTreesIfNeeded(SerializedFile sf, TypeTreeStore? store)
    {
        if (store != null && store.Count > 0 && sf.ExternalTypeTreeCount > 0)
        {
            sf.ResolveExternalTypeTrees(store);
        }
    }

    private static bool IsKnownResourceFileName(string? name)
    {
        return !string.IsNullOrEmpty(name)
            && (name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildSafeEntryPath(string baseDir, string? entryPath)
    {
        var parts = (entryPath ?? string.Empty).Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var safe = new List<string>(parts.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p != "." && p != ".." && !p.Contains(':'))
            {
                safe.Add(p);
            }
        }

        if (safe.Count == 0)
        {
            return Path.Combine(baseDir, "unnamed");
        }

        return Path.Combine(baseDir, Path.Combine(safe.ToArray()));
    }
}
