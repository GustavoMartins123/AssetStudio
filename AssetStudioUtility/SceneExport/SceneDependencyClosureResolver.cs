using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio;

public sealed class SceneDependencyClosureRequest
{
    public required AssetsManager AssetsManager { get; init; }
    public required IReadOnlyList<SerializedFile> SeedFiles { get; init; }
    public HashSet<SerializedFile>? CompanionFiles { get; init; }
    public required HashSet<ClassIDType> RequiredObjectTypes { get; init; }
    public bool IncludeColliders { get; init; }
    public bool IncludeAnimations { get; init; }
    public bool IncludeScriptSpawns { get; init; }
    public ISceneDependencyIndex? DependencyIndex { get; init; }
    public string? CacheFolder { get; init; }
    public string? CacheSignature { get; init; }
    public string? ProjectRoot { get; init; }
    public int MaxAdditionalFiles { get; init; } = 384;
    public Func<string, string?>? ResolveSourcePathByFileName { get; init; }
    public Action<string>? BeforeLoadFile { get; init; }
    public Func<string?, string?>? TryResolveExistingPath { get; init; }
    public Action<int, string>? ReportProgress { get; init; }
    public string? DisplayLabel { get; init; }
}

public sealed class SceneDependencyClosureResolver
{
    public SceneDependencyClosureResult ResolveAndMaterializeDemandDriven(
        SceneDependencyClosureRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.AssetsManager);
        ArgumentNullException.ThrowIfNull(request.RequiredObjectTypes);

        var result = new SceneDependencyClosureResult();
        if (request.SeedFiles == null || request.SeedFiles.Count == 0)
        {
            return result;
        }

        var validSeeds = request.SeedFiles.Where(static sf => sf != null).Distinct().ToList();
        if (validSeeds.Count == 0)
        {
            return result;
        }

        var source = SceneDependencyScope.Origin(validSeeds[0]);
        SceneDependencyScope.ValidateSeeds(validSeeds, source);
        var session = new ClosureSession(request, result, source);
        session.Initialize(validSeeds);

        var labelText = string.IsNullOrWhiteSpace(request.DisplayLabel) ? "scene" : $"'{request.DisplayLabel}'";

        // Phase 1: Materialize ONLY scene-file graph & component types on seed & direct companion files.
        request.ReportProgress?.Invoke(8, $"Materializing scene graph for {labelText}...");
        var graphFiles = session.MaterializeSeedAndCompanionGraph(validSeeds, cancellationToken);

        // Phase 2: Collect exact referenced (FileName, PathID) sets from all materialized scene/companion objects.
        var refs = new SceneDependencyReferenceBuckets();
        var wantMonoScripts = request.IncludeScriptSpawns
            || request.RequiredObjectTypes.Contains(ClassIDType.MonoScript)
            || (request.CompanionFiles != null && request.CompanionFiles.Count > 0);
        SceneDependencyReferenceChaser.CollectPrimaryAssetReferences(
            graphFiles,
            refs,
            request.IncludeColliders,
            request.IncludeAnimations,
            wantMonoScripts,
            session.TryAddPPtrRef,
            cancellationToken);

        // Phase 3: Load ONLY the distinct disk bundles owning the primary referenced CABs.
        request.ReportProgress?.Invoke(11, $"Loading referenced asset bundles for {labelText}...");
        session.EnsureExternalFilesLoaded(refs.CollectPrimaryFileNames(), cancellationToken);

