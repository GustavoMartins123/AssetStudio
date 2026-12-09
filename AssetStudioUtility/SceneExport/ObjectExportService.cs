using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio;

public readonly record struct ExportObjectReference(SerializedFile File, long PathID)
{
    internal Object Resolve(AssetsManager manager)
    {
        var asset = manager.LazyLoading
            ? manager.ResolveHandle(manager.ProjectIndex.GetHandle(File, PathID))
            : File.TryGetObject(PathID, out var loaded) ? loaded : null;
        return asset ?? throw new InvalidDataException($"Cannot read '{File.fileName}' PathID {PathID}.");
    }
}

public sealed class ObjectExportOptions
{
    public string? Assemblies { get; init; }
    public IReadOnlyList<ExportObjectReference> Roots { get; init; } = [];
    public IReadOnlyList<ExportObjectReference> Clips { get; init; } = [];
    public IReadOnlyList<ExportObjectReference> Materials { get; init; } = [];
    public IReadOnlyList<ExportObjectReference> Textures { get; init; } = [];
    public IReadOnlyList<SerializedFile> Dependencies { get; init; } = [];
}

public static class ObjectExportService
{
    public static bool IsModel(string mode) => mode is "merge-glb" or "split-glb";
    public static bool IsHierarchy(string mode) => IsModel(mode) || mode is "scene-glb" or "prefab" or "unitypackage";

    public static IReadOnlyList<string> ModesFor(ClassIDType type) => type switch
    {
        ClassIDType.GameObject => ["scene-glb", "merge-glb", "split-glb", "prefab", "unitypackage", "raw", "dump"],
        ClassIDType.Texture2D => ["mipmaps", "exr", "tiff", "raw", "dump"],
        ClassIDType.SpriteAtlas => ["atlas", "raw", "dump"],
        _ => ["raw", "dump"]
    };

    public static void Export(AssetsManager manager, ExportObjectReference primary, string mode,
        string destination, ObjectExportOptions options, CancellationToken token = default)
    {
        var type = ClassIDTypeHelper.FromClassId(primary.File.ObjectInfoDic[primary.PathID].classID);
        if (!ModesFor(type).Contains(mode))
            throw new InvalidDataException($"Cannot export {type} as {mode}.");
        if ((!IsModel(mode) && (options.Roots.Count + options.Clips.Count > 0))
            || (!IsHierarchy(mode) && options.Materials.Count + options.Textures.Count + options.Dependencies.Count > 0)
            || (mode != "dump" && options.Assemblies != null))
            throw new InvalidDataException($"Invalid options for {mode}.");
        var selected = options.Roots.Concat(options.Clips).Concat(options.Materials).Concat(options.Textures);
        if (selected.Append(primary).GroupBy(r => r).Any(g => g.Count() > 1)
            || options.Dependencies.Distinct().Count() != options.Dependencies.Count)
            throw new InvalidDataException("The selection contains a duplicate asset or dependency.");

        using var suspension = manager.LruCache.SuspendEviction();
        WriteDirectory(destination, token, directory => ExportTo(manager, primary, mode, directory, options, token));
    }

    public static void ExtractBundle(string input, string destination, CancellationToken token = default) =>
        WriteDirectory(destination, token, directory =>
        {
            if (BundleExtractor.ExtractSingleFile(input, directory, requireAllEntries: true, cancellationToken: token) == 0)
                throw new InvalidDataException("No bundle entries were extracted.");
        });

