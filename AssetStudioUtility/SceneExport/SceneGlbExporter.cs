using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace AssetStudio;

public sealed class SceneExportOptions
{
    public bool IncludeInactive { get; init; }
    public SceneLodExportMode LodMode { get; init; } = SceneLodExportMode.Lod0Only;
    public bool ExportCamerasAndLights { get; init; } = true;
    public bool HideAuxiliaryAndShadowOnlyRenderers { get; init; } = true;
    public string PreferredStagePresetName { get; init; } = string.Empty;
    public bool ResolveStaticScriptSpawns { get; init; }
    public bool WriteManifest { get; init; } = true;
    public int MaxExternalDependencyDepth { get; init; } = 4;
    public int MaxExternalFilesToLoad { get; init; } = 384;
    public int MaxScriptSpawnInstances { get; init; } = SceneScriptSpawnAnalysisOptions.DefaultMaxSpawnedInstances;
}

public sealed class SceneGlbExportOptions
{
    public required string OutputPath { get; init; }
    public bool RelativeManifestPaths { get; init; }
    public IReadOnlyList<Material> SelectedMaterials { get; init; } = [];
    public IReadOnlyList<AnimationClip> SelectedClips { get; init; } = [];
    public IReadOnlyList<Texture2D> SelectedTextures { get; init; } = [];
    public string SceneName { get; init; } = "Scene";
    public string ScenePath { get; init; } = string.Empty;
    public int BuildIndex { get; init; } = -1;

    /// <summary>
    /// Include inactive GameObjects (and their subtrees). Defaults to false so hidden proxies, LODs and
    /// debug helpers are not dumped on top of the visible scene.
    /// </summary>
    public bool IncludeInactive { get; init; }

    /// <summary>
    /// Skip renderers whose enabled flag is false while still keeping their Transform nodes.
    /// </summary>
    public bool SkipDisabledRenderers { get; init; } = true;

    public SceneLodExportMode LodMode { get; init; } = SceneLodExportMode.Lod0Only;
    public bool ExportCamerasAndLights { get; init; } = true;
    public bool HideAuxiliaryAndShadowOnlyRenderers { get; init; } = true;
    public string PreferredStagePresetName { get; init; } = string.Empty;
    public bool ResolveStaticScriptSpawns { get; init; }
    public bool WriteManifest { get; init; } = true;
    public int MaxScriptSpawnInstances { get; init; } = SceneScriptSpawnAnalysisOptions.DefaultMaxSpawnedInstances;

    public bool IncludeAnimations { get; init; }
    public bool ExportSkins { get; init; } = true;
    public bool ExportBlendShape { get; init; } = true;
    public bool EnableInstancing { get; init; } = true;
    public float ScaleFactor { get; init; } = 1f;
    public ImageFormat ImageFormat { get; init; } = ImageFormat.Png;
    public bool Binary { get; init; } = true;

    public IReadOnlyList<string>? AdditionalSceneNames { get; init; }
    public IReadOnlyList<string>? ResolvedDependencies { get; init; }
    public IReadOnlyList<string>? MissingDependencies { get; init; }
    public IReadOnlyList<SerializedFile>? SceneSerializedFiles { get; init; }
    public SceneScriptSpawnAnalysisOptions? ScriptSpawnAnalysisOptions { get; init; }
    public SceneScriptSpawnAnalysisResult? PreComputedScriptSpawnAnalysis { get; init; }
    public IReadOnlyList<SceneScriptSpawnAttachment>? PreResolvedScriptSpawnAttachments { get; init; }
    public Action? OnConversionCompleted { get; init; }
    public bool ThrowOnCancellation { get; init; } = false;

    public static SceneGlbExportOptions FromSceneExportOptions(
        string outputPath,
        string sceneName,
        SceneExportOptions sceneOptions,
        string? scenePath = null,
        int buildIndex = -1,
        bool includeAnimations = false,
        bool exportSkins = true,
        bool exportBlendShape = true,
        float scaleFactor = 1f,
        ImageFormat imageFormat = ImageFormat.Png,
        bool? binary = null)
    {
        ArgumentNullException.ThrowIfNull(sceneOptions);
        var isBinary = binary ?? !outputPath.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase);
        return new SceneGlbExportOptions
        {
            OutputPath = outputPath,
            SceneName = sceneName,
            ScenePath = scenePath ?? string.Empty,
            BuildIndex = buildIndex,
            IncludeInactive = sceneOptions.IncludeInactive,
            SkipDisabledRenderers = true,
            LodMode = sceneOptions.LodMode,
            ExportCamerasAndLights = sceneOptions.ExportCamerasAndLights,
            HideAuxiliaryAndShadowOnlyRenderers = sceneOptions.HideAuxiliaryAndShadowOnlyRenderers,
            PreferredStagePresetName = sceneOptions.PreferredStagePresetName ?? string.Empty,
            ResolveStaticScriptSpawns = sceneOptions.ResolveStaticScriptSpawns,
            WriteManifest = sceneOptions.WriteManifest,
            MaxScriptSpawnInstances = sceneOptions.MaxScriptSpawnInstances,
            IncludeAnimations = includeAnimations,
            ExportSkins = exportSkins,
            ExportBlendShape = exportBlendShape,
            EnableInstancing = true,
            ScaleFactor = scaleFactor,
            ImageFormat = imageFormat,
            Binary = isBinary
        };
    }
}

public sealed class SceneExportManifest
{
    public ExportOutcomeStatus Status { get; init; } = ExportOutcomeStatus.Completed;
    public string ExporterVersion { get; init; } = string.Empty;
    public string CommitHash { get; init; } = string.Empty;
    public string BuildChannel { get; init; } = string.Empty;
    public string SceneName { get; init; } = string.Empty;
    public string ScenePath { get; init; } = string.Empty;
    public int BuildIndex { get; init; } = -1;
    public List<string> AdditionalScenes { get; init; } = new();
    public string OutputGlbPath { get; init; } = string.Empty;
    public string ExportTimestampUtc { get; init; } = string.Empty;
    public SceneExportManifestOptions Options { get; init; } = new();
    public SceneExportManifestStatistics Statistics { get; init; } = new();
    public List<string> ResolvedDependencies { get; init; } = new();
    public List<string> MissingDependencies { get; init; } = new();
    public List<SceneExportMissingAsset> MissingAssets { get; init; } = new();
    public SortedDictionary<string, int> UnsupportedComponents { get; init; } = new(StringComparer.Ordinal);
    public List<MaterialConversionDiagnostic> MaterialDiagnostics { get; init; } = new();
    public List<MaterialShaderResolutionRecord> ShaderResolutions { get; init; } = new();
    public List<ExportDiagnostic> Diagnostics { get; init; } = new();
    public SceneExportScriptSpawnsSection ScriptSpawns { get; init; } = new();
}

public sealed class SceneExportManifestOptions
{
    public bool IncludeInactive { get; init; }
    public string LodMode { get; init; } = nameof(SceneLodExportMode.Lod0Only);
    public bool ExportCamerasAndLights { get; init; } = true;
    public bool HideAuxiliaryAndShadowOnlyRenderers { get; init; } = true;
    public string PreferredStagePresetName { get; init; } = string.Empty;
    public bool ResolveStaticScriptSpawns { get; init; }
    public bool WriteManifest { get; init; } = true;
    public bool IncludeAnimations { get; init; }
    public bool ExportSkins { get; init; } = true;
    public bool ExportBlendShape { get; init; } = true;
    public bool EnableInstancing { get; init; } = true;
}

public sealed class SceneExportManifestStatistics
{
    public int Nodes { get; init; }
    public int Meshes { get; init; }
    public int TotalMeshInstances { get; init; }
    public int UniqueGeometryCount { get; init; }
    public int InstancedNodes { get; init; }
    public int Materials { get; init; }
    public int ApproximatedMaterials { get; init; }
    public int FallbackMaterials { get; init; }
    public int StandardPbrShaderMaterials { get; init; }
    public int KnownCustomShaderMaterials { get; init; }
    public int GenericFallbackShaderMaterials { get; init; }
    public int UnresolvedShaderMaterials { get; init; }
    public int Textures { get; init; }
    public int Cameras { get; init; }
    public int Lights { get; init; }
    public int SkippedLodRenderers { get; init; }
    public int HiddenAuxiliaryRenderers { get; init; }
    public int AttachedScriptSpawns { get; init; }
    public int SkippedInactiveObjects { get; init; }
}

public sealed class SceneExportMissingAsset
{
    public string AssetType { get; init; } = string.Empty;
    public long PathId { get; init; }
    public string SourceFile { get; init; } = string.Empty;
    public string OwnerGameObject { get; init; } = string.Empty;
}

public sealed class SceneExportScriptSpawnsSection
{
    public List<SceneExportResolvedScriptSpawnEntry> Resolved { get; init; } = new();
    public List<SceneExportUnresolvedDynamicSpawnerEntry> UnresolvedDynamicSpawners { get; init; } = new();
}

public sealed class SceneExportResolvedScriptSpawnEntry
{
    public string GameObjectPath { get; init; } = string.Empty;
    public long OwnerPathId { get; init; }
    public string ScriptClass { get; init; } = string.Empty;
    public string FieldPath { get; init; } = string.Empty;
    public string TargetFileName { get; init; } = string.Empty;
    public long TargetPathId { get; init; }
    public string TargetGuid { get; init; } = string.Empty;
    public string TargetAssetPath { get; init; } = string.Empty;
    public string SourceKind { get; init; } = string.Empty;
    public string Confidence { get; init; } = string.Empty;
    public bool ConfirmedByMonoIl { get; init; }
    public bool Attached { get; init; }
}

public sealed class SceneExportUnresolvedDynamicSpawnerEntry
{
    public string GameObjectPath { get; init; } = string.Empty;
    public string ScriptClass { get; init; } = string.Empty;
    public string FieldPath { get; init; } = string.Empty;
    public List<string> CandidateTargets { get; init; } = new();
    public string Confidence { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
}

public sealed class SceneDependencyClosureResult
{
    public List<SerializedFile> AllLoadedFiles { get; } = new();
    public List<SerializedFile> DependencyFiles { get; } = new();
    public List<string> ResolvedDependencies { get; } = new();
    public List<string> MissingDependencies { get; } = new();
    public List<ParsedAddressablesCatalog> AddressablesCatalogs { get; } = new();
}

public sealed class SceneGlbExportResult
{
    public bool Success { get; init; }
    public ExportOutcomeStatus Status { get; init; } = ExportOutcomeStatus.Completed;
    public bool IsPartial { get; init; }
    public string OutputPath { get; init; } = string.Empty;
    public string? ManifestPath { get; init; }
    public SceneExportManifest? Manifest { get; init; }
    public string SceneName { get; init; } = string.Empty;
    public int RootGameObjectCount { get; init; }
    public int SkippedLodRendererCount { get; init; }
    public int HiddenAuxiliaryRendererCount { get; init; }
    public int AttachedScriptSpawnCount { get; init; }
    public int SkippedInactiveObjectCount { get; init; }
    public GltfExportStatistics Stats { get; init; } = new GltfExportStatistics();
    public ExportReport? Report { get; init; }
    public string SummaryMessage { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }
}

public class SceneGlbExporter
{
    protected virtual SceneScriptSpawnAnalysisResult AnalyzeScriptSpawns(
        IReadOnlyList<GameObject> roots, SceneScriptSpawnAnalysisOptions options, CancellationToken token) =>
        throw new NotSupportedException("Static script spawn analysis requires a script analyzer.");

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private static readonly HashSet<ClassIDType> AlwaysSupportedSceneComponentTypes = new()
    {
        ClassIDType.Transform,
        ClassIDType.RectTransform,
        ClassIDType.MeshFilter,
        ClassIDType.MeshRenderer,
        ClassIDType.SkinnedMeshRenderer,
        ClassIDType.LODGroup,
        ClassIDType.Animator,
        ClassIDType.Animation,
        ClassIDType.Terrain
    };

    private static readonly HashSet<string> UnityBuiltInVirtualResources = new(StringComparer.OrdinalIgnoreCase)
    {
        "unity default resources",
        "unity_builtin_extra",
        "tuanjie default resources",
        "tuanjie_builtin_extra"
    };

    public static HashSet<ClassIDType> GetRequiredSceneObjectTypes(
        bool includeAnimations,
        bool exportCamerasAndLights,
        bool resolveStaticScriptSpawns)
    {
        var set = new HashSet<ClassIDType>
        {
            ClassIDType.GameObject,
            ClassIDType.Transform,
            ClassIDType.RectTransform,
            ClassIDType.MeshFilter,
            ClassIDType.MeshRenderer,
            ClassIDType.SkinnedMeshRenderer,
            ClassIDType.Mesh,
            ClassIDType.Material,
            ClassIDType.Shader,
            ClassIDType.Animator,
            ClassIDType.Avatar,
            ClassIDType.Animation,
            ClassIDType.LODGroup,
            ClassIDType.Terrain,
            ClassIDType.TerrainData,
            ClassIDType.TerrainLayer,
            ClassIDType.MeshCollider,
            ClassIDType.BoxCollider,
            ClassIDType.SphereCollider,
            ClassIDType.CapsuleCollider,
            ClassIDType.TerrainCollider
        };

        if (exportCamerasAndLights)
        {
            set.Add(ClassIDType.Camera);
            set.Add(ClassIDType.Light);
        }

        if (resolveStaticScriptSpawns)
        {
            set.Add(ClassIDType.MonoBehaviour);
            set.Add(ClassIDType.MonoScript);
            set.Add(ClassIDType.AssetBundle);
        }

        if (includeAnimations)
        {
            set.Add(ClassIDType.AnimationClip);
            set.Add(ClassIDType.AnimatorController);
            set.Add(ClassIDType.AnimatorOverrideController);
        }

        return set;
    }

    public static string GetManifestPathForOutput(string outputGlbPath)
    {
        var fullOutputPath = Path.GetFullPath(outputGlbPath);
        var dir = Path.GetDirectoryName(fullOutputPath) ?? string.Empty;
        var baseName = Path.GetFileNameWithoutExtension(fullOutputPath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "scene";
        }

        return Path.Combine(dir, baseName + ".manifest.json");
    }