        // Phase 4: Chase transitive Material variants, TerrainLayers, SpriteAtlases & AnimatorControllers.
        Action<IEnumerable<string>> loadWave = names => session.EnsureExternalFilesLoaded(names, cancellationToken);
        SceneDependencyReferenceChaser.MaterializeMaterialsAndCollectRefs(
            request.AssetsManager, session.LoadedFilesByName, refs, loadWave, session.TryAddPPtrRef, cancellationToken);
        SceneDependencyReferenceChaser.MaterializeTerrainDataAndLayers(
            request.AssetsManager, session.LoadedFilesByName, refs, loadWave, session.TryAddPPtrRef, cancellationToken);
        SceneDependencyReferenceChaser.MaterializeSpritesAndAtlases(
            request.AssetsManager, session.LoadedFilesByName, refs, loadWave, session.TryAddPPtrRef, cancellationToken);
        if (request.IncludeAnimations)
        {
            SceneDependencyReferenceChaser.MaterializeAnimatorControllersAndClips(
                request.AssetsManager, session.LoadedFilesByName, refs, loadWave, session.TryAddPPtrRef, cancellationToken);
        }

        // Phase 5: Load secondary texture/shader/clip bundles and materialize ONLY exact referenced assets.
        request.ReportProgress?.Invoke(15, $"Materializing referenced meshes, textures & shaders for {labelText}...");
        session.EnsureExternalFilesLoaded(refs.CollectSecondaryFileNames(), cancellationToken);
        SceneDependencyReferenceChaser.MaterializeFinalReferencedObjects(
            request.AssetsManager, session.LoadedFilesByName, refs, cancellationToken);