    private static void ExportTo(AssetsManager manager, ExportObjectReference primary, string mode,
        string directory, ObjectExportOptions options, CancellationToken token)
    {
        if (mode == "raw")
        {
            var source = primary.File;
            using var stream = File.Create(Path.Combine(directory, "object.bin"));
            source.WriteRawObject(source.ObjectInfoDic[primary.PathID], stream, token);
            return;
        }
        var asset = primary.Resolve(manager);
        token.ThrowIfCancellationRequested();
        switch (mode)
        {
            case "dump":
                AssemblyLoader? loader = null;
                if (options.Assemblies != null)
                {
                    if (!Directory.Exists(options.Assemblies)) throw new DirectoryNotFoundException(options.Assemblies);
                    loader = new AssemblyLoader();
                    loader.Load(options.Assemblies);
                }
                AssetExportHelper.WriteTextExport(Path.Combine(directory, "object.txt"), AssetExportHelper.DumpAsset(asset, loader));
                break;
            case "mipmaps" when asset is Texture2D texture:
                var chain = TextureMipmapService.ExportMipChain(texture, directory, ct: token);
                int levels = texture.m_MipCount > 0 ? texture.m_MipCount : chain.TotalMipLevels;
                if (chain.ExportedMipLevels == 0 || chain.ExportedMipLevels != levels)
                    throw new InvalidDataException($"Exported {chain.ExportedMipLevels} of {levels} mip levels.");
                break;
            case "exr" or "tiff" when asset is Texture2D hdr:
                if (!HdrTextureExporter.IsHdrFormat(hdr.m_TextureFormat))
                    throw new InvalidDataException($"Expected an HDR texture, found {hdr.m_TextureFormat}.");
                var result = mode == "exr"
                    ? HdrTextureExporter.ExportTextureToExr(hdr, Path.Combine(directory, "texture.exr"), ExrPixelFormat.Float32)
                    : HdrTextureExporter.ExportTextureToFloat32Tiff(hdr, Path.Combine(directory, "texture.tiff"));
                if (!result.Success) throw new InvalidDataException(result.ErrorMessage);
                if (result.Metadata?.PreservedTrueFloatRange != true)
                    throw new InvalidDataException($"The decoder cannot preserve HDR values for {hdr.m_TextureFormat}.");
                break;
            case "atlas" when asset is SpriteAtlas atlas:
                var sprites = SpriteAtlasMetadataExporter.ExportSpriteAtlasBatch(atlas, directory, ct: token);
                if (sprites.FailedImages != 0 || sprites.TotalSprites != sprites.Manifest.PackedSpriteCount)
                    throw new InvalidDataException($"Exported {sprites.ExportedImages} of {sprites.Manifest.PackedSpriteCount} packed sprites.");
                break;
            case "scene-glb" or "merge-glb" or "split-glb" or "prefab" or "unitypackage" when asset is GameObject root:
                ExportHierarchy(manager, root, options, mode, directory, token);
                break;
            default:
                throw new InvalidDataException($"Cannot export {asset.type} as {mode}.");
        }
    }

    private static void ExportHierarchy(AssetsManager manager, GameObject primary,
        ObjectExportOptions options,
        string mode, string directory, CancellationToken token)
    {
        T[] Resolve<T>(IReadOnlyList<ExportObjectReference> references) where T : Object =>
            references.Select(r => r.Resolve(manager) as T ?? throw new InvalidDataException(
                $"'{r.File.fileName}' PathID {r.PathID} is not a {typeof(T).Name}.")).ToArray();

        var roots = new List<GameObject> { primary };
        roots.AddRange(Resolve<GameObject>(options.Roots));
        var clips = Resolve<AnimationClip>(options.Clips);
        var materials = Resolve<Material>(options.Materials);
        var textures = Resolve<Texture2D>(options.Textures);

        bool prefab = mode is "prefab" or "unitypackage";
        var files = roots.Select(r => r.assetsFile)
            .Concat(options.Clips.Concat(options.Materials).Concat(options.Textures).Select(r => r.File))
            .Concat(options.Dependencies).Distinct().ToList();
        var closure = SceneGlbExporter.ResolveAndLoadSceneDependencies(
            manager,
            files,
            projectRoot: manager.ProjectRoot,
            resolveSourcePathByFileName: fileName => ResolveSourcePathFromProjectIndex(manager, fileName),
            cancellationToken: token);
        var dependencies = closure.ResolvedDependencies.Concat(options.Dependencies.Select(f => f.fileName))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var types = SceneGlbExporter.GetRequiredSceneObjectTypes(clips.Length > 0, true, prefab);
        types.Add(ClassIDType.Texture2D);
        foreach (var file in closure.AllLoadedFiles)
            SceneGlbExporter.MaterializeSceneObjectsForFile(manager, file, types, token);
        foreach (var root in roots)
            SceneGlbExporter.EnsureGameObjectComponentsLinked(root);

        roots = SceneGlbExporter.GetTopLevelGameObjects(roots);
        if (roots.Count == 0) throw new InvalidDataException("No root in the selected hierarchy.");

        var lazyResolvers = new LazyExportResolverContext(manager);
        using var textureResolverScope = ModelConverter.PushTextureResolver(lazyResolvers.ResolveTexture);

        if (mode == "scene-glb")
        {
            var result = new SceneGlbExporter().ExportScene(roots, new SceneGlbExportOptions
            {
                OutputPath = Path.Combine(directory, "scene.glb"),
                RelativeManifestPaths = true,
                SceneName = primary.m_Name,
                IncludeInactive = true,
                SceneSerializedFiles = closure.AllLoadedFiles,
                SelectedMaterials = materials,
                SelectedTextures = textures,
                ResolvedDependencies = dependencies,
                MissingDependencies = closure.MissingDependencies
            },
                textureResolver: lazyResolvers.ResolveTexture,
                cancellationToken: token,
                meshResolver: lazyResolvers.ResolveMesh,
                materialResolver: lazyResolvers.ResolveMaterial);
            if (!result.Success) throw new InvalidDataException(result.ErrorMessage);
            return;
        }
        if (prefab)
        {
            var result = new UnityProjectExporterService().ExportPrefabToUnityProject(primary, new UnityProjectExportOptions
            {
                OutputDirectory = directory,
                RelativeManifestPaths = true,
                SceneName = primary.m_Name,
                UnityVersion = primary.assetsFile.unityVersion,
                SelectedMaterials = materials,
                SelectedTextures = textures,
                ResolvedDependencies = dependencies,
                MissingDependencies = closure.MissingDependencies,
                MeshResolver = lazyResolvers.ResolveMesh,
                MaterialResolver = lazyResolvers.ResolveMaterial,
                TextureResolver = lazyResolvers.ResolveTexture,
                AlsoBuildUnityPackage = mode == "unitypackage",
                UnityPackageOutputPath = Path.Combine(directory, "prefab.unitypackage")
            }, cancellationToken: token);
            if (!result.Success) throw new InvalidDataException(result.ErrorMessage);
            return;
        }

        void WriteGlb(string name, ModelConverter model)
        {
            token.ThrowIfCancellationRequested();
            model.IncludeSelectedAssets(materials, textures, token);
            ModelExporter.ExportModel(Path.Combine(directory, name), model, ModelExportFormat.Glb,
                skins: true, animation: clips.Length > 0, blendShape: true, castToBone: false,
                boneSize: 10f, scaleFactor: 1f, versionIndex: 3, isAscii: false);
        }
        if (mode == "merge-glb")
            WriteGlb("merged.glb", new ModelConverter(primary.m_Name, roots, ImageFormat.Png, clips, textureResolver: lazyResolvers.ResolveTexture));
        else
            for (int i = 0; i < roots.Count; i++)
            {
                var name = AssetExportHelper.SanitizeExportFileName(roots[i].m_Name);
                WriteGlb($"{i + 1}-{name}.glb", new ModelConverter(roots[i], ImageFormat.Png, clips, textureResolver: lazyResolvers.ResolveTexture));
            }
    }