    /// <summary>
    /// Resolves and loads transitive scene dependencies in bounded memory-safe batches:
    /// 1) SQLite Schema v16 <c>SourceFileExternals</c> BFS (when available),
    /// 2) In-memory <c>SerializedFile.m_Externals</c> BFS,
    /// 3) Unity <c>levelN &lt;-&gt; sharedassetsN</c> pairing,
    /// 4) <c>AddressablesCatalogDependencyResolver</c> <c>DirectDependencyInternalIds</c>.
    /// </summary>
    public static SceneDependencyClosureResult ResolveAndLoadSceneDependencies(
        AssetsManager assetsManager,
        IReadOnlyList<SerializedFile> seedFiles,
        ISceneDependencyIndex? sqliteCache = null,
        string? cacheFolderPath = null,
        string? cacheSignature = null,
        string? projectRoot = null,
        Func<string, string?>? resolveSourcePathByFileName = null,
        Action<string>? beforeLoadFile = null,
        int maxDepth = 4,
        int maxAdditionalFiles = 64,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(seedFiles);

        var result = new SceneDependencyClosureResult();
        var validSeeds = seedFiles.Where(static f => f != null).Distinct().ToList();
        if (validSeeds.Count == 0)
        {
            return result;
        }

        var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var seedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loadedFilesSet = new HashSet<SerializedFile>();
        var loadedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loadedDiskPaths = new HashSet<string>(pathComparer);
        var resolvedDepsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missingDepsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var initialDiskPaths = new List<string>();
        var searchDirectories = new HashSet<string>(pathComparer);

        void TrackLoadedFile(SerializedFile sf, bool isSeed)
        {
            if (sf == null)
            {
                return;
            }

            if (loadedFilesSet.Add(sf))
            {
                result.AllLoadedFiles.Add(sf);
                if (!isSeed)
                {
                    result.DependencyFiles.Add(sf);
                }
            }

            if (!string.IsNullOrWhiteSpace(sf.fileName))
            {
                loadedFileNames.Add(sf.fileName);
                if (isSeed)
                {
                    seedFileNames.Add(sf.fileName);
                }
                else
                {
                    resolvedDepsSet.Add(sf.fileName);
                }
            }

            var diskPath = ResolveExistingPath(sf.originalPath) ?? ResolveExistingPath(sf.fullName);
            if (!string.IsNullOrWhiteSpace(diskPath))
            {
                var full = SafeGetFullPath(diskPath);
                if (loadedDiskPaths.Add(full) && isSeed)
                {
                    initialDiskPaths.Add(full);
                }

                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    searchDirectories.Add(dir);
                }
            }
        }

        // Snapshot already-loaded files so we don't needlessly reload what is already in RAM.
        var existingSnapshot = SnapshotAssetsFiles(assetsManager);
        var existingByFileName = new Dictionary<string, SerializedFile>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < existingSnapshot.Length; i++)
        {
            var existing = existingSnapshot[i];
            if (existing?.reader != null && !string.IsNullOrWhiteSpace(existing.fileName))
            {
                existingByFileName.TryAdd(existing.fileName, existing);
            }
        }

        foreach (var seed in validSeeds)
        {
            TrackLoadedFile(seed, isSeed: true);
        }

        if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
        {
            searchDirectories.Add(SafeGetFullPath(projectRoot));
        }

        var effectiveMaxDepth = Math.Max(0, maxDepth);
        var effectiveBudget = Math.Max(0, maxAdditionalFiles);
        var newlyLoadedDiskFiles = 0;