        // Phase 6: Load Addressables catalog metadata and reconcile resolved/missing dependency lists.
        session.FinalizeResult();
        return result;
    }

    private sealed class ClosureSession
    {
        private const char KeySeparator = '\u001f';

        private sealed class OwnerLeafComparer(StringComparer ownerComparer) : IEqualityComparer<(string OwnerKey, string Leaf)>
        {
            public bool Equals((string OwnerKey, string Leaf) x, (string OwnerKey, string Leaf) y) =>
                ownerComparer.Equals(x.OwnerKey, y.OwnerKey)
                && StringComparer.OrdinalIgnoreCase.Equals(x.Leaf, y.Leaf);

            public int GetHashCode((string OwnerKey, string Leaf) obj) =>
                HashCode.Combine(
                    ownerComparer.GetHashCode(obj.OwnerKey ?? string.Empty),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Leaf ?? string.Empty));
        }

        private readonly SceneDependencyClosureRequest _request;
        private readonly AssetsManager _assetsManager;
        private readonly string _source;
        private readonly string _sourceOwnerKey;
        private readonly string? _playerRoot;
        private readonly ISceneDependencyIndex? _index;
        private readonly Dictionary<(string OwnerKey, string Leaf), (string OwnerPath, string? ExternalPath)> _owners;
        private readonly SceneDependencyClosureResult _result;
        private readonly Func<string?, string?> _tryResolveExistingPath;
        private readonly StringComparer _pathComparer;
        private readonly int _effectiveBudget;
        private readonly HashSet<string> _seedFileNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _loadedFileNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _loadedFileKeys;
        private readonly HashSet<string> _loadedDiskPaths;
        private readonly List<string> _initialDiskPaths = new();
        private readonly HashSet<string> _searchDirectories;
        private readonly HashSet<SerializedFile> _trackedFilesSet = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> _resolvedDepsSet = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _missingDepsByKey;
        private readonly Dictionary<(string OwnerKey, string Leaf), string?> _externalPathHints;
        private int _newlyLoadedDiskFiles;

        public Dictionary<string, SerializedFile> LoadedFilesByName { get; }

        public ClosureSession(SceneDependencyClosureRequest request, SceneDependencyClosureResult result, string source)
        {
            _request = request;
            _source = source;
            _playerRoot = UnityPlayerScope.GetDataDirectory(source) ?? request.ProjectRoot;
            _index = request.DependencyIndex is IScopedSceneDependencyIndex scoped && !string.IsNullOrWhiteSpace(source)
                ? scoped.ForSource(source) : request.DependencyIndex;
            _assetsManager = request.AssetsManager;
            _result = result;
            _tryResolveExistingPath = request.TryResolveExistingPath ?? SceneDependencyDiskPathCache.DefaultTryResolveExistingPath;
            _pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var ownerLeafComparer = new OwnerLeafComparer(_pathComparer);
            _owners = new Dictionary<(string OwnerKey, string Leaf), (string OwnerPath, string? ExternalPath)>(ownerLeafComparer);
            _externalPathHints = new Dictionary<(string OwnerKey, string Leaf), string?>(ownerLeafComparer);
            _loadedFileKeys = new HashSet<string>(_pathComparer);
            _missingDepsByKey = new Dictionary<string, string>(_pathComparer);
            LoadedFilesByName = new Dictionary<string, SerializedFile>(_pathComparer);
            _sourceOwnerKey = ResolveOwnerKey(source);
            _effectiveBudget = Math.Max(0, request.MaxAdditionalFiles);
            _loadedDiskPaths = new HashSet<string>(_pathComparer);
            _searchDirectories = new HashSet<string>(_pathComparer);
        }

        private static string ResolveOwnerKey(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;
            var dataDir = UnityPlayerScope.GetDataDirectory(path);
            return dataDir ?? SafeFullPath(path).Replace('\\', '/').TrimEnd('/');
        }

        private static string ResolveTargetOwnerKey(string? ownerPath, string? externalPath)
        {
            if (string.IsNullOrEmpty(externalPath)
                || externalPath.AsSpan().IndexOfAny('/', '\\') < 0
                || externalPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                || externalPath.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
                || externalPath.StartsWith("Library\\", StringComparison.OrdinalIgnoreCase)
                || externalPath.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
                || externalPath.StartsWith("Resources\\", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveOwnerKey(ownerPath);
            }

            if (string.IsNullOrWhiteSpace(ownerPath))
                return ResolveOwnerKey(externalPath);

            try
            {
                string extNormalized = externalPath.Replace('\\', Path.DirectorySeparatorChar);
                string? dir = Path.GetDirectoryName(ownerPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    string target = Path.GetFullPath(extNormalized, Path.GetFullPath(dir));
                    return ResolveOwnerKey(target);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
            }

            return ResolveOwnerKey(externalPath);
        }

        private string BuildFileKey(string ownerKey, string leaf)
        {
            if (string.IsNullOrEmpty(ownerKey) || _pathComparer.Equals(ownerKey, _sourceOwnerKey))
                return leaf;
            return string.Concat(ownerKey, KeySeparator.ToString(), leaf);
        }

        private (string OwnerKey, string Leaf) ParseFileKey(string fileKey)
        {
            int sep = fileKey.IndexOf(KeySeparator);
            if (sep >= 0)
                return (fileKey[..sep], fileKey[(sep + 1)..]);
            return (_sourceOwnerKey, fileKey);
        }

        public void Initialize(IReadOnlyList<SerializedFile> validSeeds)
        {
            RefreshLoadedFilesIndex();

            if (!string.IsNullOrWhiteSpace(_playerRoot) && Directory.Exists(_playerRoot))
            {
                _searchDirectories.Add(SafeFullPath(_playerRoot));
            }

            for (var i = 0; i < validSeeds.Count; i++)
            {
                var seed = validSeeds[i];
                TrackLoadedFile(seed, isSeed: true);
                if (!string.IsNullOrWhiteSpace(seed.fileName))
                {
                    var key = BuildFileKey(ResolveOwnerKey(SceneDependencyScope.Origin(seed)), seed.fileName);
                    LoadedFilesByName[key] = seed;
                }

                var seedDisk = _tryResolveExistingPath(seed.originalPath) ?? _tryResolveExistingPath(seed.fullName);
                if (!string.IsNullOrWhiteSpace(seedDisk))
                {
                    _initialDiskPaths.Add(SafeFullPath(seedDisk));
                }
            }
        }

        public List<SerializedFile> MaterializeSeedAndCompanionGraph(
            IReadOnlyList<SerializedFile> validSeeds,
            CancellationToken cancellationToken)
        {
            var sceneGraphTypes = BuildSceneGraphTypes();
            var companionFiles = _request.CompanionFiles;
            HashSet<ClassIDType>? companionGraphTypes = companionFiles is { Count: > 0 }
                ? new HashSet<ClassIDType>(sceneGraphTypes)
                {
                    ClassIDType.MonoBehaviour,
                    ClassIDType.MonoScript,
                    ClassIDType.AssetBundle
                }
                : null;

            var graphFiles = new List<SerializedFile>(validSeeds.Count);
            var seenGraphFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < validSeeds.Count; i++)
            {
                var sf = validSeeds[i];
                var types = companionGraphTypes != null && companionFiles!.Contains(sf)
                    ? companionGraphTypes
                    : sceneGraphTypes;
                SceneGlbExporter.MaterializeSceneObjectsForFile(_assetsManager, sf, types, cancellationToken);
                if (seenGraphFiles.Add(sf))
                {
                    graphFiles.Add(sf);
                }
            }

            if (companionFiles is { Count: > 0 } && companionGraphTypes != null)
            {
                LoadAndMaterializeCompanionExternals(companionFiles, companionGraphTypes, graphFiles, seenGraphFiles, cancellationToken);
            }

            return graphFiles;
        }

        public void EnsureExternalFilesLoaded(IEnumerable<string> requestedFileNames, CancellationToken cancellationToken)
        {
            var toResolve = CollectUnloadedWaveNames(requestedFileNames);
            if (toResolve.Count == 0)
            {
                return;
            }

            var sqliteBatchPaths = QueryBatchIndexPaths(toResolve);
            var diskPathToNames = MapWaveNamesToDiskPaths(toResolve, sqliteBatchPaths, cancellationToken);
            if (diskPathToNames.Count == 0)
            {
                return;
            }

            LoadDiskBundleWave(diskPathToNames, cancellationToken);
        }

        public void TryAddPPtrRef(
            SerializedFile? ownerFile,
            int fileId,
            long pathId,
            HashSet<(string FileName, long PathId)> target)
        {
            if (ownerFile == null || pathId == 0 || fileId < 0)
            {
                return;
            }

            if (fileId == 0)
            {
                if (!string.IsNullOrWhiteSpace(ownerFile.fileName))
                {
                    var ownerKey = ResolveOwnerKey(SceneDependencyScope.Origin(ownerFile));
                    target.Add((BuildFileKey(ownerKey, ownerFile.fileName), pathId));
                }
                return;
            }

            var externals = ownerFile.m_Externals;
            if (externals == null || fileId - 1 >= externals.Count)
            {
                return;
            }

            var ext = externals[fileId - 1];
            if (ext == null)
            {
                return;
            }

            var leaf = SceneGlbExporter.NormalizeExternalLeafName(
                !string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : ext.pathName);
            if (string.IsNullOrWhiteSpace(leaf) || IsStreamingSidecar(leaf))
            {
                return;
            }

            var fileKey = RecordOwner(leaf, ownerFile, ext.pathName);
            target.Add((fileKey, pathId));
        }

        public void FinalizeResult()
        {
            if (_initialDiskPaths.Count > 0 || !string.IsNullOrWhiteSpace(_playerRoot))
            {
                var catalogs = AddressablesCatalogDependencyResolver.LoadCatalogsForFiles(_initialDiskPaths, _playerRoot);
                if (catalogs.Count > 0)
                {
                    _result.AddressablesCatalogs.AddRange(catalogs);
                }
            }

            foreach (var loadedKey in _loadedFileKeys)
            {
                _missingDepsByKey.Remove(loadedKey);
            }

            _result.ResolvedDependencies.AddRange(_resolvedDepsSet.OrderBy(static s => s, StringComparer.Ordinal));
            _result.MissingDependencies.AddRange(
                _missingDepsByKey.Values.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(static s => s, StringComparer.Ordinal));
        }

        private HashSet<ClassIDType> BuildSceneGraphTypes()
        {
            var sceneGraphTypes = new HashSet<ClassIDType>
            {
                ClassIDType.GameObject,
                ClassIDType.Transform,
                ClassIDType.RectTransform,
                ClassIDType.MeshFilter,
                ClassIDType.MeshRenderer,
                ClassIDType.SkinnedMeshRenderer,
                ClassIDType.SpriteRenderer,
                ClassIDType.LODGroup,
                ClassIDType.Terrain,
                ClassIDType.Animator,
                ClassIDType.Animation,
                ClassIDType.RenderSettings,
                ClassIDType.LightmapSettings
            };

            if (_request.RequiredObjectTypes.Contains(ClassIDType.Camera))
            {
                sceneGraphTypes.Add(ClassIDType.Camera);
            }
            if (_request.RequiredObjectTypes.Contains(ClassIDType.Light))
            {
                sceneGraphTypes.Add(ClassIDType.Light);
            }
            if (_request.IncludeColliders)
            {
                sceneGraphTypes.Add(ClassIDType.BoxCollider);
                sceneGraphTypes.Add(ClassIDType.SphereCollider);
                sceneGraphTypes.Add(ClassIDType.CapsuleCollider);
                sceneGraphTypes.Add(ClassIDType.MeshCollider);
                sceneGraphTypes.Add(ClassIDType.TerrainCollider);
            }
            if (_request.IncludeScriptSpawns || _request.RequiredObjectTypes.Contains(ClassIDType.MonoBehaviour))
            {
                sceneGraphTypes.Add(ClassIDType.MonoBehaviour);
                sceneGraphTypes.Add(ClassIDType.MonoScript);
                sceneGraphTypes.Add(ClassIDType.AssetBundle);
            }

            return sceneGraphTypes;
        }

        private void LoadAndMaterializeCompanionExternals(
            HashSet<SerializedFile> companionFiles,
            HashSet<ClassIDType> companionGraphTypes,
            List<SerializedFile> graphFiles,
            HashSet<SerializedFile> seenGraphFiles,
            CancellationToken cancellationToken)
        {
            var companionDirectExternals = new List<string>();
            foreach (var compSf in companionFiles)
            {
                if (compSf?.m_Externals == null)
                {
                    continue;
                }

                for (var e = 0; e < compSf.m_Externals.Count; e++)
                {
                    var ext = compSf.m_Externals[e];
                    if (ext == null)
                    {
                        continue;
                    }

                    var leaf = SceneGlbExporter.NormalizeExternalLeafName(
                        !string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : ext.pathName);
                    if (!string.IsNullOrWhiteSpace(leaf) && !IsStreamingSidecar(leaf))
                    {
                        var fileKey = RecordOwner(leaf, compSf, ext.pathName);
                        companionDirectExternals.Add(fileKey);
                    }
                }
            }

            if (companionDirectExternals.Count == 0)
            {
                return;
            }

            EnsureExternalFilesLoaded(companionDirectExternals, cancellationToken);
            for (var i = 0; i < companionDirectExternals.Count; i++)
            {
                if (LoadedFilesByName.TryGetValue(companionDirectExternals[i], out var extSf) && seenGraphFiles.Add(extSf))
                {
                    SceneGlbExporter.MaterializeSceneObjectsForFile(_assetsManager, extSf, companionGraphTypes, cancellationToken);
                    graphFiles.Add(extSf);
                }
            }
        }

        private string RecordOwner(string leaf, SerializedFile file, string? externalPath)
        {
            string owner = SceneDependencyScope.Origin(file);
            string targetOwnerKey = ResolveTargetOwnerKey(owner, externalPath);
            var ownerLeaf = (targetOwnerKey, leaf);
            _owners.TryAdd(ownerLeaf, (owner, externalPath));
            if (!string.IsNullOrWhiteSpace(externalPath))
            {
                _externalPathHints.TryAdd(ownerLeaf, externalPath);
            }

            string fileKey = BuildFileKey(targetOwnerKey, leaf);
            if (LoadedFilesByName.TryGetValue(fileKey, out var cached)
                && !UnityPlayerScope.MatchesReference(owner, externalPath, SceneDependencyScope.Origin(cached)))
            {
                LoadedFilesByName.Remove(fileKey);
            }
            return fileKey;
        }

        private bool MatchesOwner(string ownerKey, string leaf, string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return false;
            var ownerLeaf = (ownerKey, leaf);
            if (_owners.TryGetValue(ownerLeaf, out var info))
                return UnityPlayerScope.MatchesReference(info.OwnerPath, info.ExternalPath, candidate);
            return UnityPlayerScope.MatchesReference(_source, _externalPathHints.GetValueOrDefault(ownerLeaf), candidate);
        }

        private List<string> CollectUnloadedWaveNames(IEnumerable<string> requestedFileNames)
        {
            var toResolve = new List<string>();
            var seenRequested = new HashSet<string>(_pathComparer);

            foreach (var rawKey in requestedFileNames)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || !seenRequested.Add(rawKey))
                {
                    continue;
                }

                var (_, leaf) = ParseFileKey(rawKey);
                if (string.IsNullOrWhiteSpace(leaf) || IsStreamingSidecar(leaf))
                {
                    continue;
                }

                if (LoadedFilesByName.TryGetValue(rawKey, out var alreadyInRam))
                {
                    TrackLoadedFile(alreadyInRam, isSeed: false);
                    continue;
                }

                toResolve.Add(rawKey);
            }

            return toResolve;
        }

        private Dictionary<string, string>? QueryBatchIndexPaths(List<string> toResolve)
        {
            if (_index == null
                || string.IsNullOrWhiteSpace(_request.CacheFolder)
                || string.IsNullOrWhiteSpace(_request.CacheSignature))
            {
                return null;
            }

            var seen = new HashSet<string>(_pathComparer);
            var queryCandidates = new List<string>(toResolve.Count * 2);
            for (var i = 0; i < toResolve.Count; i++)
            {
                var (_, name) = ParseFileKey(toResolve[i]);
                if (seen.Add(name))
                    queryCandidates.Add(name);
                if (name.StartsWith("cab-", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("CAB-", StringComparison.Ordinal))
                {
                    var upper = "CAB-" + name[4..];
                    if (seen.Add(upper))
                        queryCandidates.Add(upper);
                }
            }

            return _index.GetSourceFilePathsByNames(_request.CacheFolder, _request.CacheSignature, queryCandidates);
        }

        private Dictionary<string, List<string>> MapWaveNamesToDiskPaths(
            List<string> toResolve,
            Dictionary<string, string>? sqliteBatchPaths,
            CancellationToken cancellationToken)
        {
            var diskPathToNames = new Dictionary<string, List<string>>(_pathComparer);

            for (var i = 0; i < toResolve.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var extKey = toResolve[i];
                var (ownerKey, extLeaf) = ParseFileKey(extKey);
                var isBuiltIn = SceneDependencyDiskPathCache.IsBuiltInUnityVirtualResourceName(extLeaf);
                _externalPathHints.TryGetValue((ownerKey, extLeaf), out var extPathHint);

                var diskPath = ResolveDiskPathForWaveName(ownerKey, extLeaf, extPathHint, sqliteBatchPaths);
                if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath))
                {
                    if (!isBuiltIn)
                    {
                        _missingDepsByKey[extKey] = extLeaf;
                    }
                    continue;
                }

                var fullDiskPath = SafeFullPath(diskPath);
                if (_loadedDiskPaths.Contains(fullDiskPath))
                {
                    RefreshLoadedFilesIndex();
                    if (LoadedFilesByName.TryGetValue(extKey, out var loadedAlready))
                    {
                        TrackLoadedFile(loadedAlready, isSeed: false);
                    }
                    continue;
                }

                if (!diskPathToNames.TryGetValue(fullDiskPath, out var names))
                {
                    names = new List<string>(2);
                    diskPathToNames[fullDiskPath] = names;
                }
                names.Add(extKey);
            }

            return diskPathToNames;
        }

        private string? ResolveDiskPathForWaveName(
            string ownerKey,
            string extName,
            string? extPathHint,
            Dictionary<string, string>? sqliteBatchPaths)
        {
            if (sqliteBatchPaths != null)
            {
                if (sqliteBatchPaths.TryGetValue(extName, out var fromSqlite)
                    && MatchesOwner(ownerKey, extName, fromSqlite) && File.Exists(fromSqlite))
                {
                    return fromSqlite;
                }

                if (extName.StartsWith("cab-", StringComparison.OrdinalIgnoreCase)
                    && sqliteBatchPaths.TryGetValue("CAB-" + extName[4..], out var fromSqliteUpper)
                    && MatchesOwner(ownerKey, extName, fromSqliteUpper) && File.Exists(fromSqliteUpper))
                {
                    return fromSqliteUpper;
                }
            }

            var diskPath = _request.ResolveSourcePathByFileName?.Invoke(extName);
            if (string.IsNullOrWhiteSpace(diskPath) && !string.IsNullOrWhiteSpace(extPathHint))
            {
                var altLeaf = SceneGlbExporter.NormalizeExternalLeafName(extPathHint);
                if (!string.IsNullOrEmpty(altLeaf) && !string.Equals(altLeaf, extName, StringComparison.OrdinalIgnoreCase))
                {
                    diskPath = _request.ResolveSourcePathByFileName?.Invoke(altLeaf);
                }
            }

            if (MatchesOwner(ownerKey, extName, diskPath))
                return diskPath;

            var indexed = TryResolveFromProjectIndexDirect(ownerKey, extName);
            if (indexed != null) return indexed;
            var sibling = SceneDependencyDiskPathCache.TryFindBuiltInOrSiblingPath(
                _searchDirectories, extName, extPathHint, _tryResolveExistingPath);
            return MatchesOwner(ownerKey, extName, sibling) ? sibling : null;
        }

        private string? TryResolveFromProjectIndexDirect(string ownerKey, string extName)
        {
            var candidates = SceneDependencyDiskPathCache.BuildLookupCandidates(extName, out _);
            for (var i = 0; i < candidates.Count; i++)
            {
                foreach (var handle in _assetsManager.ProjectIndex.GetHandlesForFile(candidates[i]))
                {
                    var path = handle?.OriginalPath;
                    if (!string.IsNullOrWhiteSpace(path) && MatchesOwner(ownerKey, extName, path) && File.Exists(path))
                    {
                        return path;
                    }
                }
            }

            return null;
        }

        private void LoadDiskBundleWave(
            Dictionary<string, List<string>> diskPathToNames,
            CancellationToken cancellationToken)
        {
            foreach (var kvp in diskPathToNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullDiskPath = kvp.Key;
                var expectedKeys = kvp.Value;

                if (_loadedDiskPaths.Contains(fullDiskPath))
                {
                    continue;
                }

                if (_newlyLoadedDiskFiles >= _effectiveBudget)
                {
                    MarkNonBuiltInMissing(expectedKeys);
                    continue;
                }

                try
                {
                    AssetsManager.ThrowIfMemoryPressureTooHigh("demand-driven scene dependency loading");
                }
                catch (MemoryPressureException)
                {
                    MarkNonBuiltInMissing(expectedKeys);
                    break;
                }

                try
                {
                    _request.BeforeLoadFile?.Invoke(fullDiskPath);
                    if (_assetsManager.LazyLoading)
                    {
                        _assetsManager.LoadFilesForPreview(fullDiskPath, lazyBlockDecompression: true);
                    }
                    else
                    {
                        _assetsManager.LoadFiles(fullDiskPath);
                    }

                    if (expectedKeys.Count > 0)
                    {
                        var (_, expectedLeaf) = ParseFileKey(expectedKeys[0]);
                        if (!string.IsNullOrWhiteSpace(expectedLeaf))
                            _assetsManager.WaitForAssetsFileLoaded(expectedLeaf, 3000);
                    }

                    _newlyLoadedDiskFiles++;
                    _loadedDiskPaths.Add(fullDiskPath);

                    var dir = Path.GetDirectoryName(fullDiskPath);
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        _searchDirectories.Add(dir);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Scene export could not load dependency '{Path.GetFileName(fullDiskPath)}': {ex.Message}");
                    MarkNonBuiltInMissing(expectedKeys);
                }
            }

            RefreshLoadedFilesIndex();
            foreach (var kvp in diskPathToNames)
            {
                for (var i = 0; i < kvp.Value.Count; i++)
                {
                    var extKey = kvp.Value[i];
                    if (LoadedFilesByName.TryGetValue(extKey, out var loadedSf))
                    {
                        TrackLoadedFile(loadedSf, isSeed: false);
                        _missingDepsByKey.Remove(extKey);
                    }
                }
            }
        }

        private void MarkNonBuiltInMissing(List<string> expectedKeys)
        {
            for (var i = 0; i < expectedKeys.Count; i++)
            {
                var missedKey = expectedKeys[i];
                var (_, missedLeaf) = ParseFileKey(missedKey);
                if (!SceneDependencyDiskPathCache.IsBuiltInUnityVirtualResourceName(missedLeaf))
                {
                    _missingDepsByKey[missedKey] = missedLeaf;
                }
            }
        }

        private void TrackLoadedFile(SerializedFile sf, bool isSeed)
        {
            if (sf == null)
            {
                return;
            }

            if (_trackedFilesSet.Add(sf))
            {
                _result.AllLoadedFiles.Add(sf);
                if (!isSeed)
                {
                    _result.DependencyFiles.Add(sf);
                }
            }

            if (!string.IsNullOrWhiteSpace(sf.fileName))
            {
                var fileKey = BuildFileKey(ResolveOwnerKey(SceneDependencyScope.Origin(sf)), sf.fileName);
                _loadedFileKeys.Add(fileKey);
                _loadedFileNames.Add(sf.fileName);
                if (isSeed)
                {
                    _seedFileNames.Add(sf.fileName);
                }
                else if (!_seedFileNames.Contains(sf.fileName) || !_pathComparer.Equals(ResolveOwnerKey(SceneDependencyScope.Origin(sf)), _sourceOwnerKey))
                {
                    _resolvedDepsSet.Add(sf.fileName);
                }
            }

            var diskPath = _tryResolveExistingPath(sf.originalPath) ?? _tryResolveExistingPath(sf.fullName);
            if (!string.IsNullOrWhiteSpace(diskPath))
            {
                var full = SafeFullPath(diskPath);
                _loadedDiskPaths.Add(full);
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    _searchDirectories.Add(dir);
                }
            }
        }

        private void RefreshLoadedFilesIndex()
        {
            var snapshot = _assetsManager.SnapshotAssetsFiles();
            for (var i = 0; i < snapshot.Length; i++)
            {
                var sf = snapshot[i];
                if (sf?.reader == null || string.IsNullOrWhiteSpace(sf.fileName))
                    continue;
                var origin = SceneDependencyScope.Origin(sf);
                var sfOwnerKey = ResolveOwnerKey(origin);
                if (MatchesOwner(sfOwnerKey, sf.fileName, origin))
                {
                    LoadedFilesByName[BuildFileKey(sfOwnerKey, sf.fileName)] = sf;
                }
            }
        }

        private static string SafeFullPath(string path)
        {
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }

        private static bool IsStreamingSidecar(string name)
            => name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase);
    }
}