    private static string? ResolveSourcePathFromProjectIndex(AssetsManager manager, string serializedFileName)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return null;
        }

        foreach (var candidate in BuildExternalLookupCandidates(serializedFileName))
        {
            foreach (var handle in manager.ProjectIndex.GetHandlesForFile(candidate))
            {
                if (!string.IsNullOrWhiteSpace(handle?.OriginalPath) && File.Exists(handle.OriginalPath))
                {
                    return handle.OriginalPath;
                }
            }
        }

        return null;
    }

    private static List<string> BuildExternalLookupCandidates(string rawName)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>(4);

        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                list.Add(value);
            }
        }

        var trimmed = rawName.Trim();
        Add(trimmed);

        var leaf = SceneGlbExporter.NormalizeExternalLeafName(trimmed);
        Add(leaf);

        if (leaf.StartsWith("cab-", StringComparison.OrdinalIgnoreCase)
            && !leaf.StartsWith("CAB-", StringComparison.Ordinal))
        {
            Add("CAB-" + leaf[4..]);
        }

        return list;
    }

    private sealed class LazyExportResolverContext
    {
        private readonly AssetsManager _manager;
        private readonly Dictionary<string, Mesh?> _meshCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Material?> _materialCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Texture2D?> _textureCache = new(StringComparer.Ordinal);

        public LazyExportResolverContext(AssetsManager manager)
        {
            _manager = manager;
        }

        public Mesh? ResolveMesh(Renderer renderer)
        {
            if (renderer == null)
            {
                return null;
            }

            PPtr<Mesh>? meshPtr = null;
            Object? meshOwner = null;
            if (renderer is SkinnedMeshRenderer smr)
            {
                meshPtr = smr.m_Mesh;
                meshOwner = smr;
            }
            else if (renderer.m_GameObject != null
                && !renderer.m_GameObject.IsNull
                && renderer.m_GameObject.TryGet(out var go)
                && go != null)
            {
                if (go.m_MeshFilter == null)
                {
                    SceneGlbExporter.EnsureGameObjectComponentsLinked(go);
                }

                if (go.m_MeshFilter != null)
                {
                    meshPtr = go.m_MeshFilter.m_Mesh;
                    meshOwner = go.m_MeshFilter;
                }
            }

            if (meshPtr == null || meshPtr.IsNull || meshOwner == null)
            {
                return null;
            }

            var cacheKey = $"{meshOwner.assetsFile?.fileName ?? string.Empty}|{meshPtr.m_FileID}|{meshPtr.m_PathID}";
            if (_meshCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            Mesh? resolved = null;
            if (!meshPtr.TryGet(out resolved))
            {
                meshPtr.TryGetAssetsFile(out var directFile);
                resolved = TryResolveExternalObject<Mesh>(meshOwner.assetsFile, meshPtr.m_FileID, meshPtr.m_PathID, ClassIDType.Mesh, directFile);
            }

            _meshCache[cacheKey] = resolved;
            return resolved;
        }

        public Material? ResolveMaterial(Renderer renderer, Mesh mesh, int slotIndex)
        {
            if (renderer?.m_Materials == null || renderer.m_Materials.Length == 0 || slotIndex < 0)
            {
                return null;
            }

            Material? TryResolveSlot(int idx)
            {
                if (idx < 0 || idx >= renderer.m_Materials.Length)
                {
                    return null;
                }

                var matPtr = renderer.m_Materials[idx];
                if (matPtr == null || matPtr.IsNull)
                {
                    return null;
                }

                var cacheKey = $"{renderer.assetsFile?.fileName ?? string.Empty}|{matPtr.m_FileID}|{matPtr.m_PathID}";
                if (_materialCache.TryGetValue(cacheKey, out var cached))
                {
                    return cached;
                }

                Material? resolved = null;
                if (!matPtr.TryGet(out resolved))
                {
                    matPtr.TryGetAssetsFile(out var directFile);
                    resolved = TryResolveExternalObject<Material>(renderer.assetsFile, matPtr.m_FileID, matPtr.m_PathID, ClassIDType.Material, directFile);
                }

                _materialCache[cacheKey] = resolved;
                return resolved;
            }

            var material = TryResolveSlot(slotIndex);
            if (material == null && renderer.m_StaticBatchInfo?.subMeshCount > 0)
            {
                material = TryResolveSlot(slotIndex + renderer.m_StaticBatchInfo.firstSubMesh);
            }
            if (material == null && slotIndex >= renderer.m_Materials.Length)
            {
                material = TryResolveSlot(renderer.m_Materials.Length - 1);
            }

            return material;
        }

        public Texture2D? ResolveTexture(Material material, string propertyName, PPtr<Texture>? texPtr)
        {
            if (material == null || texPtr == null || texPtr.IsNull)
            {
                return null;
            }

            var cacheKey = $"{material.assetsFile?.fileName ?? string.Empty}|{texPtr.m_FileID}|{texPtr.m_PathID}";
            if (_textureCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            Texture2D? resolved = null;
            if (texPtr.TryGet(out var directTex))
            {
                resolved = directTex as Texture2D;
            }
            else
            {
                texPtr.TryGetAssetsFile(out var directFile);
                resolved = TryResolveExternalObject<Texture2D>(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, ClassIDType.Texture2D, directFile);
            }

            _textureCache[cacheKey] = resolved;
            return resolved;
        }

        private T? TryResolveExternalObject<T>(
            SerializedFile? ownerFile,
            int fileId,
            long pathId,
            ClassIDType expectedType,
            SerializedFile? directFile) where T : Object
        {
            if (pathId == 0)
            {
                return null;
            }

            if (directFile != null)
            {
                var fromDirect = TryMaterializeFromFile<T>(directFile, pathId);
                if (fromDirect != null)
                {
                    return fromDirect;
                }
            }

            if (ownerFile == null)
            {
                return null;
            }

            var candidateNames = new List<string>();
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            void AddCandidates(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return;
                }

                foreach (var c in BuildExternalLookupCandidates(raw))
                {
                    if (seenNames.Add(c))
                    {
                        candidateNames.Add(c);
                    }
                }
            }

            if (fileId == 0)
            {
                AddCandidates(ownerFile.fileName);
            }
            else if (fileId > 0 && ownerFile.m_Externals != null && fileId - 1 < ownerFile.m_Externals.Count)
            {
                var ext = ownerFile.m_Externals[fileId - 1];
                if (ext != null)
                {
                    AddCandidates(ext.fileName);
                    AddCandidates(ext.pathName);
                    if (_manager.TryFindSerializedFile(ext.fileName, ext.pathName, out var foundSf) && foundSf != null)
                    {
                        var fromFound = TryMaterializeFromFile<T>(foundSf, pathId);
                        if (fromFound != null)
                        {
                            return fromFound;
                        }
                        AddCandidates(foundSf.fileName);
                    }
                }
            }

            for (var i = 0; i < candidateNames.Count; i++)
            {
                var candidate = candidateNames[i];
                if (_manager.TryFindSerializedFile(candidate, null, out var loadedSf) && loadedSf != null)
                {
                    var fromLoaded = TryMaterializeFromFile<T>(loadedSf, pathId);
                    if (fromLoaded != null)
                    {
                        return fromLoaded;
                    }
                }

                foreach (var handle in _manager.ProjectIndex.GetHandlesForFile(candidate))
                {
                    if (handle == null || handle.PathID != pathId || handle.Type != expectedType)
                    {
                        continue;
                    }

                    if (handle.RealObject is T existing)
                    {
                        return existing;
                    }

                    if (handle.SourceFile?.reader != null)
                    {
                        var resolved = _manager.ResolveHandle(handle) as T;
                        if (resolved != null)
                        {
                            return resolved;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(handle.OriginalPath) && File.Exists(handle.OriginalPath))
                    {
                        try
                        {
                            if (_manager.LazyLoading)
                            {
                                _manager.LoadFilesForPreview(handle.OriginalPath);
                            }
                            else
                            {
                                _manager.LoadFiles(handle.OriginalPath);
                            }
                            _manager.WaitForAssetsFileLoaded(candidate, 3000);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"Lazy export resolver could not load '{Path.GetFileName(handle.OriginalPath)}': {ex.Message}");
                        }

                        if (_manager.TryFindSerializedFile(candidate, handle.OriginalPath, out var newlyLoaded) && newlyLoaded != null)
                        {
                            var fromNew = TryMaterializeFromFile<T>(newlyLoaded, pathId);
                            if (fromNew != null)
                            {
                                return fromNew;
                            }
                        }
                    }
                }
            }

            return null;
        }

        private T? TryMaterializeFromFile<T>(SerializedFile file, long pathId) where T : Object
        {
            if (file.TryGetObject(pathId, out var loaded) && loaded is T typed)
            {
                return typed;
            }

            var handle = _manager.ProjectIndex.GetHandle(file, pathId);
            if (handle != null)
            {
                var resolved = _manager.ResolveHandle(handle) as T;
                if (resolved != null)
                {
                    return resolved;
                }
            }

            if (file.reader != null && file.ObjectInfoDic.TryGetValue(pathId, out var info) && info != null)
            {
                try
                {
                    using var localReader = file.reader.Clone();
                    var objReader = new ObjectReader(localReader, file, info);
                    var created = AssetsManager.CreateObjectFromReader(objReader);
                    file.AddObject(created);
                    if (handle != null)
                    {
                        handle.RealObject = created;
                        if (_manager.LazyLoading)
                        {
                            _manager.LruCache.RecordAccess(handle);
                        }
                    }
                    return created as T;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Lazy export resolver failed to materialize {typeof(T).Name} PathID={pathId} from '{file.fileName}': {ex.Message}");
                }
            }

            return null;
        }
    }

    private static void WriteDirectory(string output, CancellationToken token, Action<string> export)
    {
        string? staging = null;
        try
        {
            token.ThrowIfCancellationRequested();
            string destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
            if (File.Exists(destination))
                throw new IOException($"Output is a file: {destination}");
            var parent = Path.GetDirectoryName(destination) ?? throw new IOException("Output needs a parent directory.");
            staging = Path.Combine(parent, ".assetstudio-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            export(staging);
            token.ThrowIfCancellationRequested();
            PublishDirectory(staging, destination);
        }
        finally
        {
            if (staging != null && Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static void PublishDirectory(string staging, string destination)
    {
        if (!Directory.Exists(destination))
        {
            Directory.Move(staging, destination);
            return;
        }
        var moved = new Stack<(string Source, string Target, bool Directory)>();
        try
        {
            foreach (var entry in new DirectoryInfo(staging).GetFileSystemInfos())
            {
                var target = Path.Combine(destination, entry.Name);
                if (entry is DirectoryInfo) Directory.Move(entry.FullName, target);
                else File.Move(entry.FullName, target);
                moved.Push((entry.FullName, target, entry is DirectoryInfo));
            }
        }
        catch
        {
            foreach (var entry in moved)
            {
                if (entry.Directory) Directory.Move(entry.Target, entry.Source);
                else File.Move(entry.Target, entry.Source);
            }
            throw;
        }
    }
}