        bool TryLoadDependencyDiskFile(string diskPath, string? expectedFileName)
        {
            if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath))
            {
                return false;
            }

            var fullPath = SafeGetFullPath(diskPath);
            if (loadedDiskPaths.Contains(fullPath))
            {
                return true;
            }

            if (newlyLoadedDiskFiles >= effectiveBudget)
            {
                return false;
            }

            try
            {
                AssetsManager.ThrowIfMemoryPressureTooHigh("scene dependency loading");
            }
            catch (MemoryPressureException)
            {
                return false;
            }

            try
            {
                beforeLoadFile?.Invoke(fullPath);
                if (assetsManager.LazyLoading)
                {
                    assetsManager.LoadFilesForPreview(fullPath);
                }
                else
                {
                    assetsManager.LoadFiles(fullPath);
                }

                if (!string.IsNullOrWhiteSpace(expectedFileName))
                {
                    assetsManager.WaitForAssetsFileLoaded(expectedFileName, 3000);
                }

                newlyLoadedDiskFiles++;
                loadedDiskPaths.Add(fullPath);

                var dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    searchDirectories.Add(dir);
                }

                var afterSnapshot = SnapshotAssetsFiles(assetsManager);
                for (var i = 0; i < afterSnapshot.Length; i++)
                {
                    var sf = afterSnapshot[i];
                    if (sf == null)
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(sf.fileName))
                    {
                        existingByFileName[sf.fileName] = sf;
                    }

                    var sfOrig = ResolveExistingPath(sf.originalPath) ?? ResolveExistingPath(sf.fullName);
                    if (!string.IsNullOrWhiteSpace(sfOrig)
                        && string.Equals(SafeGetFullPath(sfOrig), fullPath, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                    {
                        TrackLoadedFile(sf, isSeed: false);
                    }
                    else if (!string.IsNullOrWhiteSpace(expectedFileName)
                        && string.Equals(sf.fileName, expectedFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        TrackLoadedFile(sf, isSeed: false);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Scene export could not load dependency '{Path.GetFileName(fullPath)}': {ex.Message}");
                return false;
            }
        }

        string? TryResolveBuiltInResourceInSearchDirectories(string candidate)
        {
            foreach (var dir in searchDirectories)
            {
                if (string.IsNullOrWhiteSpace(dir))
                {
                    continue;
                }

                var directResources = ResolveExistingPath(Path.Combine(dir, "Resources", candidate));
                if (!string.IsNullOrEmpty(directResources))
                {
                    return directResources;
                }

                try
                {
                    if (Directory.Exists(dir))
                    {
                        foreach (var dataDir in Directory.EnumerateDirectories(dir, "*_Data", SearchOption.TopDirectoryOnly))
                        {
                            var dataResources = ResolveExistingPath(Path.Combine(dataDir, "Resources", candidate));
                            if (!string.IsNullOrEmpty(dataResources))
                            {
                                return dataResources;
                            }
                        }
                    }
                }
                catch
                {
                }

                // Bundles inside *_Data/StreamingAssets/... sit beneath the *_Data directory that owns Resources/.
                try
                {
                    var parent = Directory.GetParent(dir);
                    for (var depth = 0; depth < 4 && parent != null; depth++, parent = parent.Parent)
                    {
                        var ancestorResources = ResolveExistingPath(Path.Combine(parent.FullName, "Resources", candidate));
                        if (!string.IsNullOrEmpty(ancestorResources))
                        {
                            return ancestorResources;
                        }
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        string? ResolveCandidateDiskPath(
            string externalName,
            string? externalPathName,
            Dictionary<string, string>? sqlitePathMap)
        {
            var leaf = NormalizeExternalLeafName(externalName);
            var altLeaf = NormalizeExternalLeafName(externalPathName);

            foreach (var candidate in new[] { leaf, altLeaf })
            {
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                if (sqlitePathMap != null && sqlitePathMap.TryGetValue(candidate, out var fromSqlite) && File.Exists(fromSqlite))
                {
                    return fromSqlite;
                }

                if (resolveSourcePathByFileName != null)
                {
                    var resolved = resolveSourcePathByFileName(candidate);
                    if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
                    {
                        return resolved;
                    }
                }

                var indexedPath = assetsManager.ProjectIndex
                    .GetHandlesForFile(candidate)
                    .Select(static h => h?.OriginalPath)
                    .FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
                if (!string.IsNullOrWhiteSpace(indexedPath))
                {
                    return indexedPath;
                }

                foreach (var dir in searchDirectories)
                {
                    var direct = ResolveExistingPath(Path.Combine(dir, candidate));
                    if (!string.IsNullOrEmpty(direct))
                    {
                        return direct;
                    }
                }

                if (IsBuiltInVirtualResourceExternal(candidate))
                {
                    var builtInPath = TryResolveBuiltInResourceInSearchDirectories(candidate);
                    if (!string.IsNullOrEmpty(builtInPath))
                    {
                        return builtInPath;
                    }
                }
                else
                {
                    foreach (var dir in searchDirectories)
                    {
                        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                        {
                            continue;
                        }

                        try
                        {
                            foreach (var dataDir in Directory.EnumerateDirectories(dir, "*_Data", SearchOption.TopDirectoryOnly))
                            {
                                var inDataDir = ResolveExistingPath(Path.Combine(dataDir, candidate));
                                if (!string.IsNullOrEmpty(inDataDir))
                                {
                                    return inDataDir;
                                }
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(externalPathName) && File.Exists(externalPathName))
            {
                return externalPathName;
            }

            return null;
        }

        // Step 1: SQLite transitive SourceFileExternals BFS (O(1) query across entire project index).
        Dictionary<string, string>? sqliteExternalPaths = null;
        if (sqliteCache != null
            && !string.IsNullOrWhiteSpace(cacheFolderPath)
            && !string.IsNullOrWhiteSpace(cacheSignature)
            && seedFileNames.Count > 0
            && effectiveMaxDepth > 0)
        {
            var transitiveExternalNames = sqliteCache.GetTransitiveExternalFileNames(
                cacheFolderPath,
                cacheSignature,
                seedFileNames,
                effectiveMaxDepth);
            if (transitiveExternalNames.Count > 0)
            {
                sqliteExternalPaths = sqliteCache.GetSourceFilePathsByNames(
                    cacheFolderPath,
                    cacheSignature,
                    transitiveExternalNames);

                for (var i = 0; i < transitiveExternalNames.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var extName = transitiveExternalNames[i];
                    if (string.IsNullOrWhiteSpace(extName)
                        || IsStreamingSidecarExternal(extName)
                        || loadedFileNames.Contains(extName))
                    {
                        continue;
                    }

                    var isBuiltIn = IsBuiltInVirtualResourceExternal(extName);
                    if (existingByFileName.TryGetValue(extName, out var alreadyInRam))
                    {
                        TrackLoadedFile(alreadyInRam, isSeed: false);
                        continue;
                    }

                    var diskPath = ResolveCandidateDiskPath(extName, null, sqliteExternalPaths);
                    if (!string.IsNullOrWhiteSpace(diskPath))
                    {
                        if (!TryLoadDependencyDiskFile(diskPath, extName) && !isBuiltIn)
                        {
                            missingDepsSet.Add(extName);
                        }
                    }
                    else if (!isBuiltIn)
                    {
                        missingDepsSet.Add(extName);
                    }
                }
            }
        }

        // Step 2: levelN <-> sharedassetsN pairing for all seed scene files.
        foreach (var seed in validSeeds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var pairedName in GetPairedLevelSharedAssetsFileNames(seed.fileName))
            {
                if (loadedFileNames.Contains(pairedName))
                {
                    continue;
                }

                if (existingByFileName.TryGetValue(pairedName, out var alreadyLoadedPair))
                {
                    TrackLoadedFile(alreadyLoadedPair, isSeed: false);
                    continue;
                }

                var pairedPath = ResolveCandidateDiskPath(pairedName, null, sqliteExternalPaths);
                if (!string.IsNullOrWhiteSpace(pairedPath))
                {
                    TryLoadDependencyDiskFile(pairedPath, pairedName);
                }
            }
        }

        // Step 3: In-memory cycle-safe BFS over SerializedFile.m_Externals up to effectiveMaxDepth.
        var bfsQueue = new Queue<(SerializedFile File, int Depth)>();
        var visitedBfsFiles = new HashSet<SerializedFile>();
        foreach (var loaded in result.AllLoadedFiles)
        {
            if (visitedBfsFiles.Add(loaded))
            {
                bfsQueue.Enqueue((loaded, 0));
            }
        }

        while (bfsQueue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentFile, depth) = bfsQueue.Dequeue();
            if (depth >= effectiveMaxDepth || currentFile.m_Externals == null || currentFile.m_Externals.Count == 0)
            {
                continue;
            }

            for (var i = 0; i < currentFile.m_Externals.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ext = currentFile.m_Externals[i];
                if (ext == null)
                {
                    continue;
                }

                var extName = NormalizeExternalLeafName(
                    !string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : ext.pathName);
                if (string.IsNullOrWhiteSpace(extName) || IsStreamingSidecarExternal(extName))
                {
                    continue;
                }

                var isBuiltIn = IsBuiltInVirtualResourceExternal(extName);
                if (loadedFileNames.Contains(extName))
                {
                    if (!seedFileNames.Contains(extName))
                    {
                        resolvedDepsSet.Add(extName);
                    }
                    missingDepsSet.Remove(extName);
                    continue;
                }

                if (existingByFileName.TryGetValue(extName, out var alreadyLoaded))
                {
                    TrackLoadedFile(alreadyLoaded, isSeed: false);
                    missingDepsSet.Remove(extName);
                    if (visitedBfsFiles.Add(alreadyLoaded))
                    {
                        bfsQueue.Enqueue((alreadyLoaded, depth + 1));
                    }
                    continue;
                }

                var diskPath = ResolveCandidateDiskPath(extName, ext.pathName, sqliteExternalPaths);
                if (!string.IsNullOrWhiteSpace(diskPath) && TryLoadDependencyDiskFile(diskPath, extName))
                {
                    missingDepsSet.Remove(extName);
                    if (existingByFileName.TryGetValue(extName, out var newlyLoaded) && visitedBfsFiles.Add(newlyLoaded))
                    {
                        bfsQueue.Enqueue((newlyLoaded, depth + 1));
                    }
                    else
                    {
                        // Also enqueue any newly tracked SerializedFiles from that bundle.
                        for (var f = 0; f < result.AllLoadedFiles.Count; f++)
                        {
                            var loadedSf = result.AllLoadedFiles[f];
                            if (visitedBfsFiles.Add(loadedSf))
                            {
                                bfsQueue.Enqueue((loadedSf, depth + 1));
                            }
                        }
                    }
                }
                else if (!isBuiltIn)
                {
                    missingDepsSet.Add(extName);
                }
            }
        }

        // Step 4: Addressables catalog DirectDependencyInternalIds resolution.
        if (initialDiskPaths.Count > 0 || !string.IsNullOrWhiteSpace(projectRoot))
        {
            var catalogs = AddressablesCatalogDependencyResolver.LoadCatalogsForFiles(initialDiskPaths, projectRoot);
            if (catalogs.Count > 0)
            {
                result.AddressablesCatalogs.AddRange(catalogs);
            }

            var remainingBudget = Math.Max(0, effectiveBudget - newlyLoadedDiskFiles);
            if (initialDiskPaths.Count > 0 && remainingBudget > 0)
            {
                var addressablesDeps = AddressablesCatalogDependencyResolver.ResolveDependenciesForLoadedFiles(
                    initialDiskPaths,
                    result.AllLoadedFiles,
                    loadedFileNames,
                    maxDependencies: remainingBudget,
                    projectRoot: projectRoot);

                for (var i = 0; i < addressablesDeps.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var depBundlePath = addressablesDeps[i];
                    if (string.IsNullOrWhiteSpace(depBundlePath) || !File.Exists(depBundlePath))
                    {
                        continue;
                    }

                    var depLeaf = Path.GetFileName(depBundlePath);
                    if (TryLoadDependencyDiskFile(depBundlePath, expectedFileName: null))
                    {
                        resolvedDepsSet.Add(depLeaf);
                        missingDepsSet.Remove(depLeaf);
                    }
                }
            }
        }

        // Reconcile any external names that got satisfied by a multi-CAB Addressables bundle load.
        foreach (var loadedName in loadedFileNames)
        {
            missingDepsSet.Remove(loadedName);
        }

        result.ResolvedDependencies.AddRange(resolvedDepsSet.OrderBy(static s => s, StringComparer.Ordinal));
        result.MissingDependencies.AddRange(missingDepsSet.OrderBy(static s => s, StringComparer.Ordinal));
        return result;
    }

    public static string NormalizeExternalLeafName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return string.Empty;
        }

        var trimmed = rawName.Trim().Replace('\\', '/').TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 ? trimmed.Substring(slash + 1) : trimmed;
    }

    public static IReadOnlyList<string> GetPairedLevelSharedAssetsFileNames(string? serializedFileName)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return Array.Empty<string>();
        }

        var leaf = NormalizeExternalLeafName(serializedFileName);
        if (leaf.StartsWith("level", StringComparison.OrdinalIgnoreCase) && leaf.Length > 5)
        {
            var suffix = leaf.Substring(5);
            var dot = suffix.IndexOf('.');
            if (dot >= 0)
            {
                suffix = suffix.Substring(0, dot);
            }

            if (int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var levelIndex) && levelIndex >= 0)
            {
                var paired = new List<string>(2)
                {
                    $"sharedassets{levelIndex.ToString(CultureInfo.InvariantCulture)}.assets"
                };
                if (levelIndex != 0)
                {
                    paired.Add("sharedassets0.assets");
                }
                return paired;
            }
        }
        else if (string.Equals(leaf, "mainData", StringComparison.OrdinalIgnoreCase))
        {
            return new[] { "sharedassets0.assets", "resources.assets" };
        }

        return Array.Empty<string>();
    }

    public static void MaterializeSceneObjectsForFile(
        AssetsManager assetsManager,
        SerializedFile sourceFile,
        HashSet<ClassIDType> objectTypes,
        CancellationToken cancellationToken = default)
    {
        if (sourceFile?.reader == null || sourceFile.m_Objects == null || sourceFile.m_Objects.Count == 0)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        FileReader? localReader = null;
        var projectIndex = assetsManager?.ProjectIndex;
        var fileOrigin = projectIndex != null ? AssetHandleOrigin.Intern(sourceFile) : null;
        try
        {
            var infos = sourceFile.m_Objects;
            for (var i = 0; i < infos.Count; i++)
            {
                if ((i & 63) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var objectInfo = infos[i];
                if (objectInfo == null)
                {
                    continue;
                }

                var classId = ClassIDTypeHelper.FromClassId(objectInfo.classID);
                if (!objectTypes.Contains(classId))
                {
                    continue;
                }

                if (sourceFile.TryGetObject(objectInfo.m_PathID, out var existing) && existing != null)
                {
                    continue;
                }

                localReader ??= sourceFile.reader.Clone();
                try
                {
                    var objectReader = new ObjectReader(localReader, sourceFile, objectInfo);
                    var obj = AssetsManager.CreateObjectFromReader(objectReader);
                    obj.DetachTemporaryReader();
                    sourceFile.AddObject(obj);

                    if (projectIndex != null && fileOrigin != null)
                    {
                        var handle = projectIndex.GetHandle(new AssetHandleKey(fileOrigin.KeyOriginId, objectInfo.m_PathID));
                        if (handle != null)
                        {
                            handle.RealObject = obj;
                            if (assetsManager!.LazyLoading)
                            {
                                assetsManager.LruCache.RecordAccess(handle);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Scene export skipped object {classId} PathID={objectInfo.m_PathID} in '{sourceFile.fileName}': {ex.Message}");
                }
            }
        }
        finally
        {
            localReader?.Dispose();
        }

        if (objectTypes.Contains(ClassIDType.GameObject))
        {
            foreach (var go in SnapshotGameObjects(sourceFile))
            {
                EnsureGameObjectComponentsLinked(go);
            }
        }
    }

    public static int MaterializeSpecificObjectsForFile(
        AssetsManager? assetsManager,
        SerializedFile sourceFile,
        IReadOnlyCollection<long> pathIds,
        CancellationToken cancellationToken = default)
    {
        if (sourceFile?.reader == null || pathIds == null || pathIds.Count == 0 || sourceFile.ObjectInfoDic == null)
        {
            return 0;
        }

        cancellationToken.ThrowIfCancellationRequested();

        int materializedCount = 0;
        FileReader? localReader = null;
        var projectIndex = assetsManager?.ProjectIndex;
        var fileOrigin = projectIndex != null ? AssetHandleOrigin.Intern(sourceFile) : null;
        try
        {
            int checkedCount = 0;
            foreach (var pathId in pathIds)
            {
                if ((checkedCount++ & 63) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (pathId == 0)
                {
                    continue;
                }

                if (sourceFile.TryGetObject(pathId, out var existing) && existing != null)
                {
                    continue;
                }

                if (!sourceFile.ObjectInfoDic.TryGetValue(pathId, out var objectInfo) || objectInfo == null)
                {
                    continue;
                }

                localReader ??= sourceFile.reader.Clone();
                try
                {
                    var objectReader = new ObjectReader(localReader, sourceFile, objectInfo);
                    var obj = AssetsManager.CreateObjectFromReader(objectReader);
                    obj.DetachTemporaryReader();
                    sourceFile.AddObject(obj);
                    materializedCount++;

                    if (projectIndex != null && fileOrigin != null)
                    {
                        var handle = projectIndex.GetHandle(new AssetHandleKey(fileOrigin.KeyOriginId, objectInfo.m_PathID));
                        if (handle != null)
                        {
                            handle.RealObject = obj;
                            if (assetsManager!.LazyLoading)
                            {
                                assetsManager.LruCache.RecordAccess(handle);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    var classId = ClassIDTypeHelper.FromClassId(objectInfo.classID);
                    Logger.Warning($"Scene export skipped object {classId} PathID={objectInfo.m_PathID} in '{sourceFile.fileName}': {ex.Message}");
                }
            }
        }
        finally
        {
            localReader?.Dispose();
        }

        return materializedCount;
    }

    /// <summary>
    /// Collects the top-level GameObjects of a SerializedFile (scene or prefab bundle).
    /// Works for both eagerly processed files and lazily materialized files whose GameObjects were not yet
    /// linked to their components.
    /// </summary>
    public static List<GameObject> CollectRootGameObjectsFromSerializedFile(SerializedFile serializedFile, bool includeInactive = true)
    {
        ArgumentNullException.ThrowIfNull(serializedFile);

        var orderedGameObjects = SnapshotGameObjects(serializedFile);
        var fileGameObjects = new HashSet<GameObject>(orderedGameObjects);

        var roots = new List<GameObject>();
        foreach (var go in orderedGameObjects)
        {
            EnsureGameObjectComponentsLinked(go);
            if (!IsRootGameObject(go, fileGameObjects))
            {
                continue;
            }

            if (!includeInactive && !go.m_IsActive)
            {
                continue;
            }

            roots.Add(go);
        }

        return roots;
    }

    /// <summary>
    /// Collects active roots first; when the file has no active root at all (e.g. an all-inactive prefab bundle),
    /// falls back to every root so the export never ends up empty.
    /// </summary>
    public static List<GameObject> CollectRootGameObjectsWithInactiveFallback(
        IEnumerable<SerializedFile> serializedFiles,
        out bool usedInactiveFallback)
    {
        ArgumentNullException.ThrowIfNull(serializedFiles);
        var files = serializedFiles.Where(static f => f != null).Distinct().ToList();

        var roots = CollectDistinctRoots(files, includeInactive: false);
        usedInactiveFallback = false;
        if (roots.Count == 0)
        {
            roots = CollectDistinctRoots(files, includeInactive: true);
            usedInactiveFallback = roots.Count > 0;
        }

        return roots;
    }

    /// <summary>
    /// Selects the material for a renderer slot from a per-renderer resolved material list.
    /// </summary>
    public static Material? SelectMaterialForSlot(IReadOnlyList<Material?>? materials, int slotIndex)
    {
        if (materials == null || slotIndex < 0 || slotIndex >= materials.Count)
        {
            return null;
        }

        return materials[slotIndex];
    }

    /// <summary>
    /// Links Transform / MeshFilter / Renderer / Animator components to a GameObject when the eager
    /// post-processing pass did not run (Lazy Mode materialization).
    /// </summary>
    public static List<GameObject> GetTopLevelGameObjects(IEnumerable<GameObject> objects)
    {
        var roots = objects.Distinct().ToList();
        var selected = roots.ToHashSet();
        return roots.Where(root =>
        {
            var seen = new HashSet<Transform>();
            var transform = root.m_Transform;
            while (transform != null && transform.m_Father.TryGet(out var parent))
            {
                if (!seen.Add(parent)) throw new InvalidDataException("Cycle in the selected Transform hierarchy.");
                if (parent.m_GameObject.TryGet(out var ancestor) && selected.Contains(ancestor))
                    return false;
                transform = parent;
            }
            return true;
        }).ToList();
    }

    public static void EnsureGameObjectComponentsLinked(GameObject go)
    {
        if (go?.m_Components == null)
        {
            return;
        }

        if (go.m_Transform != null
            && ((go.m_MeshRenderer != null && go.m_MeshFilter != null)
                || go.m_SkinnedMeshRenderer != null
                || go.m_SpriteRenderer != null
                || go.m_Components.Length <= 1))
        {
            return;
        }

        var ownerFile = go.assetsFile;
        var ownerInfoDic = ownerFile?.ObjectInfoDic;
        for (int i = 0; i < go.m_Components.Length; i++)
        {
            var compPtr = go.m_Components[i];
            if (compPtr == null || compPtr.IsNull)
            {
                continue;
            }

            SerializedFile? sourceFile = compPtr.m_FileID == 0
                ? ownerFile
                : (compPtr.TryGetAssetsFile(out var extFile) ? extFile : null);

            var infoDic = ReferenceEquals(sourceFile, ownerFile) ? ownerInfoDic : sourceFile?.ObjectInfoDic;
            if (infoDic != null && infoDic.TryGetValue(compPtr.m_PathID, out var info) && info != null)
            {
                var classId = ClassIDTypeHelper.FromClassId(info.classID);
                switch (classId)
                {
                    case ClassIDType.Transform:
                    case ClassIDType.RectTransform:
                        if (go.m_Transform != null) continue;
                        break;
                    case ClassIDType.MeshRenderer:
                        if (go.m_MeshRenderer != null) continue;
                        break;
                    case ClassIDType.MeshFilter:
                        if (go.m_MeshFilter != null) continue;
                        break;
                    case ClassIDType.SkinnedMeshRenderer:
                        if (go.m_SkinnedMeshRenderer != null) continue;
                        break;
                    case ClassIDType.SpriteRenderer:
                        if (go.m_SpriteRenderer != null) continue;
                        break;
                    case ClassIDType.Animator:
                        if (go.m_Animator != null) continue;
                        break;
                    case ClassIDType.Animation:
                        if (go.m_Animation != null) continue;
                        break;
                    default:
                        continue;
                }
            }

            Component? comp = null;
            if (compPtr.m_FileID == 0 && ownerFile != null)
            {
                if (ownerFile.TryGetObject(compPtr.m_PathID, out var localObj))
                {
                    comp = localObj as Component;
                }
                else
                {
                    compPtr.TryGet(out comp);
                }
            }
            else
            {
                compPtr.TryGet(out comp);
            }

            if (comp == null)
            {
                continue;
            }

            switch (comp)
            {
                case Transform tr when go.m_Transform == null:
                    go.m_Transform = tr;
                    break;
                case MeshRenderer mr when go.m_MeshRenderer == null:
                    go.m_MeshRenderer = mr;
                    break;
                case MeshFilter mf when go.m_MeshFilter == null:
                    go.m_MeshFilter = mf;
                    break;
                case SkinnedMeshRenderer smr when go.m_SkinnedMeshRenderer == null:
                    go.m_SkinnedMeshRenderer = smr;
                    break;
                case SpriteRenderer sr when go.m_SpriteRenderer == null:
                    go.m_SpriteRenderer = sr;
                    break;
                case Animator animator when go.m_Animator == null:
                    go.m_Animator = animator;
                    break;
                case Animation animation when go.m_Animation == null:
                    go.m_Animation = animation;
                    break;
            }
        }
    }

    public SceneGlbExportResult ExportScene(
        IReadOnlyList<GameObject> rootGameObjects,
        SceneGlbExportOptions options,
        Func<Material, string, PPtr<Texture>?, Texture2D?>? textureResolver = null,
        Action<int, int, string>? progressCallback = null,
        CancellationToken cancellationToken = default,
        Func<Renderer, Mesh?>? meshResolver = null,
        Func<Renderer, Mesh, int, Material?>? materialResolver = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var sw = Stopwatch.StartNew();
        var runtimeDiagnostics = new List<ExportDiagnostic>();
        var runtimeDiagnosticsLock = new object();

        void RecordRuntimeDiagnostic(ExportDiagnostic diagnostic)
        {
            lock (runtimeDiagnosticsLock)
            {
                runtimeDiagnostics.Add(diagnostic);
            }
        }

        if (string.IsNullOrWhiteSpace(options.OutputPath))
        {
            sw.Stop();
            return BuildSceneFailureResult(
                options,
                string.Empty,
                rootGameObjects?.Count ?? 0,
                "Output file path must not be empty.",
                "SceneExportInvalidOptions",
                sw.ElapsedMilliseconds,
                runtimeDiagnostics);
        }

        if (rootGameObjects == null || rootGameObjects.Count == 0)
        {
            sw.Stop();
            return BuildSceneFailureResult(
                options,
                options.OutputPath,
                0,
                "No GameObjects were found in the selected scene.",
                "SceneExportNoGameObjects",
                sw.ElapsedMilliseconds,
                runtimeDiagnostics);
        }

        string fullOutputPath;
        try
        {
            fullOutputPath = Path.GetFullPath(options.OutputPath);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return BuildSceneFailureResult(
                options,
                options.OutputPath,
                rootGameObjects.Count,
                $"Invalid output path: {ex.Message}",
                "SceneExportInvalidPath",
                sw.ElapsedMilliseconds,
                runtimeDiagnostics);
        }

        string? writtenManifestPath = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 1. Optional opt-in static script-spawn resolution + pre-resolved modular stage attachments.
            SceneScriptSpawnAnalysisResult? spawnAnalysis = options.PreComputedScriptSpawnAnalysis;
            IReadOnlyList<SceneScriptSpawnAttachment>? spawnAttachments = options.PreResolvedScriptSpawnAttachments;
            if (options.ResolveStaticScriptSpawns)
            {
                progressCallback?.Invoke(3, 100, $"Analyzing static script spawns for '{options.SceneName}'...");
                if (spawnAnalysis == null)
                {
                    var analysisOptions = options.ScriptSpawnAnalysisOptions ?? new SceneScriptSpawnAnalysisOptions
                    {
                        IncludeInactiveGameObjects = options.IncludeInactive,
                        MaxSpawnedInstances = options.MaxScriptSpawnInstances
                    };
                    spawnAnalysis = AnalyzeScriptSpawns(rootGameObjects, analysisOptions, cancellationToken);
                }

                var analyzedAttachments = spawnAnalysis.ToModelConverterAttachments();
                if (spawnAttachments is { Count: > 0 })
                {
                    var merged = new List<SceneScriptSpawnAttachment>(spawnAttachments.Count + analyzedAttachments.Count);
                    merged.AddRange(spawnAttachments);
                    merged.AddRange(analyzedAttachments);
                    spawnAttachments = merged;
                }
                else
                {
                    spawnAttachments = analyzedAttachments;
                }
            }

            // 2. Collect SCENE-11 diagnostics (inactive objects, unsupported components, missing assets, externals).
            var missingAssetsTracker = new MissingAssetTracker();
            var unsupportedComponents = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var skippedInactiveObjects = 0;

            InspectSceneForDiagnostics(
                rootGameObjects,
                options.IncludeInactive,
                options.ExportCamerasAndLights,
                unsupportedComponents,
                missingAssetsTracker,
                ref skippedInactiveObjects,
                cancellationToken);

            // Wrap resolvers so missing meshes/materials/textures and per-asset resolver exceptions
            // are captured cleanly without silently aborting the scene export.
            Func<Renderer, Mesh?> trackedMeshResolver = renderer =>
            {
                Mesh? resolved = null;
                if (meshResolver != null)
                {
                    try
                    {
                        resolved = meshResolver(renderer);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        string ownerName = string.Empty;
                        if (renderer?.m_GameObject != null && renderer.m_GameObject.TryGet(out var ownerGo) && ownerGo != null)
                        {
                            ownerName = ownerGo.m_Name ?? string.Empty;
                        }
                        RecordRuntimeDiagnostic(new ExportDiagnostic
                        {
                            Severity = ExportDiagnosticSeverity.Error,
                            Outcome = ExportItemOutcome.Failed,
                            Code = "MeshResolverError",
                            AssetType = "Mesh",
                            AssetName = ownerName,
                            SourceFile = renderer?.assetsFile?.fileName ?? string.Empty,
                            PathId = renderer?.m_PathID ?? 0,
                            Message = $"Mesh resolver failed for renderer on '{ownerName}': {ex.Message}"
                        });
                    }
                }
                if (resolved == null && renderer != null)
                {
                    RecordMissingMeshIfNeeded(renderer, missingAssetsTracker);
                }
                return resolved;
            };

            Func<Renderer, Mesh, int, Material?> trackedMaterialResolver = (renderer, mesh, slotIndex) =>
            {
                Material? resolved = null;
                if (materialResolver != null)
                {
                    try
                    {
                        resolved = materialResolver(renderer, mesh, slotIndex);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        string ownerName = string.Empty;
                        if (renderer?.m_GameObject != null && renderer.m_GameObject.TryGet(out var ownerGo) && ownerGo != null)
                        {
                            ownerName = ownerGo.m_Name ?? string.Empty;
                        }
                        RecordRuntimeDiagnostic(new ExportDiagnostic
                        {
                            Severity = ExportDiagnosticSeverity.Error,
                            Outcome = ExportItemOutcome.Failed,
                            Code = "MaterialResolverError",
                            AssetType = "Material",
                            AssetName = ownerName,
                            SourceFile = renderer?.assetsFile?.fileName ?? string.Empty,
                            PathId = renderer?.m_PathID ?? 0,
                            FieldOrResource = string.Create(CultureInfo.InvariantCulture, $"m_Materials[{slotIndex}]"),
                            Message = $"Material resolver failed for slot {slotIndex} on '{ownerName}': {ex.Message}"
                        });
                    }
                }
                if (resolved == null && renderer != null)
                {
                    RecordMissingMaterialIfNeeded(renderer, slotIndex, missingAssetsTracker);
                }
                return resolved;
            };

            Func<Material, string, PPtr<Texture>?, Texture2D?> trackedTextureResolver = (material, propName, texPtr) =>
            {
                Texture2D? resolved = null;
                if (textureResolver != null)
                {
                    try
                    {
                        resolved = textureResolver(material, propName, texPtr);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        RecordRuntimeDiagnostic(new ExportDiagnostic
                        {
                            Severity = ExportDiagnosticSeverity.Error,
                            Outcome = ExportItemOutcome.Failed,
                            Code = "TextureResolverError",
                            AssetType = "Texture2D",
                            AssetName = material?.m_Name ?? string.Empty,
                            SourceFile = material?.assetsFile?.fileName ?? string.Empty,
                            PathId = texPtr?.m_PathID ?? material?.m_PathID ?? 0,
                            FieldOrResource = propName ?? string.Empty,
                            Message = $"Texture resolver failed for '{material?.m_Name}'.'{propName}': {ex.Message}"
                        });
                    }
                }
                if (resolved == null && texPtr != null && !texPtr.IsNull && !texPtr.TryGet(out _))
                {
                    var sourceFile = ResolvePPtrSourceFileName(material?.assetsFile, texPtr.m_FileID);
                    missingAssetsTracker.Add("Texture", texPtr.m_PathID, sourceFile, material?.m_Name ?? string.Empty);
                }
                return resolved;
            };

            progressCallback?.Invoke(8, 100, $"Converting scene '{options.SceneName}'...");
            var effectiveMaxSpawnInstances = spawnAttachments is { Count: > 0 }
                ? Math.Max(options.MaxScriptSpawnInstances, spawnAttachments.Count)
                : options.MaxScriptSpawnInstances;
            var conversionOptions = new SceneConversionOptions
            {
                SelectedClips = options.SelectedClips,
                LodExportMode = options.LodMode,
                IncludeCamerasAndLights = options.ExportCamerasAndLights,
                SkipDisabledCamerasAndLights = options.SkipDisabledRenderers,
                IncludeNodeProvenanceExtras = true,
                HideAuxiliaryAndShadowOnlyRenderers = options.HideAuxiliaryAndShadowOnlyRenderers,
                ScriptSpawnAttachments = spawnAttachments,
                MaxScriptSpawnInstances = effectiveMaxSpawnInstances,
                EnableTempSpillStorage = true
            };

            var terrainAuxTextures = new List<ImportedTexture>();
            using var terrainAuxScope = TerrainMeshConverter.PushAuxiliaryTextureSink(terrainAuxTextures);
            using var converted = ModelConverter.CreateForScene(
                sceneName: options.SceneName,
                rootGameObjects: rootGameObjects,
                imageFormat: options.ImageFormat,
                includeInactive: options.IncludeInactive,
                includeAnimations: options.IncludeAnimations,
                textureResolver: trackedTextureResolver,
                progressCallback: (done, total, status) =>
                {
                    var pct = total > 0 ? 8 + (int)((double)done / total * 72.0) : 45;
                    progressCallback?.Invoke(Math.Clamp(pct, 8, 80), 100, status);
                },
                cancellationToken: cancellationToken,
                meshResolver: trackedMeshResolver,
                materialResolver: trackedMaterialResolver,
                skipDisabledRenderers: options.SkipDisabledRenderers,
                sceneOptions: conversionOptions);
            terrainAuxScope.Dispose();
            if (terrainAuxTextures.Count > 0)
            {
                var existingTexNames = new HashSet<string>(
                    converted.TextureList.Where(static t => !string.IsNullOrEmpty(t?.Name)).Select(static t => t.Name),
                    StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < terrainAuxTextures.Count; i++)
                {
                    var auxTex = terrainAuxTextures[i];
                    if (auxTex != null && !string.IsNullOrEmpty(auxTex.Name) && existingTexNames.Add(auxTex.Name))
                    {
                        converted.TextureList.Add(auxTex);
                    }
                }
            }
            converted.IncludeSelectedAssets(options.SelectedMaterials, options.SelectedTextures, cancellationToken);

            ReleaseProcessedSceneMeshes(rootGameObjects, options.SceneSerializedFiles);
            options.OnConversionCompleted?.Invoke();
            if (conversionOptions.EnableTempSpillStorage)
            {
                SkiaSharp.SKGraphics.PurgeAllCaches();
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progressCallback?.Invoke(85, 100, $"Writing {Path.GetFileName(fullOutputPath)} with glTF instancing...");

            var gltfExporter = new GltfExporter(
                binary: options.Binary,
                scaleFactor: options.ScaleFactor,
                exportSkins: options.ExportSkins,
                exportAnimations: options.IncludeAnimations,
                exportBlendShape: options.ExportBlendShape,
                enableInstancing: options.EnableInstancing)
            {
                ReleaseImportedBuffersAfterEncode = true
            };
            gltfExporter.Export(converted, fullOutputPath);
            var stats = gltfExporter.LastExportStats;
            converted.Dispose();

            List<ExportDiagnostic> capturedRuntimeDiagnostics;
            lock (runtimeDiagnosticsLock)
            {
                capturedRuntimeDiagnostics = new List<ExportDiagnostic>(runtimeDiagnostics);
            }

            var computedManifest = BuildSceneExportManifest(
                options,
                fullOutputPath,
                rootGameObjects,
                converted,
                stats,
                skippedInactiveObjects,
                missingAssetsTracker,
                unsupportedComponents,
                spawnAnalysis,
                capturedRuntimeDiagnostics,
                out var outcomeStatus,
                out var reportDiagnostics,
                out var skippedCount,
                out var partialCount,
                out var failedCount);

            SceneExportManifest? manifest = null;
            if (options.WriteManifest)
            {
                progressCallback?.Invoke(94, 100, "Writing scene reconstruction manifest (.manifest.json)...");
                manifest = computedManifest;
                var manifestPath = GetManifestPathForOutput(fullOutputPath);
                try
                {
                    using var manifestStream = new FileStream(
                        manifestPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: 64 * 1024,
                        FileOptions.SequentialScan);
                    JsonSerializer.Serialize(manifestStream, manifest, ManifestJsonOptions);
                }
                catch
                {
                    TryDeletePartialFile(manifestPath);
                    throw;
                }
                writtenManifestPath = manifestPath;
            }

            sw.Stop();
            progressCallback?.Invoke(100, 100, "Scene export complete.");
            var shaderFallbackCount = computedManifest.ShaderResolutions.Count(static r => r.RequiresFallbackDiagnostic);
            var summary = BuildRichSummaryMessage(
                Path.GetFileName(fullOutputPath),
                stats,
                converted.SkippedLodRendererCount,
                converted.HiddenAuxiliaryRendererCount,
                converted.AttachedScriptSpawnCount,
                shaderFallbackCount,
                writtenManifestPath);

            var exportedCount = Math.Max(1, stats.TotalNodes > 0 ? stats.TotalNodes : rootGameObjects.Count);
            var report = BuildSceneExportReport(
                options,
                fullOutputPath,
                outcomeStatus,
                sw.ElapsedMilliseconds,
                exportedCount: exportedCount,
                skippedCount: skippedCount,
                partialCount: partialCount,
                failedCount: failedCount,
                cancelledCount: 0,
                missingDependencies: computedManifest.MissingDependencies,
                diagnostics: reportDiagnostics);

            return new SceneGlbExportResult
            {
                Success = true,
                Status = outcomeStatus,
                IsPartial = outcomeStatus == ExportOutcomeStatus.Partial,
                OutputPath = fullOutputPath,
                ManifestPath = writtenManifestPath,
                Manifest = manifest,
                SceneName = options.SceneName,
                RootGameObjectCount = rootGameObjects.Count,
                SkippedLodRendererCount = converted.SkippedLodRendererCount,
                HiddenAuxiliaryRendererCount = converted.HiddenAuxiliaryRendererCount,
                AttachedScriptSpawnCount = converted.AttachedScriptSpawnCount,
                SkippedInactiveObjectCount = skippedInactiveObjects,
                Stats = stats,
                Report = report,
                SummaryMessage = summary
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            TryDeletePartialFile(fullOutputPath);
            if (!string.IsNullOrEmpty(writtenManifestPath))
            {
                TryDeletePartialFile(writtenManifestPath);
            }
            if (options.ThrowOnCancellation)
            {
                throw;
            }

            List<ExportDiagnostic> capturedRuntimeDiagnostics;
            lock (runtimeDiagnosticsLock)
            {
                capturedRuntimeDiagnostics = new List<ExportDiagnostic>(runtimeDiagnostics);
            }
            return BuildSceneCancelledResult(
                options,
                fullOutputPath,
                rootGameObjects.Count,
                sw.ElapsedMilliseconds,
                capturedRuntimeDiagnostics);
        }
        catch (Exception ex)
        {
            sw.Stop();
            TryDeletePartialFile(fullOutputPath);
            if (!string.IsNullOrEmpty(writtenManifestPath))
            {
                TryDeletePartialFile(writtenManifestPath);
            }

            List<ExportDiagnostic> capturedRuntimeDiagnostics;
            lock (runtimeDiagnosticsLock)
            {
                capturedRuntimeDiagnostics = new List<ExportDiagnostic>(runtimeDiagnostics);
            }
            return BuildSceneFailureResult(
                options,
                fullOutputPath,
                rootGameObjects.Count,
                ex.Message,
                "SceneExportError",
                sw.ElapsedMilliseconds,
                capturedRuntimeDiagnostics);
        }
    }

    private static SceneExportManifest BuildSceneExportManifest(
        SceneGlbExportOptions options,
        string fullOutputPath,
        IReadOnlyList<GameObject> rootGameObjects,
        ModelConverter converted,
        GltfExportStatistics stats,
        int skippedInactiveObjects,
        MissingAssetTracker missingAssetsTracker,
        SortedDictionary<string, int> unsupportedComponents,
        SceneScriptSpawnAnalysisResult? spawnAnalysis,
        IReadOnlyList<ExportDiagnostic> runtimeDiagnostics,
        out ExportOutcomeStatus outcomeStatus,
        out List<ExportDiagnostic> unifiedDiagnostics,
        out int skippedCount,
        out int partialCount,
        out int failedCount)
    {
        var resolvedDeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missingDeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (options.ResolvedDependencies != null)
        {
            foreach (var d in options.ResolvedDependencies)
            {
                if (!string.IsNullOrWhiteSpace(d))
                {
                    resolvedDeps.Add(d);
                }
            }
        }

        if (options.MissingDependencies != null)
        {
            foreach (var d in options.MissingDependencies)
            {
                if (!string.IsNullOrWhiteSpace(d))
                {
                    missingDeps.Add(d);
                }
            }
        }

        // If caller did not pass pre-computed dependency lists, infer directly from scene SerializedFiles' m_Externals.
        if (resolvedDeps.Count == 0 && missingDeps.Count == 0)
        {
            var sceneFiles = new HashSet<SerializedFile>();
            if (options.SceneSerializedFiles != null)
            {
                foreach (var sf in options.SceneSerializedFiles)
                {
                    if (sf != null)
                    {
                        sceneFiles.Add(sf);
                    }
                }
            }

            foreach (var go in rootGameObjects)
            {
                if (go?.assetsFile != null)
                {
                    sceneFiles.Add(go.assetsFile);
                }
            }

            var loadedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sf in sceneFiles)
            {
                if (!string.IsNullOrWhiteSpace(sf.fileName))
                {
                    loadedNames.Add(sf.fileName);
                }

                if (sf.assetsManager != null)
                {
                    foreach (var loaded in SnapshotAssetsFiles(sf.assetsManager))
                    {
                        if (!string.IsNullOrWhiteSpace(loaded?.fileName))
                        {
                            loadedNames.Add(loaded.fileName);
                        }
                    }
                }
            }

            foreach (var sf in sceneFiles)
            {
                if (sf.m_Externals == null)
                {
                    continue;
                }

                for (var i = 0; i < sf.m_Externals.Count; i++)
                {
                    var ext = sf.m_Externals[i];
                    if (ext == null)
                    {
                        continue;
                    }

                    var extName = NormalizeExternalLeafName(
                        !string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : ext.pathName);
                    if (string.IsNullOrWhiteSpace(extName) || IsStreamingSidecarExternal(extName))
                    {
                        continue;
                    }

                    if (loadedNames.Contains(extName))
                    {
                        resolvedDeps.Add(extName);
                    }
                    else if (!IsBuiltInVirtualResourceExternal(extName))
                    {
                        missingDeps.Add(extName);
                    }
                }
            }
        }

        foreach (var r in resolvedDeps)
        {
            missingDeps.Remove(r);
        }

        var scriptSpawnsSection = new SceneExportScriptSpawnsSection();
        if (spawnAnalysis != null)
        {
            for (var i = 0; i < spawnAnalysis.ResolvedSpawns.Count; i++)
            {
                var s = spawnAnalysis.ResolvedSpawns[i];
                scriptSpawnsSection.Resolved.Add(new SceneExportResolvedScriptSpawnEntry
                {
                    GameObjectPath = s.OwnerGameObjectPath ?? string.Empty,
                    OwnerPathId = s.OwnerPathId,
                    ScriptClass = s.ScriptClass ?? string.Empty,
                    FieldPath = s.FieldPath ?? string.Empty,
                    TargetFileName = s.TargetFileName ?? string.Empty,
                    TargetPathId = s.TargetPathId,
                    TargetGuid = s.TargetGuid ?? string.Empty,
                    TargetAssetPath = s.TargetAssetPath ?? string.Empty,
                    SourceKind = s.SourceKind.ToString(),
                    Confidence = s.Confidence.ToString(),
                    ConfirmedByMonoIl = s.ConfirmedByMonoIl,
                    Attached = s.ResolvedPrefabRoot != null
                });
            }

            for (var i = 0; i < spawnAnalysis.UnresolvedDynamicSpawners.Count; i++)
            {
                var h = spawnAnalysis.UnresolvedDynamicSpawners[i];
                var candidates = h.CandidateReferences
                    .Where(static c => !string.IsNullOrWhiteSpace(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static c => c, StringComparer.Ordinal)
                    .ToList();

                scriptSpawnsSection.UnresolvedDynamicSpawners.Add(new SceneExportUnresolvedDynamicSpawnerEntry
                {
                    GameObjectPath = h.OwnerGameObjectPath ?? string.Empty,
                    ScriptClass = h.ScriptClass ?? string.Empty,
                    FieldPath = h.FieldPath ?? string.Empty,
                    CandidateTargets = candidates,
                    Confidence = h.Confidence.ToString(),
                    Reason = h.Reason ?? string.Empty
                });
            }

            scriptSpawnsSection.Resolved.Sort(static (a, b) =>
            {
                var cmp = string.CompareOrdinal(a.GameObjectPath, b.GameObjectPath);
                if (cmp != 0) return cmp;
                cmp = string.CompareOrdinal(a.ScriptClass, b.ScriptClass);
                if (cmp != 0) return cmp;
                return string.CompareOrdinal(a.FieldPath, b.FieldPath);
            });

            scriptSpawnsSection.UnresolvedDynamicSpawners.Sort(static (a, b) =>
            {
                var cmp = string.CompareOrdinal(a.GameObjectPath, b.GameObjectPath);
                if (cmp != 0) return cmp;
                cmp = string.CompareOrdinal(a.ScriptClass, b.ScriptClass);
                if (cmp != 0) return cmp;
                return string.CompareOrdinal(a.FieldPath, b.FieldPath);
            });
        }

        var orderedResolvedDeps = resolvedDeps.OrderBy(static s => s, StringComparer.Ordinal).ToList();
        var orderedMissingDeps = missingDeps.OrderBy(static s => s, StringComparer.Ordinal).ToList();
        var missingAssetsList = missingAssetsTracker.ToDeterministicList();
        var materialDiagnosticsList = stats.MaterialDiagnostics.ToList();
        var shaderResolutionsList = converted.MaterialShaderResolutions
            .OrderBy(static r => r.MaterialName, StringComparer.Ordinal)
            .ToList();

        int standardPbrShaderCount = 0;
        int knownCustomShaderCount = 0;
        int genericFallbackShaderCount = 0;
        int unresolvedShaderCount = 0;
        for (var i = 0; i < shaderResolutionsList.Count; i++)
        {
            switch (shaderResolutionsList[i].ResolutionKind)
            {
                case MaterialShaderResolutionKind.StandardPbr:
                    standardPbrShaderCount++;
                    break;
                case MaterialShaderResolutionKind.KnownCustomMapping:
                    knownCustomShaderCount++;
                    break;
                case MaterialShaderResolutionKind.GenericPropertyFallback:
                    genericFallbackShaderCount++;
                    break;
                case MaterialShaderResolutionKind.UnresolvedShaderFallback:
                    unresolvedShaderCount++;
                    break;
            }
        }

        unifiedDiagnostics = new List<ExportDiagnostic>(
            runtimeDiagnostics.Count + missingAssetsList.Count + orderedMissingDeps.Count + unsupportedComponents.Count + materialDiagnosticsList.Count + shaderResolutionsList.Count);
        for (var i = 0; i < runtimeDiagnostics.Count; i++)
        {
            unifiedDiagnostics.Add(runtimeDiagnostics[i]);
        }

        for (var i = 0; i < missingAssetsList.Count; i++)
        {
            var missing = missingAssetsList[i];
            unifiedDiagnostics.Add(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Warning,
                Outcome = ExportItemOutcome.Partial,
                Code = "MissingSceneAsset",
                AssetType = missing.AssetType,
                AssetName = missing.OwnerGameObject,
                SourceFile = missing.SourceFile,
                PathId = missing.PathId,
                Message = $"Referenced {missing.AssetType} (PathID={missing.PathId}, source='{missing.SourceFile}') for '{missing.OwnerGameObject}' could not be resolved."
            });
        }

        for (var i = 0; i < orderedMissingDeps.Count; i++)
        {
            var dep = orderedMissingDeps[i];
            unifiedDiagnostics.Add(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Warning,
                Outcome = ExportItemOutcome.Partial,
                Code = "MissingSceneDependency",
                AssetType = "SerializedFile",
                AssetName = dep,
                SourceFile = dep,
                Message = $"External dependency '{dep}' referenced by scene '{options.SceneName}' could not be loaded."
            });
        }

        for (var i = 0; i < materialDiagnosticsList.Count; i++)
        {
            var md = materialDiagnosticsList[i];
            if (md.Mode == MaterialConversionMode.BasicFallback)
            {
                unifiedDiagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "MaterialBasicFallback",
                    AssetType = "Material",
                    AssetName = md.MaterialName,
                    FieldOrResource = md.ShaderName,
                    Message = $"Material '{md.MaterialName}' (shader '{md.ShaderName}') exported using basic fallback shading."
                });
            }
        }

        for (var i = 0; i < shaderResolutionsList.Count; i++)
        {
            var resolution = shaderResolutionsList[i];
            if (!resolution.RequiresFallbackDiagnostic)
            {
                continue;
            }

            var diag = resolution.ToExportDiagnostic();
            if (diag != null)
            {
                unifiedDiagnostics.Add(diag);
            }
        }

        int unsupportedTotal = 0;
        foreach (var kvp in unsupportedComponents)
        {
            unsupportedTotal += kvp.Value;
            unifiedDiagnostics.Add(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Info,
                Outcome = ExportItemOutcome.Skipped,
                Code = "UnsupportedSceneComponent",
                AssetType = kvp.Key,
                TotalCount = kvp.Value,
                Message = string.Create(CultureInfo.InvariantCulture, $"{kvp.Value} '{kvp.Key}' component(s) are not representable in glTF and were skipped.")
            });
        }

        skippedCount = skippedInactiveObjects
            + converted.SkippedLodRendererCount
            + converted.HiddenAuxiliaryRendererCount
            + unsupportedTotal;
        partialCount = 0;
        failedCount = 0;
        for (var i = 0; i < unifiedDiagnostics.Count; i++)
        {
            switch (unifiedDiagnostics[i].Outcome)
            {
                case ExportItemOutcome.Partial:
                    partialCount++;
                    break;
                case ExportItemOutcome.Failed:
                    failedCount++;
                    break;
            }
        }

        var exportedCount = Math.Max(1, stats.TotalNodes > 0 ? stats.TotalNodes : rootGameObjects.Count);
        outcomeStatus = ExportReport.ComputeOutcomeStatus(
            exportedCount: exportedCount,
            skippedCount: skippedCount,
            partialCount: partialCount,
            failedCount: failedCount);

        var buildIdentity = ExportBuildIdentity.Resolve(typeof(SceneGlbExporter).Assembly);

        return new SceneExportManifest
        {
            Status = outcomeStatus,
            ExporterVersion = buildIdentity.DisplayVersion,
            CommitHash = buildIdentity.CommitHash,
            BuildChannel = buildIdentity.BuildChannel,
            SceneName = options.SceneName ?? string.Empty,
            ScenePath = options.ScenePath ?? string.Empty,
            BuildIndex = options.BuildIndex,
            AdditionalScenes = options.AdditionalSceneNames != null
                ? options.AdditionalSceneNames.Where(static n => !string.IsNullOrWhiteSpace(n)).ToList()
                : new List<string>(),
            OutputGlbPath = options.RelativeManifestPaths ? Path.GetFileName(fullOutputPath) : fullOutputPath,
            ExportTimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Options = new SceneExportManifestOptions
            {
                IncludeInactive = options.IncludeInactive,
                LodMode = options.LodMode.ToString(),
                ExportCamerasAndLights = options.ExportCamerasAndLights,
                HideAuxiliaryAndShadowOnlyRenderers = options.HideAuxiliaryAndShadowOnlyRenderers,
                PreferredStagePresetName = options.PreferredStagePresetName ?? string.Empty,
                ResolveStaticScriptSpawns = options.ResolveStaticScriptSpawns,
                WriteManifest = options.WriteManifest,
                IncludeAnimations = options.IncludeAnimations,
                ExportSkins = options.ExportSkins,
                ExportBlendShape = options.ExportBlendShape,
                EnableInstancing = options.EnableInstancing
            },
            Statistics = new SceneExportManifestStatistics
            {
                Nodes = stats.TotalNodes,
                Meshes = stats.UniqueGltfMeshes,
                TotalMeshInstances = stats.TotalMeshInstances,
                UniqueGeometryCount = stats.UniqueGeometryBuffers,
                InstancedNodes = stats.ReusedGeometryCount,
                Materials = stats.MaterialsCount,
                ApproximatedMaterials = stats.ApproximatedMaterialsCount,
                FallbackMaterials = stats.FallbackMaterialsCount,
                StandardPbrShaderMaterials = standardPbrShaderCount,
                KnownCustomShaderMaterials = knownCustomShaderCount,
                GenericFallbackShaderMaterials = genericFallbackShaderCount,
                UnresolvedShaderMaterials = unresolvedShaderCount,
                Textures = stats.TexturesCount,
                Cameras = stats.CamerasCount,
                Lights = stats.LightsCount,
                SkippedLodRenderers = converted.SkippedLodRendererCount,
                HiddenAuxiliaryRenderers = converted.HiddenAuxiliaryRendererCount,
                AttachedScriptSpawns = converted.AttachedScriptSpawnCount,
                SkippedInactiveObjects = skippedInactiveObjects
            },
            ResolvedDependencies = orderedResolvedDeps,
            MissingDependencies = orderedMissingDeps,
            MissingAssets = missingAssetsList,
            UnsupportedComponents = new SortedDictionary<string, int>(unsupportedComponents, StringComparer.Ordinal),
            MaterialDiagnostics = materialDiagnosticsList,
            ShaderResolutions = shaderResolutionsList,
            Diagnostics = unifiedDiagnostics,
            ScriptSpawns = scriptSpawnsSection
        };
    }

    private static ExportReport BuildSceneExportReport(
        SceneGlbExportOptions options,
        string outputPath,
        ExportOutcomeStatus status,
        long elapsedMs,
        int exportedCount,
        int skippedCount,
        int partialCount,
        int failedCount,
        int cancelledCount,
        IReadOnlyList<string>? missingDependencies,
        IReadOnlyList<ExportDiagnostic> diagnostics)
    {
        var identity = ExportBuildIdentity.Resolve(typeof(SceneGlbExporter).Assembly);
        var outputDir = string.Empty;
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            try
            {
                outputDir = Path.GetDirectoryName(outputPath) ?? string.Empty;
            }
            catch
            {
                outputDir = string.Empty;
            }
        }

        return new ExportReport
        {
            Operation = options.Binary ? "SceneGlbExport" : "SceneGltfExport",
            Status = status,
            ExporterVersion = identity.DisplayVersion,
            CommitHash = identity.CommitHash,
            BuildChannel = identity.BuildChannel,
            ElapsedMs = elapsedMs,
            InputPath = options.ScenePath ?? string.Empty,
            OutputDirectory = outputDir,
            Options = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["binary"] = options.Binary.ToString(),
                ["enableInstancing"] = options.EnableInstancing.ToString(),
                ["exportCamerasAndLights"] = options.ExportCamerasAndLights.ToString(),
                ["includeAnimations"] = options.IncludeAnimations.ToString(),
                ["includeInactive"] = options.IncludeInactive.ToString(),
                ["lodMode"] = options.LodMode.ToString(),
                ["outputPath"] = outputPath ?? string.Empty,
                ["sceneName"] = options.SceneName ?? string.Empty,
                ["writeManifest"] = options.WriteManifest.ToString()
            },
            ExportedCount = exportedCount,
            SkippedCount = skippedCount,
            PartialCount = partialCount,
            FailedCount = failedCount,
            CancelledCount = cancelledCount,
            MissingDependencies = missingDependencies != null ? new List<string>(missingDependencies) : new List<string>(),
            Diagnostics = new List<ExportDiagnostic>(diagnostics)
        };
    }

    private static SceneGlbExportResult BuildSceneFailureResult(
        SceneGlbExportOptions options,
        string outputPath,
        int rootCount,
        string errorMessage,
        string code,
        long elapsedMs,
        IReadOnlyList<ExportDiagnostic> existingDiagnostics)
    {
        var diagnostics = new List<ExportDiagnostic>(existingDiagnostics.Count + 1);
        diagnostics.AddRange(existingDiagnostics);
        diagnostics.Add(new ExportDiagnostic
        {
            Severity = ExportDiagnosticSeverity.Error,
            Outcome = ExportItemOutcome.Failed,
            Code = code,
            AssetType = "Scene",
            AssetName = options.SceneName ?? string.Empty,
            SourceFile = options.ScenePath ?? string.Empty,
            Message = errorMessage
        });

        int failedCount = 0;
        for (int i = 0; i < diagnostics.Count; i++)
        {
            if (diagnostics[i].Outcome == ExportItemOutcome.Failed)
            {
                failedCount++;
            }
        }

        var report = BuildSceneExportReport(
            options,
            outputPath,
            ExportOutcomeStatus.Failed,
            elapsedMs,
            exportedCount: 0,
            skippedCount: 0,
            partialCount: 0,
            failedCount: Math.Max(1, failedCount),
            cancelledCount: 0,
            missingDependencies: options.MissingDependencies,
            diagnostics: diagnostics);

        return new SceneGlbExportResult
        {
            Success = false,
            Status = ExportOutcomeStatus.Failed,
            IsPartial = false,
            OutputPath = outputPath ?? string.Empty,
            SceneName = options.SceneName ?? string.Empty,
            RootGameObjectCount = rootCount,
            Report = report,
            ErrorMessage = errorMessage
        };
    }

    private static SceneGlbExportResult BuildSceneCancelledResult(
        SceneGlbExportOptions options,
        string outputPath,
        int rootCount,
        long elapsedMs,
        IReadOnlyList<ExportDiagnostic> existingDiagnostics)
    {
        const string message = "Scene export cancelled.";
        var diagnostics = new List<ExportDiagnostic>(existingDiagnostics.Count + 1);
        diagnostics.AddRange(existingDiagnostics);
        diagnostics.Add(new ExportDiagnostic
        {
            Severity = ExportDiagnosticSeverity.Warning,
            Outcome = ExportItemOutcome.Cancelled,
            Code = "ExportCancelled",
            AssetType = "Scene",
            AssetName = options.SceneName ?? string.Empty,
            SourceFile = options.ScenePath ?? string.Empty,
            Message = message
        });

        int failedCount = 0;
        for (int i = 0; i < diagnostics.Count; i++)
        {
            if (diagnostics[i].Outcome == ExportItemOutcome.Failed)
            {
                failedCount++;
            }
        }

        var report = BuildSceneExportReport(
            options,
            outputPath,
            ExportOutcomeStatus.Cancelled,
            elapsedMs,
            exportedCount: 0,
            skippedCount: 0,
            partialCount: 0,
            failedCount: failedCount,
            cancelledCount: 1,
            missingDependencies: options.MissingDependencies,
            diagnostics: diagnostics);

        return new SceneGlbExportResult
        {
            Success = false,
            Status = ExportOutcomeStatus.Cancelled,
            IsPartial = false,
            OutputPath = outputPath ?? string.Empty,
            SceneName = options.SceneName ?? string.Empty,
            RootGameObjectCount = rootCount,
            Report = report,
            ErrorMessage = message
        };
    }

    private static string BuildRichSummaryMessage(
        string outputFileName,
        GltfExportStatistics stats,
        int skippedLodRenderers,
        int hiddenAuxiliaryRenderers,
        int attachedScriptSpawns,
        int shaderFallbackCount,
        string? manifestPath)
    {
        var baseSummary = stats.BuildSummary(outputFileName);
        var extras = new List<string>();
        if (stats.CamerasCount > 0)
        {
            extras.Add($"{stats.CamerasCount:N0} camera(s)");
        }
        if (stats.LightsCount > 0)
        {
            extras.Add($"{stats.LightsCount:N0} light(s)");
        }
        if (skippedLodRenderers > 0)
        {
            extras.Add($"{skippedLodRenderers:N0} LOD renderer(s) filtered");
        }
        if (hiddenAuxiliaryRenderers > 0)
        {
            extras.Add($"{hiddenAuxiliaryRenderers:N0} proxy/shadow node(s) hidden");
        }
        if (attachedScriptSpawns > 0)
        {
            extras.Add($"{attachedScriptSpawns:N0} script-spawned prefab(s) attached");
        }
        if (shaderFallbackCount > 0)
        {
            extras.Add($"{shaderFallbackCount:N0} shader fallback/approximated material(s)");
        }
        if (!string.IsNullOrWhiteSpace(manifestPath))
        {
            extras.Add($"manifest: {Path.GetFileName(manifestPath)}");
        }

        return extras.Count > 0
            ? $"{baseSummary} [{string.Join(", ", extras)}]"
            : baseSummary;
    }

    private static void InspectSceneForDiagnostics(
        IReadOnlyList<GameObject> rootGameObjects,
        bool includeInactive,
        bool exportCamerasAndLights,
        SortedDictionary<string, int> unsupportedComponents,
        MissingAssetTracker missingAssets,
        ref int skippedInactiveObjects,
        CancellationToken cancellationToken)
    {
        var visited = new HashSet<GameObject>();
        var stack = new Stack<(GameObject Go, bool AncestorInactive)>();
        SerializedFile[]? cachedAssetsFiles = null;
        for (var i = rootGameObjects.Count - 1; i >= 0; i--)
        {
            var root = rootGameObjects[i];
            if (root != null)
            {
                if (cachedAssetsFiles == null && root.assetsFile?.assetsManager != null)
                {
                    cachedAssetsFiles = SnapshotAssetsFiles(root.assetsFile.assetsManager);
                }
                stack.Push((root, false));
            }
        }

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (go, ancestorInactive) = stack.Pop();
            if (go == null || !visited.Add(go))
            {
                continue;
            }

            EnsureGameObjectComponentsLinked(go);

            var isSelfOrAncestorInactive = ancestorInactive || !go.m_IsActive;
            if (!includeInactive && isSelfOrAncestorInactive)
            {
                skippedInactiveObjects++;
                // Continue walking children only to count inactive subtree members if already linked.
                PushTransformChildren(go.m_Transform, ancestorInactive: true, stack, ref cachedAssetsFiles);
                continue;
            }

            if (go.m_Components != null)
            {
                for (var i = 0; i < go.m_Components.Length; i++)
                {
                    var compPtr = go.m_Components[i];
                    if (compPtr == null || compPtr.IsNull)
                    {
                        continue;
                    }

                    var compType = ResolveComponentClassType(go, compPtr);
                    if (compType == ClassIDType.UnknownType)
                    {
                        continue;
                    }

                    var isSupported = AlwaysSupportedSceneComponentTypes.Contains(compType)
                        || (exportCamerasAndLights && (compType == ClassIDType.Camera || compType == ClassIDType.Light));
                    if (!isSupported)
                    {
                        var className = compType.ToString();
                        unsupportedComponents.TryGetValue(className, out var count);
                        unsupportedComponents[className] = count + 1;
                    }
                }
            }

            PushTransformChildren(go.m_Transform, ancestorInactive: false, stack, ref cachedAssetsFiles);
        }
    }

    private static void PushTransformChildren(
        Transform? transform,
        bool ancestorInactive,
        Stack<(GameObject Go, bool AncestorInactive)> stack,
        ref SerializedFile[]? cachedAssetsFiles)
    {
        var children = transform?.m_Children;
        if (children == null || children.Length == 0)
        {
            return;
        }

        for (var i = children.Length - 1; i >= 0; i--)
        {
            var childPtr = children[i];
            if (childPtr == null || childPtr.IsNull)
            {
                continue;
            }

            if (!childPtr.TryGet(out var childTr) || childTr == null)
            {
                if (transform?.assetsFile?.assetsManager != null)
                {
                    cachedAssetsFiles ??= SnapshotAssetsFiles(transform.assetsFile.assetsManager);
                    foreach (var sf in cachedAssetsFiles)
                    {
                        if (sf.TryGetObject(childPtr.m_PathID, out var obj) && obj is Transform foundTr)
                        {
                            childTr = foundTr;
                            break;
                        }
                    }
                }
            }

            if (childTr?.m_GameObject != null
                && !childTr.m_GameObject.IsNull
                && childTr.m_GameObject.TryGet(out var childGo)
                && childGo != null)
            {
                stack.Push((childGo, ancestorInactive));
            }
        }
    }

    private static ClassIDType ResolveComponentClassType(GameObject owner, PPtr<Component> compPtr)
    {
        SerializedFile? targetFile = null;
        if (compPtr.m_FileID == 0)
        {
            targetFile = owner.assetsFile;
        }
        else
        {
            compPtr.TryGetAssetsFile(out targetFile);
        }

        // Fast metadata-only lookup: avoid lazily materializing unsupported components
        // (MonoBehaviour, Collider, AudioSource, ParticleSystem, etc.) just to read their ClassID.
        if (targetFile != null)
        {
            if (targetFile.TryGetObject(compPtr.m_PathID, out var materializedObj) && materializedObj != null)
            {
                return materializedObj.type;
            }

            if (targetFile.ObjectInfoDic != null
                && targetFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var info)
                && info != null)
            {
                return ClassIDTypeHelper.FromClassId(info.classID);
            }
        }

        var manager = owner.assetsFile?.assetsManager;
        if (manager?.ProjectIndex != null)
        {
            var fileName = ResolvePPtrSourceFileName(owner.assetsFile, compPtr.m_FileID);
            if (!string.IsNullOrEmpty(fileName)
                && manager.ProjectIndex.TryGetIndexByUniqueId($"{fileName}#{compPtr.m_PathID}", out var idx))
            {
                return manager.ProjectIndex.Arena.GetType(idx);
            }
        }

        if (compPtr.TryGet(out var comp) && comp != null)
        {
            return comp.type;
        }

        return ClassIDType.UnknownType;
    }

    public static void ReleaseProcessedSceneMeshes(
        IReadOnlyList<GameObject>? rootGameObjects,
        IReadOnlyList<SerializedFile>? sceneSerializedFiles)
    {
        var filesToScan = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
        if (sceneSerializedFiles != null)
        {
            for (int i = 0; i < sceneSerializedFiles.Count; i++)
            {
                var sf = sceneSerializedFiles[i];
                if (sf != null)
                {
                    filesToScan.Add(sf);
                }
            }
        }

        if (rootGameObjects != null)
        {
            for (int i = 0; i < rootGameObjects.Count; i++)
            {
                var sf = rootGameObjects[i]?.assetsFile;
                if (sf != null)
                {
                    filesToScan.Add(sf);
                    if (sf.assetsManager != null)
                    {
                        var allLoaded = SnapshotAssetsFiles(sf.assetsManager);
                        for (int j = 0; j < allLoaded.Length; j++)
                        {
                            if (allLoaded[j] != null)
                            {
                                filesToScan.Add(allLoaded[j]);
                            }
                        }
                    }
                }
            }
        }

        foreach (var sf in filesToScan)
        {
            var objs = sf.SnapshotObjects();
            for (int i = 0; i < objs.Length; i++)
            {
                if (objs[i] is Mesh mesh)
                {
                    mesh.ReleaseProcessedData();
                }
            }
        }
    }

    private static void RecordMissingMeshIfNeeded(Renderer renderer, MissingAssetTracker tracker)
    {
        if (renderer == null)
        {
            return;
        }

        PPtr<Mesh>? meshPtr = null;
        SerializedFile? ownerFile = renderer.assetsFile;
        string ownerGoName = string.Empty;
        GameObject? go = null;

        if (renderer.m_GameObject != null && renderer.m_GameObject.TryGet(out go) && go != null)
        {
            ownerGoName = go.m_Name ?? string.Empty;
        }

        if (renderer is SkinnedMeshRenderer smr)
        {
            meshPtr = smr.m_Mesh;
        }
        else if (go != null)
        {
            EnsureGameObjectComponentsLinked(go);
            if (go.m_MeshFilter != null)
            {
                meshPtr = go.m_MeshFilter.m_Mesh;
                ownerFile = go.m_MeshFilter.assetsFile ?? ownerFile;
            }
        }

        if (meshPtr != null && !meshPtr.IsNull && !meshPtr.TryGet(out _))
        {
            var sourceFile = ResolvePPtrSourceFileName(ownerFile, meshPtr.m_FileID);
            tracker.Add("Mesh", meshPtr.m_PathID, sourceFile, ownerGoName);
        }
    }

    private static void RecordMissingMaterialIfNeeded(Renderer renderer, int slotIndex, MissingAssetTracker tracker)
    {
        if (renderer?.m_Materials == null || slotIndex < 0 || slotIndex >= renderer.m_Materials.Length)
        {
            return;
        }

        var matPtr = renderer.m_Materials[slotIndex];
        if (matPtr == null || matPtr.IsNull || matPtr.TryGet(out _))
        {
            return;
        }

        string ownerGoName = string.Empty;
        if (renderer.m_GameObject != null && renderer.m_GameObject.TryGet(out var go) && go != null)
        {
            ownerGoName = go.m_Name ?? string.Empty;
        }

        var sourceFile = ResolvePPtrSourceFileName(renderer.assetsFile, matPtr.m_FileID);
        tracker.Add("Material", matPtr.m_PathID, sourceFile, ownerGoName);
    }

    private static string ResolvePPtrSourceFileName(SerializedFile? ownerFile, int fileId)
    {
        if (ownerFile == null)
        {
            return string.Empty;
        }

        if (fileId == 0)
        {
            return ownerFile.fileName ?? string.Empty;
        }

        if (fileId > 0 && ownerFile.m_Externals != null && fileId - 1 < ownerFile.m_Externals.Count)
        {
            var ext = ownerFile.m_Externals[fileId - 1];
            if (ext != null)
            {
                return NormalizeExternalLeafName(
                    !string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : ext.pathName);
            }
        }

        return ownerFile.fileName ?? string.Empty;
    }

    private sealed class MissingAssetTracker
    {
        private readonly HashSet<(string AssetType, long PathId, string SourceFile)> _seen = new();
        private readonly List<SceneExportMissingAsset> _items = new();
        private readonly object _lock = new();

        public void Add(string assetType, long pathId, string sourceFile, string ownerGameObject)
        {
            var safeType = assetType ?? string.Empty;
            var safeFile = sourceFile ?? string.Empty;
            lock (_lock)
            {
                if (_seen.Add((safeType, pathId, safeFile)))
                {
                    _items.Add(new SceneExportMissingAsset
                    {
                        AssetType = safeType,
                        PathId = pathId,
                        SourceFile = safeFile,
                        OwnerGameObject = ownerGameObject ?? string.Empty
                    });
                }
            }
        }

        public List<SceneExportMissingAsset> ToDeterministicList()
        {
            lock (_lock)
            {
                return _items
                    .OrderBy(static x => x.AssetType, StringComparer.Ordinal)
                    .ThenBy(static x => x.SourceFile, StringComparer.Ordinal)
                    .ThenBy(static x => x.PathId)
                    .ToList();
            }
        }
    }

    private static SerializedFile[] SnapshotAssetsFiles(AssetsManager? manager)
    {
        if (manager == null)
        {
            return Array.Empty<SerializedFile>();
        }

        lock (manager.loadLock)
        {
            return manager.assetsFileList.ToArray();
        }
    }

    private static bool IsStreamingSidecarExternal(string fileName)
    {
        return fileName.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".resource", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBuiltInVirtualResourceExternal(string fileName)
    {
        return UnityBuiltInVirtualResources.Contains(fileName);
    }

    private static string? ResolveExistingPath(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        try
        {
            return File.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    private static string SafeGetFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private static List<GameObject> CollectDistinctRoots(IReadOnlyList<SerializedFile> files, bool includeInactive)
    {
        var roots = new List<GameObject>();
        var seen = new HashSet<GameObject>();
        foreach (var file in files)
        {
            foreach (var go in CollectRootGameObjectsFromSerializedFile(file, includeInactive))
            {
                if (seen.Add(go))
                {
                    roots.Add(go);
                }
            }
        }
        return roots;
    }

    private static List<GameObject> SnapshotGameObjects(SerializedFile serializedFile)
    {
        var result = new List<GameObject>();
        var seen = new HashSet<GameObject>();

        // Prefer the immutable ObjectInfo table + thread-safe TryGetObject: lazy materialization / LRU eviction
        // may mutate the Objects list concurrently on other threads.
        var infos = serializedFile.m_Objects;
        if (infos != null && infos.Count > 0)
        {
            foreach (var info in infos)
            {
                if (info == null || info.classID != (int)ClassIDType.GameObject)
                {
                    continue;
                }

                if (serializedFile.TryGetObject(info.m_PathID, out var obj) && obj is GameObject go && seen.Add(go))
                {
                    result.Add(go);
                }
            }

            if (result.Count > 0)
            {
                return result;
            }
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                result.Clear();
                seen.Clear();
                foreach (var obj in serializedFile.Objects.ToArray())
                {
                    if (obj is GameObject go && seen.Add(go))
                    {
                        result.Add(go);
                    }
                }
                break;
            }
            catch (InvalidOperationException)
            {
                // Collection mutated during snapshot; retry.
            }
            catch (ArgumentException)
            {
                // Collection mutated during ToArray copy; retry.
            }
        }

        return result;
    }

    private static bool IsRootGameObject(GameObject go, HashSet<GameObject> fileGameObjects)
    {
        if (go.m_Transform == null)
        {
            return true;
        }

        var fatherPtr = go.m_Transform.m_Father;
        return fatherPtr == null
            || fatherPtr.IsNull
            || !fatherPtr.TryGet(out var father)
            || father == null
            || !father.m_GameObject.TryGet(out var parentGo)
            || parentGo == null
            || !fileGameObjects.Contains(parentGo);
    }

    public static int ScoreStagePresetName(string? nameOrSuffix)
    {
        if (string.IsNullOrWhiteSpace(nameOrSuffix))
        {
            return 0;
        }

        var tokens = nameOrSuffix.Split(new[] { '_', '-', ' ', '.' }, StringSplitOptions.RemoveEmptyEntries);
        var score = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.StartsWith("SPECIAL", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("EVENT", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("DESTROY", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("BROKEN", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("RUIN", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("BATTLE", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("BOSS", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("DEBUG", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("TEST", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("TEMP", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("DUMMY", StringComparison.OrdinalIgnoreCase))
            {
                score -= 100;
                continue;
            }

            if (string.Equals(token, "DEFAULT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "NORMAL", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "STANDARD", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "COMMON", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "BASE", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "MAIN", StringComparison.OrdinalIgnoreCase))
            {
                score += 40;
            }
            else if (string.Equals(token, "NOON", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "DAY", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "DAYTIME", StringComparison.OrdinalIgnoreCase))
            {
                score += 35;
            }
            else if (string.Equals(token, "MORNING", StringComparison.OrdinalIgnoreCase))
            {
                score += 25;
            }
            else if (string.Equals(token, "EVENING", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "SUNSET", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "DUSK", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "TWILIGHT", StringComparison.OrdinalIgnoreCase))
            {
                score -= 5;
            }
            else if (string.Equals(token, "NIGHT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "MIDNIGHT", StringComparison.OrdinalIgnoreCase))
            {
                score -= 20;
            }
            else if (string.Equals(token, "CLEAR", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "SUNNY", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "FINE", StringComparison.OrdinalIgnoreCase))
            {
                score += 25;
            }
            else if (string.Equals(token, "CLOUD", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "CLOUDY", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "OVERCAST", StringComparison.OrdinalIgnoreCase))
            {
                score -= 10;
            }
            else if (string.Equals(token, "RAIN", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "RAINY", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "STORM", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "THUNDER", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "SNOW", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "FOG", StringComparison.OrdinalIgnoreCase))
            {
                score -= 20;
            }
        }

        return score;
    }

    public static bool IsAutoStagePresetSelection(string? preferredPresetName)
    {
        if (string.IsNullOrWhiteSpace(preferredPresetName))
        {
            return true;
        }

        var trimmed = preferredPresetName.Trim();
        return trimmed.Equals("Auto", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Auto (Day / Normal)", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Auto (Default)", StringComparison.OrdinalIgnoreCase);
    }

    public static int ScoreStagePresetName(string? nameOrSuffix, string? preferredPresetName)
    {
        return ScoreStagePresetName(nameOrSuffix, nameOrSuffix, preferredPresetName, out _);
    }

    private static int ScoreStagePresetName(
        string? fullName,
        string? suffix,
        string? preferredPresetName,
        out bool matchedPreferred)
    {
        matchedPreferred = false;
        var baseScore = ScoreStagePresetName(suffix);
        if (IsAutoStagePresetSelection(preferredPresetName))
        {
            return baseScore;
        }

        var wanted = preferredPresetName!.Trim();
        var candidateFull = fullName?.Trim() ?? string.Empty;
        var candidateSuffix = suffix?.Trim() ?? string.Empty;

        if ((!string.IsNullOrEmpty(candidateFull) && candidateFull.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(candidateSuffix) && candidateSuffix.Equals(wanted, StringComparison.OrdinalIgnoreCase)))
        {
            matchedPreferred = true;
            return 10000 + baseScore;
        }

        var wantedTokens = wanted.Split(new[] { '_', '-', ' ', '.', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (wantedTokens.Length == 0)
        {
            return baseScore;
        }

        var candidateTokens = (!string.IsNullOrEmpty(candidateSuffix) ? candidateSuffix : candidateFull)
            .Split(new[] { '_', '-', ' ', '.', '/' }, StringSplitOptions.RemoveEmptyEntries);

        var exactMatches = 0;
        var substringMatches = 0;
        for (var i = 0; i < wantedTokens.Length; i++)
        {
            var wt = wantedTokens[i];
            var foundExact = false;
            var foundSub = false;
            for (var c = 0; c < candidateTokens.Length; c++)
            {
                if (candidateTokens[c].Equals(wt, StringComparison.OrdinalIgnoreCase))
                {
                    foundExact = true;
                    break;
                }
                if (candidateTokens[c].Contains(wt, StringComparison.OrdinalIgnoreCase))
                {
                    foundSub = true;
                }
            }

            if (foundExact)
            {
                exactMatches++;
            }
            else if (foundSub || candidateFull.Contains(wt, StringComparison.OrdinalIgnoreCase))
            {
                substringMatches++;
            }
        }

        var totalMatched = exactMatches + substringMatches;
        if (totalMatched == wantedTokens.Length)
        {
            matchedPreferred = true;
            return 5000 + exactMatches * 250 + substringMatches * 100 + baseScore;
        }

        if (totalMatched > 0)
        {
            matchedPreferred = true;
            return exactMatches * 400 + substringMatches * 150 + baseScore;
        }

        return baseScore;
    }

    public static List<SceneScriptSpawnAttachment> ResolveCompanionStagePresetAttachments(
        IReadOnlyList<GameObject> sceneRootGameObjects,
        IReadOnlyList<(string StageStem, IReadOnlyList<SerializedFile> CompanionFiles)> stageCompanionGroups,
        AssemblyLoader? assemblyLoader = null,
        CancellationToken cancellationToken = default,
        Func<MonoBehaviour, OrderedDictionary?>? customFieldProvider = null,
        string? preferredStagePresetName = null)
    {
        var attachments = new List<SceneScriptSpawnAttachment>();
        if (sceneRootGameObjects == null || sceneRootGameObjects.Count == 0 || stageCompanionGroups == null || stageCompanionGroups.Count == 0)
        {
            return attachments;
        }

        // Discover active scene root & optional structural category anchor Transforms in the base scene.
        Transform? defaultAnchor = null;
        var categoryAnchors = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);

        static bool IsUsableAnchorTransform(GameObject? go, Transform? tr)
        {
            if (go == null || tr == null || !go.m_IsActive)
            {
                return false;
            }

            return MathF.Abs(tr.m_LocalScale.X) > 1e-5f
                && MathF.Abs(tr.m_LocalScale.Y) > 1e-5f
                && MathF.Abs(tr.m_LocalScale.Z) > 1e-5f;
        }

        static string ClassifyStageCategory(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return "Model";
            }

            if (name.Contains("SKYDOME", StringComparison.OrdinalIgnoreCase) || name.Equals("Sky", StringComparison.OrdinalIgnoreCase))
            {
                return "Skydome";
            }

            if (name.Contains("VARIANT", StringComparison.OrdinalIgnoreCase))
            {
                return "Variant";
            }

            if (name.EndsWith("_Light", StringComparison.OrdinalIgnoreCase)
                || name.Contains("_Light_", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Light", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Lights", StringComparison.OrdinalIgnoreCase))
            {
                return "Light";
            }

            if (name.EndsWith("_Effect", StringComparison.OrdinalIgnoreCase)
                || name.Contains("_Effect_", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Effect", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Effects", StringComparison.OrdinalIgnoreCase))
            {
                return "Effect";
            }

            return "Model";
        }

        for (var i = 0; i < sceneRootGameObjects.Count; i++)
        {
            var rootGo = sceneRootGameObjects[i];
            if (rootGo == null)
            {
                continue;
            }

            EnsureGameObjectComponentsLinked(rootGo);
            if (defaultAnchor == null && IsUsableAnchorTransform(rootGo, rootGo.m_Transform))
            {
                defaultAnchor = rootGo.m_Transform;
            }

            if (string.Equals(rootGo.m_Name, "SceneRoot", StringComparison.OrdinalIgnoreCase)
                && IsUsableAnchorTransform(rootGo, rootGo.m_Transform))
            {
                defaultAnchor = rootGo.m_Transform;
            }

            if (rootGo.m_Transform?.m_Children != null && IsUsableAnchorTransform(rootGo, rootGo.m_Transform))
            {
                foreach (var childPtr in rootGo.m_Transform.m_Children)
                {
                    if (childPtr == null || childPtr.IsNull || !childPtr.TryGet(out var childTr) || childTr == null)
                    {
                        continue;
                    }

                    if (!childTr.m_GameObject.TryGet(out var childGo) || childGo == null)
                    {
                        continue;
                    }

                    EnsureGameObjectComponentsLinked(childGo);
                    if (!IsUsableAnchorTransform(childGo, childTr))
                    {
                        continue;
                    }

                    var cname = childGo.m_Name ?? string.Empty;
                    if (cname.Equals("StageModel", StringComparison.OrdinalIgnoreCase) || cname.Equals("Model", StringComparison.OrdinalIgnoreCase))
                    {
                        categoryAnchors.TryAdd("Model", childTr);
                    }
                    else if (cname.Equals("Variant", StringComparison.OrdinalIgnoreCase) || cname.Equals("Variants", StringComparison.OrdinalIgnoreCase))
                    {
                        categoryAnchors.TryAdd("Variant", childTr);
                    }
                    else if (cname.Equals("Skydome", StringComparison.OrdinalIgnoreCase))
                    {
                        categoryAnchors.TryAdd("Skydome", childTr);
                    }
                    else if (cname.Equals("Light", StringComparison.OrdinalIgnoreCase) || cname.Equals("Lights", StringComparison.OrdinalIgnoreCase))
                    {
                        categoryAnchors.TryAdd("Light", childTr);
                    }
                    else if (cname.Equals("Effect", StringComparison.OrdinalIgnoreCase) || cname.Equals("Effects", StringComparison.OrdinalIgnoreCase))
                    {
                        categoryAnchors.TryAdd("Effect", childTr);
                    }
                }
            }
        }

        defaultAnchor ??= sceneRootGameObjects.FirstOrDefault(static g => g?.m_Transform != null)?.m_Transform;

        var seenAttachedPrefabs = new HashSet<(string FileName, long PathId)>();

        static GameObject ClimbToLocalPrefabRoot(GameObject go)
        {
            EnsureGameObjectComponentsLinked(go);
            var currentGo = go;
            var currentTr = go.m_Transform;
            var visited = new HashSet<Transform>();
            while (currentTr != null && visited.Add(currentTr))
            {
                var fatherPtr = currentTr.m_Father;
                if (fatherPtr == null || fatherPtr.IsNull || !fatherPtr.TryGet(out var fatherTr) || fatherTr == null)
                {
                    break;
                }

                if (!fatherTr.m_GameObject.TryGet(out var fatherGo) || fatherGo == null || !ReferenceEquals(fatherGo.assetsFile, go.assetsFile))
                {
                    break;
                }

                EnsureGameObjectComponentsLinked(fatherGo);
                currentGo = fatherGo;
                currentTr = fatherTr;
            }

            return currentGo;
        }

        static void EnsurePrefabSubtreeComponentsLinked(GameObject rootGo)
        {
            EnsureGameObjectComponentsLinked(rootGo);
            if (rootGo.m_Transform == null)
            {
                return;
            }

            var stack = new Stack<Transform>();
            var visited = new HashSet<Transform>();
            stack.Push(rootGo.m_Transform);
            while (stack.Count > 0)
            {
                var tr = stack.Pop();
                if (tr == null || !visited.Add(tr))
                {
                    continue;
                }

                if (tr.m_GameObject != null && !tr.m_GameObject.IsNull && tr.m_GameObject.TryGet(out var go) && go != null)
                {
                    EnsureGameObjectComponentsLinked(go);
                }

                if (tr.m_Children != null)
                {
                    for (var i = 0; i < tr.m_Children.Length; i++)
                    {
                        var childPtr = tr.m_Children[i];
                        if (childPtr != null && !childPtr.IsNull && childPtr.TryGet(out var childTr) && childTr != null)
                        {
                            stack.Push(childTr);
                        }
                    }
                }
            }
        }

        OrderedDictionary? ReadScriptableObjectFields(MonoBehaviour mb)
        {
            if (customFieldProvider != null)
            {
                try
                {
                    var custom = customFieldProvider(mb);
                    if (custom != null)
                    {
                        return custom;
                    }
                }
                catch
                {
                }
            }

            if (mb.serializedType?.m_Type?.m_Nodes is { Count: > 0 } _)
            {
                try
                {
                    return mb.ToType(mb.serializedType.m_Type);
                }
                catch
                {
                }
            }

            if (assemblyLoader != null)
            {
                try
                {
                    var converted = mb.ConvertToTypeTree(assemblyLoader);
                    if (converted?.m_Nodes is { Count: > 0 })
                    {
                        return mb.ToType(converted);
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        void CollectPrefabsFromPresetFields(
            MonoBehaviour ownerSo,
            IDictionary dict,
            int fieldDepth,
            int soDepth,
            HashSet<(string FileName, long PathId)> visitedSo,
            List<(GameObject PrefabRoot, string PresetName)> collected)
        {
            if (fieldDepth > 8)
            {
                return;
            }

            if (dict.Contains("m_FileID") && dict.Contains("m_PathID"))
            {
                try
                {
                    var fileId = Convert.ToInt32(dict["m_FileID"], CultureInfo.InvariantCulture);
                    var pathId = Convert.ToInt64(dict["m_PathID"], CultureInfo.InvariantCulture);
                    if (pathId != 0 && ownerSo.assetsFile != null)
                    {
                        var pptr = new PPtr<AssetStudio.Object>(fileId, pathId, ownerSo.assetsFile);
                        if (pptr.TryGet(out var targetObj) && targetObj != null)
                        {
                            if (targetObj is GameObject targetGo)
                            {
                                collected.Add((ClimbToLocalPrefabRoot(targetGo), ownerSo.m_Name ?? string.Empty));
                            }
                            else if (targetObj is Component targetComp
                                && targetComp.m_GameObject != null
                                && !targetComp.m_GameObject.IsNull
                                && targetComp.m_GameObject.TryGet(out var compGo)
                                && compGo != null)
                            {
                                collected.Add((ClimbToLocalPrefabRoot(compGo), ownerSo.m_Name ?? string.Empty));
                            }
                            else if (soDepth < 2
                                && targetObj is MonoBehaviour nestedSo
                                && (nestedSo.m_GameObject == null || nestedSo.m_GameObject.IsNull)
                                && visitedSo.Add((nestedSo.assetsFile?.fileName ?? string.Empty, nestedSo.m_PathID)))
                            {
                                var nestedFields = ReadScriptableObjectFields(nestedSo);
                                if (nestedFields != null)
                                {
                                    CollectPrefabsFromPresetFields(nestedSo, nestedFields, 0, soDepth + 1, visitedSo, collected);
                                }
                            }
                        }
                    }
                }
                catch
                {
                }
                return;
            }

            foreach (DictionaryEntry entry in dict)
            {
                var key = entry.Key?.ToString() ?? string.Empty;
                if (key == "m_GameObject" || key == "m_Enabled" || key == "m_Script" || key == "m_Name")
                {
                    continue;
                }

                var val = entry.Value;
                if (val is IDictionary subDict)
                {
                    CollectPrefabsFromPresetFields(ownerSo, subDict, fieldDepth + 1, soDepth, visitedSo, collected);
                }
                else if (val is IEnumerable list && val is not string && val is not byte[])
                {
                    foreach (var item in list)
                    {
                        if (item is IDictionary itemDict)
                        {
                            CollectPrefabsFromPresetFields(ownerSo, itemDict, fieldDepth + 1, soDepth, visitedSo, collected);
                        }
                    }
                }
            }
        }

        for (var g = 0; g < stageCompanionGroups.Count; g++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (stageStem, companionFiles) = stageCompanionGroups[g];
            if (string.IsNullOrWhiteSpace(stageStem) || stageStem.Length < 6 || companionFiles == null)
            {
                continue;
            }

            var prefix = stageStem + "_";
            for (var f = 0; f < companionFiles.Count; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var companionSf = companionFiles[f];
                if (companionSf == null)
                {
                    continue;
                }

                foreach (var go in SnapshotGameObjects(companionSf))
                {
                    EnsureGameObjectComponentsLinked(go);
                }

                AssetStudio.Object[] objsSnapshot;
                lock (companionSf)
                {
                    objsSnapshot = companionSf.Objects != null ? companionSf.Objects.ToArray() : Array.Empty<AssetStudio.Object>();
                }

                var candidatePresets = new List<(MonoBehaviour Preset, int Score)>();
                for (var o = 0; o < objsSnapshot.Length; o++)
                {
                    if (objsSnapshot[o] is MonoBehaviour mb
                        && (mb.m_GameObject == null || mb.m_GameObject.IsNull)
                        && !string.IsNullOrWhiteSpace(mb.m_Name)
                        && mb.m_Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        var suffix = mb.m_Name.Substring(prefix.Length);
                        var score = ScoreStagePresetName(mb.m_Name, suffix, preferredStagePresetName, out _);
                        candidatePresets.Add((mb, score));
                    }
                }

                candidatePresets.Sort(static (a, b) =>
                {
                    var cmp = b.Score.CompareTo(a.Score);
                    return cmp != 0 ? cmp : string.Compare(a.Preset.m_Name, b.Preset.m_Name, StringComparison.OrdinalIgnoreCase);
                });

                var resolvedForFile = new List<(GameObject PrefabRoot, string PresetName)>();
                for (var p = 0; p < candidatePresets.Count; p++)
                {
                    var preset = candidatePresets[p].Preset;
                    var fields = ReadScriptableObjectFields(preset);
                    if (fields == null || fields.Count == 0)
                    {
                        continue;
                    }

                    var visitedSo = new HashSet<(string, long)>
                    {
                        (preset.assetsFile?.fileName ?? string.Empty, preset.m_PathID)
                    };
                    CollectPrefabsFromPresetFields(preset, fields, 0, 0, visitedSo, resolvedForFile);
                    if (resolvedForFile.Count > 0)
                    {
                        break;
                    }
                }

                // Fallback when TypeTree is stripped and IL2CPP/Mono assemblies were not loaded:
                // select at most one highest-scored root prefab per structural category to prevent stacking variants.
                if (resolvedForFile.Count == 0)
                {
                    var fileRoots = CollectRootGameObjectsWithInactiveFallback(new[] { companionSf }, out _);
                    var bestByCategory = new Dictionary<string, (GameObject Root, int Score)>(StringComparer.OrdinalIgnoreCase);
                    for (var r = 0; r < fileRoots.Count; r++)
                    {
                        var root = fileRoots[r];
                        if (root == null)
                        {
                            continue;
                        }

                        var rName = root.m_Name ?? string.Empty;
                        var suffix = rName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                            ? rName.Substring(prefix.Length)
                            : rName;
                        var score = ScoreStagePresetName(rName, suffix, preferredStagePresetName, out var matchedPreferred);
                        if (!matchedPreferred && score < -50)
                        {
                            continue;
                        }

                        var cat = ClassifyStageCategory(rName);
                        if (!bestByCategory.TryGetValue(cat, out var prev)
                            || score > prev.Score
                            || (score == prev.Score && string.Compare(rName, prev.Root.m_Name, StringComparison.OrdinalIgnoreCase) < 0))
                        {
                            bestByCategory[cat] = (root, score);
                        }
                    }

                    foreach (var kvp in bestByCategory.OrderBy(static k => k.Key, StringComparer.Ordinal))
                    {
                        resolvedForFile.Add((kvp.Value.Root, "FallbackCategoryPreset"));
                    }
                }

                for (var r = 0; r < resolvedForFile.Count; r++)
                {
                    var (prefabRoot, presetName) = resolvedForFile[r];
                    if (prefabRoot == null)
                    {
                        continue;
                    }

                    var dedupKey = (prefabRoot.assetsFile?.fileName ?? string.Empty, prefabRoot.m_PathID);
                    if (!seenAttachedPrefabs.Add(dedupKey))
                    {
                        continue;
                    }

                    EnsurePrefabSubtreeComponentsLinked(prefabRoot);
                    var category = ClassifyStageCategory(prefabRoot.m_Name);
                    var anchor = categoryAnchors.TryGetValue(category, out var catAnchor) ? catAnchor : defaultAnchor;

                    attachments.Add(new SceneScriptSpawnAttachment
                    {
                        AnchorTransform = anchor,
                        AnchorTransformPathId = anchor?.m_PathID ?? 0,
                        PrefabRoot = prefabRoot,
                        LocalPositionOffset = Vector3.Zero,
                        LocalRotationOffset = new Quaternion(0f, 0f, 0f, 1f),
                        LocalScaleMultiplier = Vector3.One,
                        ScriptClass = "StagePresetScriptableObject",
                        FieldPath = presetName,
                        SourceKind = "StagePresetBundle",
                        Confidence = "High",
                        TargetFileName = dedupKey.Item1,
                        TargetPathId = prefabRoot.m_PathID,
                        PreservePrefabRootName = true
                    });
                }
            }
        }

        return attachments;
    }

    private static void TryDeletePartialFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
