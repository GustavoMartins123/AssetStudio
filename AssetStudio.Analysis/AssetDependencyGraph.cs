using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.Analysis;

[JsonConverter(typeof(ScopedAssetKeyJsonConverter))]
public readonly record struct ScopedAssetKey : IComparable<ScopedAssetKey>
{
    internal static readonly StringComparison ScopeComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    internal static readonly StringComparer ScopeComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public string FileScopeKey { get; }
    public long PathId { get; }

    public ScopedAssetKey(string fileScopeKey, long pathId)
    {
        FileScopeKey = NormalizeFileScopeKey(fileScopeKey);
        PathId = pathId;
    }

    public string FormattedKey => string.Create(CultureInfo.InvariantCulture, $"{FileScopeKey}#{PathId}");

    public bool Equals(ScopedAssetKey other) =>
        PathId == other.PathId
        && string.Equals(FileScopeKey, other.FileScopeKey, ScopeComparison);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(FileScopeKey, ScopeComparer);
        hash.Add(PathId);
        return hash.ToHashCode();
    }

    public int CompareTo(ScopedAssetKey other)
    {
        int cmp = string.Compare(FileScopeKey, other.FileScopeKey, ScopeComparison);
        return cmp != 0 ? cmp : PathId.CompareTo(other.PathId);
    }

    public override string ToString() => FormattedKey;

    public static string NormalizeFileScopeKey(string? fileScopeKey)
    {
        if (string.IsNullOrWhiteSpace(fileScopeKey))
        {
            return "unknown";
        }

        return fileScopeKey.Trim().Replace('\\', '/');
    }

    public static bool TryParse(string? formattedKey, out ScopedAssetKey key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(formattedKey))
        {
            return false;
        }

        int sep = formattedKey.LastIndexOf('#');
        if (sep <= 0 || sep >= formattedKey.Length - 1)
        {
            return false;
        }

        string scopePart = formattedKey.Substring(0, sep);
        string pathPart = formattedKey.Substring(sep + 1);
        if (!long.TryParse(pathPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId))
        {
            return false;
        }

        key = new ScopedAssetKey(scopePart, pathId);
        return true;
    }
}

public sealed class ScopedAssetKeyJsonConverter : JsonConverter<ScopedAssetKey>
{
    public override ScopedAssetKey Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? raw = reader.GetString();
        if (!ScopedAssetKey.TryParse(raw, out var key))
        {
            throw new JsonException($"Invalid ScopedAssetKey value '{raw}'. Expected '{{fileScopeKey}}#{{pathId}}'.");
        }

        return key;
    }

    public override void Write(Utf8JsonWriter writer, ScopedAssetKey value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.FormattedKey);
    }
}

public enum DependencyEvidenceKind
{
    SerializedPPtr = 0,
    ExternalFileReference = 1,
    AddressablesCatalog = 2,
    TypeTreeReference = 3,
    HeuristicMatch = 4
}

public enum DependencyResolutionStatus
{
    Resolved = 0,
    Missing = 1,
    Ambiguous = 2,
    Incompatible = 3,
    Circular = 4
}

public enum AssetGroupingKind
{
    Hierarchy = 0,
    Material = 1,
    Skeleton = 2,
    Scene = 3,
    Prefab = 4,
    Container = 5
}

public sealed class AssetGraphNode
{
    public ScopedAssetKey Key { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string RelativeFilePath { get; init; } = string.Empty;
    public ClassIDType Type { get; init; }
    public string Name { get; init; } = string.Empty;
    public string ContainerPath { get; init; } = string.Empty;
    public long ByteSize { get; init; }
    public string? SceneOrPrefabGroup { get; internal set; }
    public string? MaterialGroup { get; internal set; }
    public string? SkeletonGroup { get; internal set; }
}

public sealed class AssetDependencyEdge
{
    public ScopedAssetKey Source { get; init; }
    public ScopedAssetKey? Target { get; init; }
    public IReadOnlyList<ScopedAssetKey> CandidateTargets { get; init; } = Array.Empty<ScopedAssetKey>();
    public DependencyEvidenceKind EvidenceKind { get; init; }
    public DependencyResolutionStatus ResolutionStatus { get; init; }
    public string RelationLabel { get; init; } = string.Empty;
    public string ExternalFileName { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;

    public bool IsProven =>
        EvidenceKind != DependencyEvidenceKind.HeuristicMatch
        && ResolutionStatus == DependencyResolutionStatus.Resolved;
}

public sealed class DependencyReferencePath
{
    public ScopedAssetKey From { get; init; }
    public ScopedAssetKey To { get; init; }
    public IReadOnlyList<AssetDependencyEdge> Edges { get; init; } = Array.Empty<AssetDependencyEdge>();
    public int HopCount => Edges.Count;
    public bool IsFullyProven => Edges.Count > 0 && Edges.All(static e => e.IsProven);
    public string Explanation { get; init; } = string.Empty;
}

public sealed class SharedResourceInfo
{
    public AssetGraphNode Node { get; init; } = null!;
    public int ConsumerCount { get; init; }
    public IReadOnlyList<ScopedAssetKey> ConsumerKeys { get; init; } = Array.Empty<ScopedAssetKey>();
}

public sealed class AssetNodeGroup
{
    public AssetGroupingKind GroupingKind { get; init; }
    public string GroupKey { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public IReadOnlyList<AssetGraphNode> Nodes { get; init; } = Array.Empty<AssetGraphNode>();
}

public sealed class AddressablesCatalogDependencyLink
{
    public string SourceBundleFileName { get; init; } = string.Empty;
    public string TargetBundleFileName { get; init; } = string.Empty;
    public string RelationLabel { get; init; } = "AddressablesDependency";
}

public sealed class DependencyGraphBuildOptions
{
    public string? BaseDirectory { get; set; }
    public bool IncludeTypeTreeReferences { get; set; } = true;
    public bool IncludeHeuristicMatches { get; set; }
    public bool IncludeHierarchyParentBackLinks { get; set; }
    public bool IncludeComponentOwnerBackLinks { get; set; }
    public IReadOnlyList<AddressablesCatalogDependencyLink>? AddressablesLinks { get; set; }
}

public sealed class AssetDependencyGraph
{
    public const int CurrentSchemaVersion = 1;

    private const int MaxTypeTreeWalkDepth = 32;
    private const int MaxTypeTreeWalkEntries = 100_000;
    private const int MaxPathSearchExpansions = 100_000;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter(),
            new ScopedAssetKeyJsonConverter()
        }
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        Converters =
        {
            new JsonStringEnumConverter(),
            new ScopedAssetKeyJsonConverter()
        }
    };

    private static readonly HashSet<ClassIDType> KnownNonComponentAssetTypes = new()
    {
        ClassIDType.GameObject,
        ClassIDType.Texture,
        ClassIDType.Texture2D,
        ClassIDType.Texture3D,
        ClassIDType.Cubemap,
        ClassIDType.RenderTexture,
        ClassIDType.CustomRenderTexture,
        ClassIDType.Texture2DArray,
        ClassIDType.CubemapArray,
        ClassIDType.SparseTexture,
        ClassIDType.ProceduralTexture,
        ClassIDType.MovieTexture,
        ClassIDType.WebCamTexture,
        ClassIDType.Mesh,
        ClassIDType.Material,
        ClassIDType.ProceduralMaterial,
        ClassIDType.Shader,
        ClassIDType.ComputeShader,
        ClassIDType.TextAsset,
        ClassIDType.AudioClip,
        ClassIDType.SampleClip,
        ClassIDType.VideoClip,
        ClassIDType.Font,
        ClassIDType.Sprite,
        ClassIDType.SpriteAtlas,
        ClassIDType.SpriteAtlasAsset,
        ClassIDType.Avatar,
        ClassIDType.AnimationClip,
        ClassIDType.AnimatorController,
        ClassIDType.AnimatorOverrideController,
        ClassIDType.RuntimeAnimatorController,
        ClassIDType.MonoScript,
        ClassIDType.TerrainData,
        ClassIDType.TerrainLayer,
        ClassIDType.AssetBundle,
        ClassIDType.ResourceManager,
        ClassIDType.PreloadData,
        ClassIDType.RenderSettings,
        ClassIDType.LightmapSettings,
        ClassIDType.LightProbes,
        ClassIDType.LightProbesLegacy,
        ClassIDType.PlayerSettings,
        ClassIDType.BuildSettings,
        ClassIDType.NavMeshData,
        ClassIDType.AudioMixer,
        ClassIDType.PhysicMaterial,
        ClassIDType.PhysicsMaterial2D,
        ClassIDType.LightingDataAsset,
        ClassIDType.ShaderVariantCollection
    };

    private static readonly HashSet<ClassIDType> TextureClassTypes = new()
    {
        ClassIDType.Texture,
        ClassIDType.Texture2D,
        ClassIDType.Texture3D,
        ClassIDType.Cubemap,
        ClassIDType.RenderTexture,
        ClassIDType.CustomRenderTexture,
        ClassIDType.Texture2DArray,
        ClassIDType.CubemapArray,
        ClassIDType.SparseTexture,
        ClassIDType.ProceduralTexture,
        ClassIDType.MovieTexture,
        ClassIDType.WebCamTexture,
        ClassIDType.BaseVideoTexture
    };

    private static readonly HashSet<ClassIDType> RendererClassTypes = new()
    {
        ClassIDType.Renderer,
        ClassIDType.MeshRenderer,
        ClassIDType.SkinnedMeshRenderer,
        ClassIDType.SpriteRenderer,
        ClassIDType.TrailRenderer,
        ClassIDType.LineRenderer,
        ClassIDType.ParticleSystemRenderer,
        ClassIDType.ParticleRenderer,
        ClassIDType.BillboardRenderer,
        ClassIDType.TilemapRenderer,
        ClassIDType.VFXRenderer,
        ClassIDType.ClothRenderer
    };

    private static readonly HashSet<string> TypeTreeSkipFieldNames = new(StringComparer.Ordinal)
    {
        "m_GameObject",
        "m_Script",
        "m_PrefabParentObject",
        "m_PrefabInternal",
        "m_PrefabInstance",
        "m_PrefabAsset",
        "m_CorrespondingSourceObject"
    };

    private static readonly string[] HeuristicTextureNameSuffixes =
    {
        "_albedo",
        "_diffuse",
        "_basecolor",
        "_basemap",
        "_maintex",
        "_normal",
        "_bump",
        "_roughness",
        "_metallic",
        "_ao",
        "_mask",
        "_emissive"
    };

    private readonly DependencyGraphBuildOptions _options;
    private readonly Dictionary<string, FileGraphRecord> _fileRecords = new(ScopedAssetKey.ScopeComparer);
    private readonly Dictionary<string, int> _fileParseCounts = new(ScopedAssetKey.ScopeComparer);
    private readonly Dictionary<ScopedAssetKey, AssetGraphNode> _nodes = new();
    private readonly Dictionary<ScopedAssetKey, List<AssetDependencyEdge>> _outgoingBySource = new();
    private readonly Dictionary<ScopedAssetKey, List<AssetDependencyEdge>> _incomingByTarget = new();
    private readonly Dictionary<ScopedAssetKey, List<AssetDependencyEdge>> _ambiguousByCandidate = new();
    private readonly List<AssetDependencyEdge> _allEdges = new();
    private readonly List<AssetDependencyEdge> _addressablesEdges = new();
    private readonly List<AssetDependencyEdge> _heuristicEdges = new();

    private AssetDependencyGraph(DependencyGraphBuildOptions options)
    {
        _options = options;
    }

    public int SchemaVersion => CurrentSchemaVersion;
    public int FileCount => _fileRecords.Count;
    public int NodeCount => _nodes.Count;
    public int EdgeCount => _allEdges.Count;
    public int RebuildCount { get; private set; }
    public int IncrementalUpdateCount { get; private set; }
    public int LastUpdatedFilesCount { get; private set; }
    public int LastReresolvedFilesCount { get; private set; }
    public int TotalFileParseCount { get; private set; }

    public IReadOnlyCollection<string> LoadedFileScopeKeys => _fileRecords.Keys;
    public IReadOnlyCollection<AssetGraphNode> Nodes => _nodes.Values;
    public IReadOnlyList<AssetDependencyEdge> Edges => _allEdges;

    public int GetFileParseCount(string fileScopeKey)
    {
        var normalized = ScopedAssetKey.NormalizeFileScopeKey(fileScopeKey);
        return _fileParseCounts.TryGetValue(normalized, out var count) ? count : 0;
    }

    public string GetFileScopeKey(SerializedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return ComputeFileScopeKey(file, _options.BaseDirectory);
    }

    public ScopedAssetKey GetAssetKey(Object asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.assetsFile == null)
        {
            throw new ArgumentException("Asset is not associated with a SerializedFile.", nameof(asset));
        }

        return new ScopedAssetKey(GetFileScopeKey(asset.assetsFile), asset.m_PathID);
    }

    public static string ComputeFileScopeKey(SerializedFile file, string? baseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(file);

        string sourcePath = !string.IsNullOrWhiteSpace(file.originalPath)
            ? file.originalPath
            : file.fullName ?? string.Empty;
        string normalizedSource = NormalizeRelativeOrCanonicalPath(sourcePath, baseDirectory);
        string fileName = !string.IsNullOrWhiteSpace(file.fileName)
            ? file.fileName.Trim().Replace('\\', '/')
            : ExtractFileName(normalizedSource);

        bool isStandalone = !string.IsNullOrWhiteSpace(file.originalPath)
            && !string.IsNullOrWhiteSpace(file.fullName)
            && string.Equals(
                file.fullName.Replace('\\', '/'),
                file.originalPath.Replace('\\', '/'),
                ScopedAssetKey.ScopeComparison);

        if (string.IsNullOrWhiteSpace(normalizedSource))
        {
            return ScopedAssetKey.NormalizeFileScopeKey(string.IsNullOrWhiteSpace(fileName) ? "unknown" : fileName);
        }

        if (isStandalone || string.IsNullOrWhiteSpace(fileName)
            || string.Equals(ExtractFileName(normalizedSource), fileName, ScopedAssetKey.ScopeComparison))
        {
            return ScopedAssetKey.NormalizeFileScopeKey(normalizedSource);
        }

        return ScopedAssetKey.NormalizeFileScopeKey($"{normalizedSource}::{fileName}");
    }

    public static AssetDependencyGraph Build(
        IReadOnlyList<SerializedFile> files,
        DependencyGraphBuildOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(files);

        var clonedOptions = CloneOptions(options);
        var graph = new AssetDependencyGraph(clonedOptions);

        int parsedCount = 0;
        for (int i = 0; i < files.Count; i++)
        {
            var file = files[i];
            if (file == null)
            {
                continue;
            }

            var record = graph.ExtractFileRecord(file);
            graph.UpsertFileRecord(record);
            parsedCount++;
        }

        foreach (var record in graph._fileRecords.Values)
        {
            graph.ResolveIntraFileEdges(record);
        }

        foreach (var record in graph._fileRecords.Values)
        {
            graph.ResolveCrossFileEdges(record);
        }

        graph.RebuildCount = 1;
        graph.IncrementalUpdateCount = 0;
        graph.LastUpdatedFilesCount = parsedCount;
        graph.LastReresolvedFilesCount = graph._fileRecords.Count;

        graph.FinalizeGraphState();
        return graph;
    }

    public void ApplyDelta(
        IReadOnlyList<SerializedFile>? addedOrUpdatedFiles,
        IEnumerable<string>? removedFileScopeKeys = null)
    {
        var affectedExternalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changedScopes = new HashSet<string>(ScopedAssetKey.ScopeComparer);
        var updatedScopes = new HashSet<string>(ScopedAssetKey.ScopeComparer);

        if (removedFileScopeKeys != null)
        {
            foreach (var rawScope in removedFileScopeKeys)
            {
                if (string.IsNullOrWhiteSpace(rawScope))
                {
                    continue;
                }

                var scope = ScopedAssetKey.NormalizeFileScopeKey(rawScope);
                if (_fileRecords.TryGetValue(scope, out var existing))
                {
                    CollectFileMatchNames(existing, affectedExternalNames);
                    RemoveFileRecord(scope);
                    changedScopes.Add(scope);
                }
            }
        }

        if (addedOrUpdatedFiles != null)
        {
            for (int i = 0; i < addedOrUpdatedFiles.Count; i++)
            {
                var file = addedOrUpdatedFiles[i];
                if (file == null)
                {
                    continue;
                }

                string scope = ComputeFileScopeKey(file, _options.BaseDirectory);
                if (_fileRecords.TryGetValue(scope, out var previous))
                {
                    CollectFileMatchNames(previous, affectedExternalNames);
                    RemoveFileRecord(scope);
                }

                var newRecord = ExtractFileRecord(file);
                UpsertFileRecord(newRecord);
                ResolveIntraFileEdges(newRecord);

                CollectFileMatchNames(newRecord, affectedExternalNames);
                changedScopes.Add(scope);
                updatedScopes.Add(scope);
            }
        }

        int reresolvedCount = 0;
        foreach (var record in _fileRecords.Values)
        {
            bool mustReresolve = updatedScopes.Contains(record.FileScopeKey)
                || NeedsCrossFileReresolution(record, changedScopes, affectedExternalNames);

            if (mustReresolve)
            {
                ResolveCrossFileEdges(record);
                reresolvedCount++;
            }
        }

        IncrementalUpdateCount++;
        LastUpdatedFilesCount = changedScopes.Count;
        LastReresolvedFilesCount = reresolvedCount;

        FinalizeGraphState();
    }

    public bool TryGetNode(ScopedAssetKey key, out AssetGraphNode? node)
    {
        return _nodes.TryGetValue(key, out node);
    }

    public IReadOnlyList<AssetGraphNode> FindNodesByName(string name, ClassIDType? type = null)
    {
        if (string.IsNullOrEmpty(name))
        {
            return Array.Empty<AssetGraphNode>();
        }

        return _nodes.Values
            .Where(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase)
                && (!type.HasValue || n.Type == type.Value))
            .OrderBy(static n => n.Key)
            .ToList();
    }

    public IReadOnlyList<AssetGraphNode> FindNodesInFile(string fileScopeKey)
    {
        var normalized = ScopedAssetKey.NormalizeFileScopeKey(fileScopeKey);
        if (!_fileRecords.TryGetValue(normalized, out var record))
        {
            return Array.Empty<AssetGraphNode>();
        }

        return record.Nodes.OrderBy(static n => n.Key).ToList();
    }

    public IReadOnlyList<AssetDependencyEdge> GetDirectDependencies(ScopedAssetKey key, bool includeHeuristic = false)
    {
        if (!_outgoingBySource.TryGetValue(key, out var list) || list.Count == 0)
        {
            return Array.Empty<AssetDependencyEdge>();
        }

        if (includeHeuristic)
        {
            return list.ToArray();
        }

        var filtered = new List<AssetDependencyEdge>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].EvidenceKind != DependencyEvidenceKind.HeuristicMatch)
            {
                filtered.Add(list[i]);
            }
        }

        return filtered;
    }

    public IReadOnlyList<AssetGraphNode> GetTransitiveDependencies(
        ScopedAssetKey key,
        bool includeHeuristic = false,
        int maxDepth = 64)
    {
        if (maxDepth <= 0 || !_nodes.ContainsKey(key))
        {
            return Array.Empty<AssetGraphNode>();
        }

        var visited = new HashSet<ScopedAssetKey> { key };
        var result = new List<AssetGraphNode>();
        var queue = new Queue<(ScopedAssetKey Key, int Depth)>();
        queue.Enqueue((key, 0));

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= maxDepth)
            {
                continue;
            }

            if (!_outgoingBySource.TryGetValue(current, out var edges))
            {
                continue;
            }

            for (int i = 0; i < edges.Count; i++)
            {
                var edge = edges[i];
                if (!ShouldTraverseEdge(edge, includeHeuristic, allowCircular: true) || !edge.Target.HasValue)
                {
                    continue;
                }

                var targetKey = edge.Target.Value;
                if (visited.Add(targetKey) && _nodes.TryGetValue(targetKey, out var targetNode))
                {
                    result.Add(targetNode);
                    queue.Enqueue((targetKey, depth + 1));
                }
            }
        }

        result.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        return result;
    }

    public IReadOnlyList<AssetDependencyEdge> GetDirectConsumers(ScopedAssetKey key, bool includeHeuristic = false)
    {
        if (!_incomingByTarget.TryGetValue(key, out var list) || list.Count == 0)
        {
            return Array.Empty<AssetDependencyEdge>();
        }

        var filtered = new List<AssetDependencyEdge>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            var edge = list[i];
            if (ShouldTraverseEdge(edge, includeHeuristic, allowCircular: true))
            {
                filtered.Add(edge);
            }
        }

        return filtered;
    }

    public IReadOnlyList<AssetGraphNode> GetTransitiveConsumers(
        ScopedAssetKey key,
        bool includeHeuristic = false,
        int maxDepth = 64)
    {
        if (maxDepth <= 0 || !_nodes.ContainsKey(key))
        {
            return Array.Empty<AssetGraphNode>();
        }

        var visited = new HashSet<ScopedAssetKey> { key };
        var result = new List<AssetGraphNode>();
        var queue = new Queue<(ScopedAssetKey Key, int Depth)>();
        queue.Enqueue((key, 0));

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= maxDepth)
            {
                continue;
            }

            if (!_incomingByTarget.TryGetValue(current, out var edges))
            {
                continue;
            }

            for (int i = 0; i < edges.Count; i++)
            {
                var edge = edges[i];
                if (!ShouldTraverseEdge(edge, includeHeuristic, allowCircular: true))
                {
                    continue;
                }

                var sourceKey = edge.Source;
                if (visited.Add(sourceKey) && _nodes.TryGetValue(sourceKey, out var sourceNode))
                {
                    result.Add(sourceNode);
                    queue.Enqueue((sourceKey, depth + 1));
                }
            }
        }

        result.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        return result;
    }

    public IReadOnlyList<DependencyReferencePath> ExplainReferencePaths(
        ScopedAssetKey from,
        ScopedAssetKey to,
        bool includeHeuristic = false,
        int maxPaths = 16,
        int maxDepth = 32)
    {
        if (maxPaths <= 0 || maxDepth <= 0 || !_nodes.ContainsKey(from) || !_nodes.ContainsKey(to))
        {
            return Array.Empty<DependencyReferencePath>();
        }

        var results = new List<DependencyReferencePath>();

        if (from == to)
        {
            if (_outgoingBySource.TryGetValue(from, out var selfEdges))
            {
                for (int i = 0; i < selfEdges.Count && results.Count < maxPaths; i++)
                {
                    var edge = selfEdges[i];
                    if (edge.Target == to && ShouldTraverseEdge(edge, includeHeuristic, allowCircular: true))
                    {
                        var chain = new[] { edge };
                        results.Add(new DependencyReferencePath
                        {
                            From = from,
                            To = to,
                            Edges = chain,
                            Explanation = BuildPathExplanation(chain)
                        });
                    }
                }
            }

            return results;
        }

        var queue = new Queue<(ScopedAssetKey Current, List<AssetDependencyEdge> Path, HashSet<ScopedAssetKey> Visited)>();
        queue.Enqueue((from, new List<AssetDependencyEdge>(), new HashSet<ScopedAssetKey> { from }));

        int expansions = 0;
        while (queue.Count > 0 && results.Count < maxPaths && expansions < MaxPathSearchExpansions)
        {
            var (current, path, visited) = queue.Dequeue();
            expansions++;

            if (path.Count >= maxDepth)
            {
                continue;
            }

            if (!_outgoingBySource.TryGetValue(current, out var edges))
            {
                continue;
            }

            for (int i = 0; i < edges.Count; i++)
            {
                var edge = edges[i];
                if (!ShouldTraverseEdge(edge, includeHeuristic, allowCircular: true) || !edge.Target.HasValue)
                {
                    continue;
                }

                var next = edge.Target.Value;
                if (next == to)
                {
                    var completed = new List<AssetDependencyEdge>(path.Count + 1);
                    completed.AddRange(path);
                    completed.Add(edge);
                    results.Add(new DependencyReferencePath
                    {
                        From = from,
                        To = to,
                        Edges = completed,
                        Explanation = BuildPathExplanation(completed)
                    });

                    if (results.Count >= maxPaths)
                    {
                        break;
                    }

                    continue;
                }

                if (path.Count + 1 < maxDepth && !visited.Contains(next))
                {
                    var nextPath = new List<AssetDependencyEdge>(path.Count + 1);
                    nextPath.AddRange(path);
                    nextPath.Add(edge);
                    var nextVisited = new HashSet<ScopedAssetKey>(visited) { next };
                    queue.Enqueue((next, nextPath, nextVisited));
                }
            }
        }

        return results;
    }

    public IReadOnlyList<AssetGraphNode> GetOrphanNodes(bool includeHeuristic = false)
    {
        var orphans = new List<AssetGraphNode>();
        foreach (var node in _nodes.Values)
        {
            if (node.Type is ClassIDType.AssetBundle or ClassIDType.ResourceManager)
            {
                continue;
            }

            bool hasConsumer = false;
            if (_incomingByTarget.TryGetValue(node.Key, out var incoming))
            {
                for (int i = 0; i < incoming.Count; i++)
                {
                    var edge = incoming[i];
                    if (edge.Source != node.Key && ShouldTraverseEdge(edge, includeHeuristic, allowCircular: true))
                    {
                        hasConsumer = true;
                        break;
                    }
                }
            }

            if (!hasConsumer)
            {
                orphans.Add(node);
            }
        }

        orphans.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        return orphans;
    }

    public IReadOnlyList<SharedResourceInfo> GetSharedResources(int minConsumerCount = 2, bool includeHeuristic = false)
    {
        int threshold = Math.Max(1, minConsumerCount);
        var shared = new List<SharedResourceInfo>();

        foreach (var node in _nodes.Values)
        {
            if (!_incomingByTarget.TryGetValue(node.Key, out var incoming) || incoming.Count < threshold)
            {
                continue;
            }

            var consumers = new HashSet<ScopedAssetKey>();
            for (int i = 0; i < incoming.Count; i++)
            {
                var edge = incoming[i];
                if (edge.Source != node.Key && ShouldTraverseEdge(edge, includeHeuristic, allowCircular: true))
                {
                    consumers.Add(edge.Source);
                }
            }

            if (consumers.Count >= threshold)
            {
                var orderedConsumers = consumers.OrderBy(static k => k).ToList();
                shared.Add(new SharedResourceInfo
                {
                    Node = node,
                    ConsumerCount = orderedConsumers.Count,
                    ConsumerKeys = orderedConsumers
                });
            }
        }

        shared.Sort(static (a, b) =>
        {
            int cmp = b.ConsumerCount.CompareTo(a.ConsumerCount);
            return cmp != 0 ? cmp : a.Node.Key.CompareTo(b.Node.Key);
        });
        return shared;
    }

    public IReadOnlyList<AssetDependencyEdge> GetBrokenEdges()
    {
        var broken = new List<AssetDependencyEdge>();
        for (int i = 0; i < _allEdges.Count; i++)
        {
            var edge = _allEdges[i];
            if (edge.ResolutionStatus != DependencyResolutionStatus.Resolved)
            {
                broken.Add(edge);
            }
        }

        return broken;
    }

    public IReadOnlyList<AssetNodeGroup> GroupNodes(AssetGroupingKind groupingKind)
    {
        var buckets = new Dictionary<string, (string DisplayName, List<AssetGraphNode> Nodes)>(StringComparer.OrdinalIgnoreCase);

        void AddToBucket(string key, string displayName, AssetGraphNode node)
        {
            if (!buckets.TryGetValue(key, out var bucket))
            {
                bucket = (displayName, new List<AssetGraphNode>());
                buckets[key] = bucket;
            }

            if (!bucket.Nodes.Any(n => n.Key == node.Key))
            {
                bucket.Nodes.Add(node);
            }
        }

        switch (groupingKind)
        {
            case AssetGroupingKind.Hierarchy:
                foreach (var node in _nodes.Values)
                {
                    if (!string.IsNullOrWhiteSpace(node.SceneOrPrefabGroup)
                        && (node.Type == ClassIDType.GameObject
                            || node.Type is ClassIDType.Transform or ClassIDType.RectTransform
                            || !KnownNonComponentAssetTypes.Contains(node.Type)))
                    {
                        AddToBucket(node.SceneOrPrefabGroup!, node.SceneOrPrefabGroup!, node);
                    }
                }
                break;

            case AssetGroupingKind.Material:
                foreach (var node in _nodes.Values)
                {
                    if (!string.IsNullOrWhiteSpace(node.MaterialGroup))
                    {
                        AddToBucket(node.MaterialGroup!, node.MaterialGroup!, node);
                    }
                }
                break;

            case AssetGroupingKind.Skeleton:
                foreach (var node in _nodes.Values)
                {
                    if (!string.IsNullOrWhiteSpace(node.SkeletonGroup))
                    {
                        AddToBucket(node.SkeletonGroup!, node.SkeletonGroup!, node);
                    }
                }
                break;

            case AssetGroupingKind.Scene:
                foreach (var node in _nodes.Values)
                {
                    if (TryGetSceneGroupName(node, out var sceneGroup))
                    {
                        AddToBucket(sceneGroup, sceneGroup, node);
                    }
                }
                break;

            case AssetGroupingKind.Prefab:
                foreach (var node in _nodes.Values)
                {
                    if (TryGetPrefabGroupName(node, out var prefabGroup))
                    {
                        AddToBucket(prefabGroup, prefabGroup, node);
                    }
                }
                break;

            case AssetGroupingKind.Container:
                foreach (var node in _nodes.Values)
                {
                    var containerKey = string.IsNullOrWhiteSpace(node.ContainerPath)
                        ? "(unassigned)"
                        : node.ContainerPath;
                    AddToBucket(containerKey, containerKey, node);
                }
                break;
        }

        var result = new List<AssetNodeGroup>(buckets.Count);
        foreach (var kvp in buckets.OrderBy(static b => b.Key, StringComparer.OrdinalIgnoreCase))
        {
            kvp.Value.Nodes.Sort(static (a, b) => a.Key.CompareTo(b.Key));
            result.Add(new AssetNodeGroup
            {
                GroupingKind = groupingKind,
                GroupKey = kvp.Key,
                DisplayName = kvp.Value.DisplayName,
                Nodes = kvp.Value.Nodes
            });
        }

        return result;
    }

    public string ExportToJson(bool indented = true)
    {
        var files = _fileRecords.Values
            .OrderBy(static f => f.FileScopeKey, ScopedAssetKey.ScopeComparer)
            .Select(static f => new GraphFileExportDto
            {
                FileScopeKey = f.FileScopeKey,
                FileName = f.FileName,
                RelativeFilePath = f.RelativeFilePath,
                NodeCount = f.Nodes.Count
            })
            .ToList();

        var nodes = _nodes.Values
            .OrderBy(static n => n.Key)
            .ToList();

        int provenCount = 0;
        int brokenCount = 0;
        int heuristicCount = 0;
        for (int i = 0; i < _allEdges.Count; i++)
        {
            var e = _allEdges[i];
            if (e.IsProven) provenCount++;
            if (e.ResolutionStatus != DependencyResolutionStatus.Resolved) brokenCount++;
            if (e.EvidenceKind == DependencyEvidenceKind.HeuristicMatch) heuristicCount++;
        }

        var payload = new DependencyGraphExportDto
        {
            SchemaVersion = CurrentSchemaVersion,
            FileCount = files.Count,
            NodeCount = nodes.Count,
            EdgeCount = _allEdges.Count,
            ProvenEdgeCount = provenCount,
            BrokenEdgeCount = brokenCount,
            HeuristicEdgeCount = heuristicCount,
            RebuildCount = RebuildCount,
            IncrementalUpdateCount = IncrementalUpdateCount,
            LastUpdatedFilesCount = LastUpdatedFilesCount,
            Files = files,
            Nodes = nodes,
            Edges = _allEdges
        };

        return JsonSerializer.Serialize(payload, indented ? JsonOptions : CompactJsonOptions);
    }

    internal IReadOnlyList<AssetDependencyEdge> GetIncomingEdgesRaw(ScopedAssetKey key)
    {
        return _incomingByTarget.TryGetValue(key, out var list) ? list : Array.Empty<AssetDependencyEdge>();
    }

    internal IReadOnlyList<AssetDependencyEdge> GetOutgoingEdgesRaw(ScopedAssetKey key)
    {
        return _outgoingBySource.TryGetValue(key, out var list) ? list : Array.Empty<AssetDependencyEdge>();
    }

    internal IReadOnlyList<AssetDependencyEdge> GetAmbiguousEdgesForCandidate(ScopedAssetKey candidateKey)
    {
        return _ambiguousByCandidate.TryGetValue(candidateKey, out var list) ? list : Array.Empty<AssetDependencyEdge>();
    }

    internal bool TryGetFileRelativePath(string fileScopeKey, out string relativePath)
    {
        var normalized = ScopedAssetKey.NormalizeFileScopeKey(fileScopeKey);
        if (_fileRecords.TryGetValue(normalized, out var record))
        {
            relativePath = record.RelativeFilePath;
            return true;
        }

        relativePath = normalized;
        return false;
    }

    private static bool ShouldTraverseEdge(AssetDependencyEdge edge, bool includeHeuristic, bool allowCircular)
    {
        if (!includeHeuristic && edge.EvidenceKind == DependencyEvidenceKind.HeuristicMatch)
        {
            return false;
        }

        if (edge.ResolutionStatus == DependencyResolutionStatus.Resolved)
        {
            return true;
        }

        return allowCircular && edge.ResolutionStatus == DependencyResolutionStatus.Circular;
    }

    private FileGraphRecord ExtractFileRecord(SerializedFile file)
    {
        string fileScopeKey = ComputeFileScopeKey(file, _options.BaseDirectory);
        string sourcePath = !string.IsNullOrWhiteSpace(file.originalPath)
            ? file.originalPath
            : file.fullName ?? file.fileName ?? string.Empty;
        string relativeFilePath = NormalizeRelativeOrCanonicalPath(sourcePath, _options.BaseDirectory);
        if (string.IsNullOrWhiteSpace(relativeFilePath))
        {
            relativeFilePath = file.fileName ?? "unknown";
        }

        string fileName = !string.IsNullOrWhiteSpace(file.fileName)
            ? file.fileName
            : ExtractFileName(relativeFilePath);

        TotalFileParseCount++;
        _fileParseCounts[fileScopeKey] = _fileParseCounts.TryGetValue(fileScopeKey, out int prev) ? prev + 1 : 1;

        var record = new FileGraphRecord
        {
            FileScopeKey = fileScopeKey,
            FileName = fileName,
            RelativeFilePath = relativeFilePath,
            OriginalPath = file.originalPath ?? string.Empty,
            FullName = file.fullName ?? string.Empty
        };

        var objects = file.SnapshotObjects();
        var objectsByPathId = new Dictionary<long, Object>(objects.Length);
        for (int i = 0; i < objects.Length; i++)
        {
            var obj = objects[i];
            if (obj != null)
            {
                objectsByPathId[obj.m_PathID] = obj;
            }
        }

        // Collect container paths from AssetBundle / ResourceManager (same-file objects)
        var containerPathsByPathId = new Dictionary<long, string>();
        for (int i = 0; i < objects.Length; i++)
        {
            if (objects[i] is AssetBundle bundle && bundle.m_Container != null)
            {
                for (int c = 0; c < bundle.m_Container.Length; c++)
                {
                    var entry = bundle.m_Container[c];
                    if (entry.Value?.asset is { IsNull: false, m_FileID: 0 } assetPtr
                        && !string.IsNullOrWhiteSpace(entry.Key)
                        && !containerPathsByPathId.ContainsKey(assetPtr.m_PathID))
                    {
                        containerPathsByPathId[assetPtr.m_PathID] = entry.Key.Replace('\\', '/');
                    }
                }
            }
            else if (objects[i] is ResourceManager rm && rm.m_Container != null)
            {
                for (int c = 0; c < rm.m_Container.Length; c++)
                {
                    var entry = rm.m_Container[c];
                    if (entry.Value is { IsNull: false, m_FileID: 0 } assetPtr
                        && !string.IsNullOrWhiteSpace(entry.Key)
                        && !containerPathsByPathId.ContainsKey(assetPtr.m_PathID))
                    {
                        containerPathsByPathId[assetPtr.m_PathID] = entry.Key.Replace('\\', '/');
                    }
                }
            }
        }

        // Pre-index reciprocal structural relationships within this file:
        // - GameObject.m_Components -> Component
        // - Transform.m_Children -> Transform
        // - SpriteAtlas.m_PackedSprites -> Sprite
        var ownedComponentToGameObject = new Dictionary<long, HashSet<long>>();
        var childTransformToParent = new Dictionary<long, HashSet<long>>();
        var packedSpriteToAtlas = new Dictionary<long, HashSet<long>>();

        for (int i = 0; i < objects.Length; i++)
        {
            switch (objects[i])
            {
                case GameObject go when go.m_Components != null:
                    for (int c = 0; c < go.m_Components.Length; c++)
                    {
                        var compPtr = go.m_Components[c];
                        if (compPtr is { IsNull: false, m_FileID: 0 })
                        {
                            AddToMultiMap(ownedComponentToGameObject, compPtr.m_PathID, go.m_PathID);
                        }
                    }
                    break;

                case Transform tr when tr.m_Children != null:
                    for (int c = 0; c < tr.m_Children.Length; c++)
                    {
                        var childPtr = tr.m_Children[c];
                        if (childPtr is { IsNull: false, m_FileID: 0 })
                        {
                            AddToMultiMap(childTransformToParent, childPtr.m_PathID, tr.m_PathID);
                        }
                    }
                    break;

                case SpriteAtlas atlas when atlas.m_PackedSprites != null:
                    for (int s = 0; s < atlas.m_PackedSprites.Length; s++)
                    {
                        var spritePtr = atlas.m_PackedSprites[s];
                        if (spritePtr is { IsNull: false, m_FileID: 0 })
                        {
                            AddToMultiMap(packedSpriteToAtlas, spritePtr.m_PathID, atlas.m_PathID);
                        }
                    }
                    break;
            }
        }

        bool isSceneFile = objects.Any(static o => o is RenderSettings or LightmapSettings)
            || fileName.StartsWith("level", StringComparison.OrdinalIgnoreCase);
        record.IsSceneFile = isSceneFile;

        // Build nodes for all materialized objects
        var createdNodePathIds = new HashSet<long>();
        for (int i = 0; i < objects.Length; i++)
        {
            var obj = objects[i];
            if (obj == null || !createdNodePathIds.Add(obj.m_PathID))
            {
                continue;
            }

            string nodeName = ResolveObjectDisplayName(obj, objectsByPathId);
            containerPathsByPathId.TryGetValue(obj.m_PathID, out var containerPath);
            var key = new ScopedAssetKey(fileScopeKey, obj.m_PathID);

            var node = new AssetGraphNode
            {
                Key = key,
                FileName = fileName,
                RelativeFilePath = relativeFilePath,
                Type = obj.type,
                Name = nodeName,
                ContainerPath = containerPath ?? string.Empty,
                ByteSize = obj.byteSize
            };

            record.Nodes.Add(node);
            record.NodesByPathId[obj.m_PathID] = node;

            if (obj is Shader shader && !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_FallbackName))
            {
                record.ShaderFallbackNames[key] = shader.m_ParsedForm.m_FallbackName;
            }

            ExtractObjectReferences(
                file,
                record,
                obj,
                key,
                ownedComponentToGameObject,
                childTransformToParent,
                packedSpriteToAtlas);
        }

        // Also create metadata-only nodes for any unmaterialized ObjectInfo entries (e.g. lazy loading)
        if (file.m_Objects != null)
        {
            for (int i = 0; i < file.m_Objects.Count; i++)
            {
                var info = file.m_Objects[i];
                if (info == null || !createdNodePathIds.Add(info.m_PathID))
                {
                    continue;
                }

                var classType = Enum.IsDefined(typeof(ClassIDType), info.classID)
                    ? (ClassIDType)info.classID
                    : ClassIDType.UnknownType;
                containerPathsByPathId.TryGetValue(info.m_PathID, out var containerPath);
                var key = new ScopedAssetKey(fileScopeKey, info.m_PathID);

                var node = new AssetGraphNode
                {
                    Key = key,
                    FileName = fileName,
                    RelativeFilePath = relativeFilePath,
                    Type = classType,
                    Name = classType.ToString(),
                    ContainerPath = containerPath ?? string.Empty,
                    ByteSize = info.byteSize
                };

                record.Nodes.Add(node);
                record.NodesByPathId[info.m_PathID] = node;
            }
        }

        return record;
    }

    private void ExtractObjectReferences(
        SerializedFile file,
        FileGraphRecord record,
        Object obj,
        ScopedAssetKey sourceKey,
        Dictionary<long, HashSet<long>> ownedComponentToGameObject,
        Dictionary<long, HashSet<long>> childTransformToParent,
        Dictionary<long, HashSet<long>> packedSpriteToAtlas)
    {
        var emittedKeys = new HashSet<(int FileId, long PathId, string RelationLabel)>();

        void AddPPtr<T>(
            PPtr<T>? pptr,
            string relationLabel,
            ExpectedTargetKind expectedKind,
            ClassIDType? exactExpectedType = null,
            DependencyEvidenceKind localEvidenceKind = DependencyEvidenceKind.SerializedPPtr,
            bool isStructuralBackLink = false,
            bool isHierarchyFather = false) where T : Object
        {
            if (pptr == null || pptr.IsNull)
            {
                return;
            }

            AddRawReference(
                file,
                record,
                sourceKey,
                pptr.m_FileID,
                pptr.m_PathID,
                relationLabel,
                expectedKind,
                exactExpectedType,
                localEvidenceKind,
                isStructuralBackLink,
                isHierarchyFather,
                emittedKeys);
        }

        void AddRendererCommon(Renderer r)
        {
            if (r.m_Materials != null)
            {
                for (int i = 0; i < r.m_Materials.Length; i++)
                {
                    AddPPtr(r.m_Materials[i], $"m_Materials[{i}]", ExpectedTargetKind.Material);
                }
            }

            AddPPtr(r.m_ProbeAnchor, "m_ProbeAnchor", ExpectedTargetKind.Transform);
        }

        // Capture Component.m_GameObject carefully
        if (obj is Component component)
        {
            bool isTransform = obj is Transform;
            bool isOwnedLocally = component.m_GameObject is { IsNull: false, m_FileID: 0 }
                && ownedComponentToGameObject.TryGetValue(obj.m_PathID, out var owners)
                && owners.Contains(component.m_GameObject.m_PathID);

            if (isTransform)
            {
                // Transform -> GameObject links parent Transform.m_Children -> child Transform -> child GameObject.
                // Mark as structural reciprocal back-link when owned locally so healthy pairs are not flagged Circular.
                AddPPtr(
                    component.m_GameObject,
                    "m_GameObject",
                    ExpectedTargetKind.GameObject,
                    isStructuralBackLink: isOwnedLocally);
            }
            else if (!isOwnedLocally || _options.IncludeComponentOwnerBackLinks)
            {
                // For non-Transform components, emit m_GameObject if unowned/external/broken, or when explicitly opted in.
                AddPPtr(
                    component.m_GameObject,
                    "m_GameObject",
                    ExpectedTargetKind.GameObject,
                    isStructuralBackLink: isOwnedLocally);
            }
        }

        bool runTypeTreeScan = false;

        switch (obj)
        {
            case GameObject go:
                if (go.m_Components != null)
                {
                    for (int i = 0; i < go.m_Components.Length; i++)
                    {
                        AddPPtr(go.m_Components[i], $"m_Components[{i}]", ExpectedTargetKind.Component);
                    }
                }
                break;

            case Transform transform:
                if (transform.m_Children != null)
                {
                    for (int i = 0; i < transform.m_Children.Length; i++)
                    {
                        AddPPtr(transform.m_Children[i], $"m_Children[{i}]", ExpectedTargetKind.Transform);
                    }
                }

                if (transform.m_Father is { IsNull: false } fatherPtr)
                {
                    // Always record raw parent relationship for hierarchy/skeleton grouping and parent-chain cycle checks.
                    record.TransformFatherRefs.Add(CreateRawReference(
                        file,
                        sourceKey,
                        fatherPtr.m_FileID,
                        fatherPtr.m_PathID,
                        "m_Father",
                        ExpectedTargetKind.Transform,
                        exactExpectedType: null,
                        localEvidenceKind: DependencyEvidenceKind.SerializedPPtr,
                        isStructuralBackLink: false,
                        isHierarchyFather: true));

                    bool isReciprocalChild = fatherPtr.m_FileID == 0
                        && childTransformToParent.TryGetValue(transform.m_PathID, out var parents)
                        && parents.Contains(fatherPtr.m_PathID);

                    bool isSelfLoop = fatherPtr.m_FileID == 0 && fatherPtr.m_PathID == transform.m_PathID;

                    if (!isReciprocalChild || isSelfLoop || _options.IncludeHierarchyParentBackLinks)
                    {
                        AddPPtr(
                            fatherPtr,
                            "m_Father",
                            ExpectedTargetKind.Transform,
                            isStructuralBackLink: isReciprocalChild && !isSelfLoop,
                            isHierarchyFather: true);
                    }
                }
                break;

            case MeshFilter meshFilter:
                AddPPtr(meshFilter.m_Mesh, "m_Mesh", ExpectedTargetKind.Mesh);
                break;

            case SkinnedMeshRenderer smr:
                AddRendererCommon(smr);
                AddPPtr(smr.m_Mesh, "m_Mesh", ExpectedTargetKind.Mesh);
                AddPPtr(smr.m_RootBone, "m_RootBone", ExpectedTargetKind.Transform);
                if (smr.m_Bones != null)
                {
                    for (int i = 0; i < smr.m_Bones.Length; i++)
                    {
                        AddPPtr(smr.m_Bones[i], $"m_Bones[{i}]", ExpectedTargetKind.Transform);
                    }
                }
                break;

            case MeshRenderer mr:
                AddRendererCommon(mr);
                AddPPtr(mr.m_AdditionalVertexStreams, "m_AdditionalVertexStreams", ExpectedTargetKind.Mesh);
                AddPPtr(mr.m_EnlightenVertexStream, "m_EnlightenVertexStream", ExpectedTargetKind.Mesh);
                break;

            case Renderer renderer:
                AddRendererCommon(renderer);
                break;

            case Material material:
                AddPPtr(material.m_Shader, "m_Shader", ExpectedTargetKind.Shader);
                AddPPtr(material.m_Parent, "m_Parent", ExpectedTargetKind.Material);
                if (material.m_SavedProperties?.m_TexEnvs != null)
                {
                    for (int i = 0; i < material.m_SavedProperties.m_TexEnvs.Length; i++)
                    {
                        var kvp = material.m_SavedProperties.m_TexEnvs[i];
                        var texPtr = kvp.Value?.m_Texture;
                        if (texPtr != null && !texPtr.IsNull)
                        {
                            string propLabel = string.IsNullOrWhiteSpace(kvp.Key)
                                ? $"m_TexEnvs[{i}]"
                                : kvp.Key;
                            AddPPtr(texPtr, propLabel, ExpectedTargetKind.Texture);
                        }
                    }
                }
                break;

            case Shader shader:
                if (shader.m_Dependencies != null)
                {
                    for (int i = 0; i < shader.m_Dependencies.Length; i++)
                    {
                        AddPPtr(shader.m_Dependencies[i], $"m_Dependencies[{i}]", ExpectedTargetKind.Shader);
                    }
                }
                if (shader.m_NonModifiableTextures != null)
                {
                    for (int i = 0; i < shader.m_NonModifiableTextures.Length; i++)
                    {
                        var kvp = shader.m_NonModifiableTextures[i];
                        string label = string.IsNullOrWhiteSpace(kvp.Key)
                            ? $"m_NonModifiableTextures[{i}]"
                            : $"m_NonModifiableTextures[{kvp.Key}]";
                        AddPPtr(kvp.Value, label, ExpectedTargetKind.Texture);
                    }
                }
                break;

            case Sprite sprite:
                if (sprite.m_SpriteAtlas is { IsNull: false } atlasPtr)
                {
                    bool isReciprocalAtlas = atlasPtr.m_FileID == 0
                        && packedSpriteToAtlas.TryGetValue(sprite.m_PathID, out var atlases)
                        && atlases.Contains(atlasPtr.m_PathID);
                    AddPPtr(
                        atlasPtr,
                        "m_SpriteAtlas",
                        ExpectedTargetKind.SpriteAtlas,
                        isStructuralBackLink: isReciprocalAtlas);
                }

                if (sprite.m_RD != null)
                {
                    AddPPtr(sprite.m_RD.texture, "m_RD.texture", ExpectedTargetKind.Texture2D);
                    AddPPtr(sprite.m_RD.alphaTexture, "m_RD.alphaTexture", ExpectedTargetKind.Texture2D);
                    if (sprite.m_RD.secondaryTextures != null)
                    {
                        for (int i = 0; i < sprite.m_RD.secondaryTextures.Length; i++)
                        {
                            var sec = sprite.m_RD.secondaryTextures[i];
                            if (sec != null)
                            {
                                string label = string.IsNullOrWhiteSpace(sec.name)
                                    ? $"m_RD.secondaryTextures[{i}]"
                                    : $"m_RD.secondaryTextures[{sec.name}]";
                                AddPPtr(sec.texture, label, ExpectedTargetKind.Texture2D);
                            }
                        }
                    }
                }

                if (sprite.m_ScriptableObjects != null)
                {
                    for (int i = 0; i < sprite.m_ScriptableObjects.Length; i++)
                    {
                        AddPPtr(sprite.m_ScriptableObjects[i], $"m_ScriptableObjects[{i}]", ExpectedTargetKind.MonoBehaviour);
                    }
                }
                break;

            case SpriteAtlas spriteAtlas:
                if (spriteAtlas.m_PackedSprites != null)
                {
                    for (int i = 0; i < spriteAtlas.m_PackedSprites.Length; i++)
                    {
                        AddPPtr(spriteAtlas.m_PackedSprites[i], $"m_PackedSprites[{i}]", ExpectedTargetKind.Sprite);
                    }
                }

                if (spriteAtlas.m_RenderDataMap != null)
                {
                    var seenAtlasTextures = new HashSet<(int FileId, long PathId, string Role)>();
                    int idx = 0;
                    foreach (var kvp in spriteAtlas.m_RenderDataMap)
                    {
                        var data = kvp.Value;
                        if (data == null)
                        {
                            idx++;
                            continue;
                        }

                        if (data.texture is { IsNull: false } tex
                            && seenAtlasTextures.Add((tex.m_FileID, tex.m_PathID, "texture")))
                        {
                            AddPPtr(tex, $"m_RenderDataMap[{idx}].texture", ExpectedTargetKind.Texture2D);
                        }

                        if (data.alphaTexture is { IsNull: false } alphaTex
                            && seenAtlasTextures.Add((alphaTex.m_FileID, alphaTex.m_PathID, "alphaTexture")))
                        {
                            AddPPtr(alphaTex, $"m_RenderDataMap[{idx}].alphaTexture", ExpectedTargetKind.Texture2D);
                        }

                        if (data.secondaryTextures != null)
                        {
                            for (int s = 0; s < data.secondaryTextures.Length; s++)
                            {
                                var sec = data.secondaryTextures[s];
                                if (sec?.texture is { IsNull: false } secTex
                                    && seenAtlasTextures.Add((secTex.m_FileID, secTex.m_PathID, $"sec:{sec.name}")))
                                {
                                    AddPPtr(secTex, $"m_RenderDataMap[{idx}].secondaryTextures[{s}]", ExpectedTargetKind.Texture2D);
                                }
                            }
                        }

                        idx++;
                    }
                }
                break;

            case Animator animator:
                AddPPtr(animator.m_Avatar, "m_Avatar", ExpectedTargetKind.Avatar);
                AddPPtr(animator.m_Controller, "m_Controller", ExpectedTargetKind.RuntimeAnimatorController);
                break;

            case AnimatorController animatorController:
                if (animatorController.m_AnimationClips != null)
                {
                    for (int i = 0; i < animatorController.m_AnimationClips.Length; i++)
                    {
                        AddPPtr(animatorController.m_AnimationClips[i], $"m_AnimationClips[{i}]", ExpectedTargetKind.AnimationClip);
                    }
                }
                if (animatorController.m_StateMachineBehaviours != null)
                {
                    for (int i = 0; i < animatorController.m_StateMachineBehaviours.Length; i++)
                    {
                        AddPPtr(animatorController.m_StateMachineBehaviours[i], $"m_StateMachineBehaviours[{i}]", ExpectedTargetKind.MonoBehaviour);
                    }
                }
                break;

            case AnimatorOverrideController overrideController:
                AddPPtr(overrideController.m_Controller, "m_Controller", ExpectedTargetKind.RuntimeAnimatorController);
                if (overrideController.m_Clips != null)
                {
                    for (int i = 0; i < overrideController.m_Clips.Length; i++)
                    {
                        var pair = overrideController.m_Clips[i];
                        if (pair != null)
                        {
                            AddPPtr(pair.m_OriginalClip, $"m_Clips[{i}].m_OriginalClip", ExpectedTargetKind.AnimationClip);
                            AddPPtr(pair.m_OverrideClip, $"m_Clips[{i}].m_OverrideClip", ExpectedTargetKind.AnimationClip);
                        }
                    }
                }
                break;

            case Animation animation:
                if (animation.m_Animations != null)
                {
                    for (int i = 0; i < animation.m_Animations.Length; i++)
                    {
                        AddPPtr(animation.m_Animations[i], $"m_Animations[{i}]", ExpectedTargetKind.AnimationClip);
                    }
                }
                break;

            case AnimationClip animClip:
                var clipSeenTargets = new HashSet<(int FileId, long PathId)>();
                if (animClip.m_ClipBindingConstant?.pptrCurveMapping != null)
                {
                    var mapping = animClip.m_ClipBindingConstant.pptrCurveMapping;
                    for (int i = 0; i < mapping.Length; i++)
                    {
                        var pptr = mapping[i];
                        if (pptr != null && !pptr.IsNull && clipSeenTargets.Add((pptr.m_FileID, pptr.m_PathID)))
                        {
                            AddPPtr(pptr, $"pptrCurveMapping[{i}]", ExpectedTargetKind.AnyObject);
                        }
                    }
                }
                if (animClip.m_ClipBindingConstant?.genericBindings != null)
                {
                    var bindings = animClip.m_ClipBindingConstant.genericBindings;
                    for (int i = 0; i < bindings.Length; i++)
                    {
                        var scriptPtr = bindings[i]?.script;
                        if (scriptPtr != null && !scriptPtr.IsNull && clipSeenTargets.Add((scriptPtr.m_FileID, scriptPtr.m_PathID)))
                        {
                            AddPPtr(scriptPtr, $"genericBindings[{i}].script", ExpectedTargetKind.MonoScript);
                        }
                    }
                }
                if (animClip.m_PPtrCurves != null)
                {
                    for (int i = 0; i < animClip.m_PPtrCurves.Length; i++)
                    {
                        var curve = animClip.m_PPtrCurves[i];
                        if (curve?.script != null && !curve.script.IsNull
                            && clipSeenTargets.Add((curve.script.m_FileID, curve.script.m_PathID)))
                        {
                            AddPPtr(curve.script, $"m_PPtrCurves[{i}].script", ExpectedTargetKind.MonoScript);
                        }
                        if (curve?.curve != null)
                        {
                            for (int k = 0; k < curve.curve.Length; k++)
                            {
                                var valPtr = curve.curve[k]?.value;
                                if (valPtr != null && !valPtr.IsNull && clipSeenTargets.Add((valPtr.m_FileID, valPtr.m_PathID)))
                                {
                                    AddPPtr(valPtr, $"m_PPtrCurves[{i}].curve[{k}]", ExpectedTargetKind.AnyObject);
                                }
                            }
                        }
                    }
                }
                break;

            case MonoBehaviour monoBehaviour:
                AddPPtr(monoBehaviour.m_Script, "m_Script", ExpectedTargetKind.MonoScript);
                runTypeTreeScan = true;
                break;

            case Terrain terrain:
                AddPPtr(terrain.m_TerrainData, "m_TerrainData", ExpectedTargetKind.TerrainData);
                AddPPtr(terrain.m_MaterialTemplate, "m_MaterialTemplate", ExpectedTargetKind.Material);
                break;

            case TerrainData terrainData:
                if (terrainData.m_SplatDatabase != null)
                {
                    for (int i = 0; i < terrainData.m_SplatDatabase.m_TerrainLayers.Count; i++)
                    {
                        AddPPtr(terrainData.m_SplatDatabase.m_TerrainLayers[i], $"m_TerrainLayers[{i}]", ExpectedTargetKind.TerrainLayer);
                    }
                    for (int i = 0; i < terrainData.m_SplatDatabase.m_AlphaTextures.Count; i++)
                    {
                        AddPPtr(terrainData.m_SplatDatabase.m_AlphaTextures[i], $"m_AlphaTextures[{i}]", ExpectedTargetKind.Texture2D);
                    }
                    for (int i = 0; i < terrainData.m_SplatDatabase.m_Splats.Count; i++)
                    {
                        var splat = terrainData.m_SplatDatabase.m_Splats[i];
                        if (splat != null)
                        {
                            AddPPtr(splat.texture, $"m_Splats[{i}].texture", ExpectedTargetKind.Texture2D);
                            AddPPtr(splat.normalMap, $"m_Splats[{i}].normalMap", ExpectedTargetKind.Texture2D);
                        }
                    }
                }
                break;

            case TerrainLayer terrainLayer:
                AddPPtr(terrainLayer.m_DiffuseTexture, "m_DiffuseTexture", ExpectedTargetKind.Texture2D);
                AddPPtr(terrainLayer.m_NormalMapTexture, "m_NormalMapTexture", ExpectedTargetKind.Texture2D);
                AddPPtr(terrainLayer.m_MaskMapTexture, "m_MaskMapTexture", ExpectedTargetKind.Texture2D);
                break;

            case Font font:
                AddPPtr(font.m_DefaultMaterial, "m_DefaultMaterial", ExpectedTargetKind.Material);
                AddPPtr(font.m_Texture, "m_Texture", ExpectedTargetKind.Texture);
                break;

            case LODGroup lodGroup:
                if (lodGroup.m_LODs != null)
                {
                    for (int i = 0; i < lodGroup.m_LODs.Length; i++)
                    {
                        var lod = lodGroup.m_LODs[i];
                        if (lod?.renderers == null)
                        {
                            continue;
                        }

                        for (int r = 0; r < lod.renderers.Length; r++)
                        {
                            AddPPtr(lod.renderers[r], $"m_LODs[{i}].renderers[{r}]", ExpectedTargetKind.Renderer);
                        }
                    }
                }
                break;

            case VideoPlayer videoPlayer:
                AddPPtr(videoPlayer.m_VideoClip, "m_VideoClip", ExpectedTargetKind.VideoClip);
                break;

            case Light light:
                AddPPtr(light.m_Cookie, "m_Cookie", ExpectedTargetKind.Texture);
                break;

            case ReflectionProbe reflectionProbe:
                AddPPtr(reflectionProbe.m_BakedTexture, "m_BakedTexture", ExpectedTargetKind.Texture);
                AddPPtr(reflectionProbe.m_CustomBakedTexture, "m_CustomBakedTexture", ExpectedTargetKind.Texture);
                break;

            case LightmapSettings lightmapSettings:
                AddPPtr(lightmapSettings.m_LightProbes, "m_LightProbes", ExpectedTargetKind.LightProbes);
                if (lightmapSettings.m_Lightmaps != null)
                {
                    for (int i = 0; i < lightmapSettings.m_Lightmaps.Length; i++)
                    {
                        var lm = lightmapSettings.m_Lightmaps[i];
                        if (lm != null)
                        {
                            AddPPtr(lm.m_Lightmap, $"m_Lightmaps[{i}].m_Lightmap", ExpectedTargetKind.Texture2D);
                            AddPPtr(lm.m_DirLightmap, $"m_Lightmaps[{i}].m_DirLightmap", ExpectedTargetKind.Texture2D);
                            AddPPtr(lm.m_ShadowMask, $"m_Lightmaps[{i}].m_ShadowMask", ExpectedTargetKind.Texture2D);
                        }
                    }
                }
                break;

            case RenderSettings renderSettings:
                AddPPtr(renderSettings.m_SkyboxMaterial, "m_SkyboxMaterial", ExpectedTargetKind.Material);
                AddPPtr(renderSettings.m_HaloTexture, "m_HaloTexture", ExpectedTargetKind.Texture);
                AddPPtr(renderSettings.m_SpotCookie, "m_SpotCookie", ExpectedTargetKind.Texture);
                AddPPtr(renderSettings.m_CustomReflection, "m_CustomReflection", ExpectedTargetKind.Texture);
                AddPPtr(renderSettings.m_GeneratedSkyboxReflection, "m_GeneratedSkyboxReflection", ExpectedTargetKind.Texture);
                AddPPtr(renderSettings.m_Sun, "m_Sun", ExpectedTargetKind.Light);
                break;

            case Camera:
                runTypeTreeScan = true;
                break;

            case AssetBundle:
            case ResourceManager:
            case Texture:
            case Mesh:
            case TextAsset:
            case AudioClip:
            case VideoClip:
            case MonoScript:
            case Avatar:
            case BuildSettings:
            case PlayerSettings:
                break;

            default:
                // Covers AudioSource, SpriteRenderer, TerrainCollider, MeshCollider, PlayableDirector, etc.
                runTypeTreeScan = true;
                break;
        }

        if (runTypeTreeScan && _options.IncludeTypeTreeReferences)
        {
            ExtractTypeTreePPtrReferences(file, record, obj, sourceKey, emittedKeys);
        }
    }

    private void AddRawReference(
        SerializedFile file,
        FileGraphRecord record,
        ScopedAssetKey sourceKey,
        int fileId,
        long pathId,
        string relationLabel,
        ExpectedTargetKind expectedKind,
        ClassIDType? exactExpectedType,
        DependencyEvidenceKind localEvidenceKind,
        bool isStructuralBackLink,
        bool isHierarchyFather,
        HashSet<(int FileId, long PathId, string RelationLabel)> emittedKeys)
    {
        if (pathId == 0 || fileId < 0)
        {
            return;
        }

        if (!emittedKeys.Add((fileId, pathId, relationLabel)))
        {
            return;
        }

        var rawRef = CreateRawReference(
            file,
            sourceKey,
            fileId,
            pathId,
            relationLabel,
            expectedKind,
            exactExpectedType,
            localEvidenceKind,
            isStructuralBackLink,
            isHierarchyFather);

        if (fileId == 0)
        {
            record.RawIntraFileReferences.Add(rawRef);
        }
        else
        {
            record.RawCrossFileReferences.Add(rawRef);
            if (!string.IsNullOrWhiteSpace(rawRef.ExternalFileName))
            {
                record.ReferencedExternalFileNames.Add(ExtractFileName(rawRef.ExternalFileName));
            }
            if (!string.IsNullOrWhiteSpace(rawRef.ExternalPathName))
            {
                record.ReferencedExternalFileNames.Add(ExtractFileName(rawRef.ExternalPathName));
            }
        }
    }

    private static RawDependencyReference CreateRawReference(
        SerializedFile file,
        ScopedAssetKey sourceKey,
        int fileId,
        long pathId,
        string relationLabel,
        ExpectedTargetKind expectedKind,
        ClassIDType? exactExpectedType,
        DependencyEvidenceKind localEvidenceKind,
        bool isStructuralBackLink,
        bool isHierarchyFather)
    {
        string extFileName = string.Empty;
        string extPathName = string.Empty;
        string? extStandalonePath = null;
        bool externalOutOfRange = false;

        if (fileId > 0)
        {
            if (file.m_Externals != null && fileId - 1 < file.m_Externals.Count)
            {
                var ext = file.m_Externals[fileId - 1];
                extPathName = ext.pathName ?? string.Empty;
                extFileName = !string.IsNullOrWhiteSpace(ext.fileName)
                    ? ext.fileName
                    : ExtractFileName(extPathName);
                extStandalonePath = file.GetStandaloneExternalPath(ext);
            }
            else
            {
                externalOutOfRange = true;
            }
        }

        return new RawDependencyReference
        {
            SourceKey = sourceKey,
            FileId = fileId,
            TargetPathId = pathId,
            RelationLabel = relationLabel,
            ExpectedKind = expectedKind,
            ExactExpectedType = exactExpectedType,
            LocalEvidenceKind = localEvidenceKind,
            IsStructuralBackLink = isStructuralBackLink,
            IsHierarchyFather = isHierarchyFather,
            ExternalFileName = extFileName,
            ExternalPathName = extPathName,
            ExternalStandalonePath = extStandalonePath,
            ExternalOutOfRange = externalOutOfRange
        };
    }

    private void ExtractTypeTreePPtrReferences(
        SerializedFile file,
        FileGraphRecord record,
        Object obj,
        ScopedAssetKey sourceKey,
        HashSet<(int FileId, long PathId, string RelationLabel)> emittedKeys)
    {
        var typeTree = obj.serializedType?.m_Type;
        var nodes = typeTree?.m_Nodes;
        if (nodes == null || nodes.Count == 0)
        {
            return;
        }

        bool hasPotentialPPtr = false;
        for (int i = 0; i < nodes.Count; i++)
        {
            var nodeType = nodes[i].m_Type;
            if (nodeType.StartsWith("PPtr<", StringComparison.Ordinal)
                || string.Equals(nodeType, "ManagedReferencesRegistry", StringComparison.Ordinal))
            {
                hasPotentialPPtr = true;
                break;
            }
        }

        if (!hasPotentialPPtr)
        {
            return;
        }

        OrderedDictionary? dict;
        try
        {
            dict = obj.ToType();
        }
        catch
        {
            return;
        }

        if (dict == null || dict.Count == 0)
        {
            return;
        }

        var schemaRoot = BuildTypeTreeSchema(nodes);
        int visitedEntries = 0;
        WalkTypeTreeValue(
            file,
            record,
            sourceKey,
            dict,
            schemaRoot,
            currentPath: string.Empty,
            depth: 0,
            ref visitedEntries,
            emittedKeys);
    }

    private void WalkTypeTreeValue(
        SerializedFile file,
        FileGraphRecord record,
        ScopedAssetKey sourceKey,
        object? value,
        TypeTreeSchemaNode? schema,
        string currentPath,
        int depth,
        ref int visitedEntries,
        HashSet<(int FileId, long PathId, string RelationLabel)> emittedKeys)
    {
        if (value == null || depth > MaxTypeTreeWalkDepth || visitedEntries >= MaxTypeTreeWalkEntries)
        {
            return;
        }

        visitedEntries++;

        if (value is IDictionary dict)
        {
            if (TryReadPPtrDictionary(dict, out int fileId, out long pathId))
            {
                if (pathId != 0 && fileId >= 0)
                {
                    string label = string.IsNullOrEmpty(currentPath) ? "PPtr" : currentPath;
                    if (!IsSkippedRootTypeTreeField(label))
                    {
                        var (expectedKind, exactType) = ParsePPtrExpectedType(schema?.PPtrTargetTypeName);
                        AddRawReference(
                            file,
                            record,
                            sourceKey,
                            fileId,
                            pathId,
                            label,
                            expectedKind,
                            exactType,
                            DependencyEvidenceKind.TypeTreeReference,
                            isStructuralBackLink: false,
                            isHierarchyFather: false,
                            emittedKeys);
                    }
                }

                return;
            }

            foreach (DictionaryEntry entry in dict)
            {
                if (visitedEntries >= MaxTypeTreeWalkEntries)
                {
                    break;
                }

                string keyName = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                if (depth == 0 && TypeTreeSkipFieldNames.Contains(keyName))
                {
                    continue;
                }

                string nextPath = string.IsNullOrEmpty(currentPath)
                    ? keyName
                    : $"{currentPath}.{keyName}";
                TypeTreeSchemaNode? childSchema = null;
                schema?.Children.TryGetValue(keyName, out childSchema);

                WalkTypeTreeValue(
                    file,
                    record,
                    sourceKey,
                    entry.Value,
                    childSchema,
                    nextPath,
                    depth + 1,
                    ref visitedEntries,
                    emittedKeys);
            }

            return;
        }

        if (value is IList list && value is not byte[])
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (visitedEntries >= MaxTypeTreeWalkEntries)
                {
                    break;
                }

                var item = list[i];
                if (item is KeyValuePair<object, object> mapPair)
                {
                    string keyLabel = FormatMapKey(mapPair.Key, i);
                    string keyPath = $"{currentPath}[{keyLabel}].Key";
                    string valPath = $"{currentPath}[{keyLabel}]";
                    WalkTypeTreeValue(
                        file,
                        record,
                        sourceKey,
                        mapPair.Key,
                        schema?.MapKeySchema,
                        keyPath,
                        depth + 1,
                        ref visitedEntries,
                        emittedKeys);
                    WalkTypeTreeValue(
                        file,
                        record,
                        sourceKey,
                        mapPair.Value,
                        schema?.MapValueSchema,
                        valPath,
                        depth + 1,
                        ref visitedEntries,
                        emittedKeys);
                }
                else
                {
                    string elemPath = $"{currentPath}[{i}]";
                    WalkTypeTreeValue(
                        file,
                        record,
                        sourceKey,
                        item,
                        schema?.ArrayElementSchema,
                        elemPath,
                        depth + 1,
                        ref visitedEntries,
                        emittedKeys);
                }
            }
        }
    }

    private static bool IsSkippedRootTypeTreeField(string path)
    {
        return TypeTreeSkipFieldNames.Contains(path);
    }

    private static string FormatMapKey(object? key, int index)
    {
        if (key is string s && !string.IsNullOrWhiteSpace(s) && s.Length <= 64)
        {
            return s;
        }

        return index.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryReadPPtrDictionary(IDictionary dict, out int fileId, out long pathId)
    {
        fileId = 0;
        pathId = 0;
        if (dict.Count != 2 || !dict.Contains("m_FileID") || !dict.Contains("m_PathID"))
        {
            return false;
        }

        var rawFile = dict["m_FileID"];
        var rawPath = dict["m_PathID"];
        if (rawFile == null || rawPath == null)
        {
            return false;
        }

        try
        {
            fileId = Convert.ToInt32(rawFile, CultureInfo.InvariantCulture);
            pathId = Convert.ToInt64(rawPath, CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static TypeTreeSchemaNode BuildTypeTreeSchema(List<TypeTreeNode> nodes)
    {
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
        var root = new TypeTreeSchemaNode();
        if (nodes.Count <= 1)
        {
            return root;
        }

        BuildTypeTreeChildren(nodes, nextSibling, 1, nodes.Count, root);
        return root;
    }

    private static void BuildTypeTreeChildren(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int startIndex,
        int endIndex,
        TypeTreeSchemaNode parent)
    {
        for (int i = startIndex; i < endIndex; i++)
        {
            var node = nodes[i];
            int childEnd = nextSibling[i];
            var schemaNode = new TypeTreeSchemaNode();

            if (node.m_Type.StartsWith("PPtr<", StringComparison.Ordinal) && node.m_Type.EndsWith('>'))
            {
                schemaNode.PPtrTargetTypeName = node.m_Type.Substring(5, node.m_Type.Length - 6).TrimStart('$');
            }
            else if (node.m_Type == "map")
            {
                int firstIndex = i + 4;
                int secondIndex = firstIndex < childEnd ? nextSibling[firstIndex] : childEnd;
                if (firstIndex < childEnd)
                {
                    schemaNode.MapKeySchema = BuildSingleTypeTreeNode(nodes, nextSibling, firstIndex);
                }
                if (secondIndex < childEnd)
                {
                    schemaNode.MapValueSchema = BuildSingleTypeTreeNode(nodes, nextSibling, secondIndex);
                }
            }
            else if (i + 1 < childEnd && nodes[i + 1].m_Type == "Array")
            {
                int arrayEnd = nextSibling[i + 1];
                int dataIndex = i + 3;
                if (dataIndex < arrayEnd)
                {
                    schemaNode.ArrayElementSchema = BuildSingleTypeTreeNode(nodes, nextSibling, dataIndex);
                }
            }
            else if (node.m_Type == "Array")
            {
                int dataIndex = i + 2;
                if (dataIndex < childEnd)
                {
                    schemaNode.ArrayElementSchema = BuildSingleTypeTreeNode(nodes, nextSibling, dataIndex);
                }
            }
            else if (i + 1 < childEnd)
            {
                BuildTypeTreeChildren(nodes, nextSibling, i + 1, childEnd, schemaNode);
            }

            if (!string.IsNullOrEmpty(node.m_Name) && !parent.Children.ContainsKey(node.m_Name))
            {
                parent.Children[node.m_Name] = schemaNode;
            }

            i = childEnd - 1;
        }
    }

    private static TypeTreeSchemaNode BuildSingleTypeTreeNode(List<TypeTreeNode> nodes, int[] nextSibling, int index)
    {
        var node = nodes[index];
        int childEnd = nextSibling[index];
        var schemaNode = new TypeTreeSchemaNode();

        if (node.m_Type.StartsWith("PPtr<", StringComparison.Ordinal) && node.m_Type.EndsWith('>'))
        {
            schemaNode.PPtrTargetTypeName = node.m_Type.Substring(5, node.m_Type.Length - 6).TrimStart('$');
        }
        else if (node.m_Type == "map")
        {
            int firstIndex = index + 4;
            int secondIndex = firstIndex < childEnd ? nextSibling[firstIndex] : childEnd;
            if (firstIndex < childEnd)
            {
                schemaNode.MapKeySchema = BuildSingleTypeTreeNode(nodes, nextSibling, firstIndex);
            }
            if (secondIndex < childEnd)
            {
                schemaNode.MapValueSchema = BuildSingleTypeTreeNode(nodes, nextSibling, secondIndex);
            }
        }
        else if (index + 1 < childEnd && nodes[index + 1].m_Type == "Array")
        {
            int arrayEnd = nextSibling[index + 1];
            int dataIndex = index + 3;
            if (dataIndex < arrayEnd)
            {
                schemaNode.ArrayElementSchema = BuildSingleTypeTreeNode(nodes, nextSibling, dataIndex);
            }
        }
        else if (index + 1 < childEnd)
        {
            BuildTypeTreeChildren(nodes, nextSibling, index + 1, childEnd, schemaNode);
        }

        return schemaNode;
    }

    private static (ExpectedTargetKind Kind, ClassIDType? ExactType) ParsePPtrExpectedType(string? targetTypeName)
    {
        if (string.IsNullOrWhiteSpace(targetTypeName))
        {
            return (ExpectedTargetKind.AnyObject, null);
        }

        string clean = targetTypeName.Trim().TrimStart('$');
        return clean switch
        {
            "Object" or "EditorExtension" or "NamedObject" => (ExpectedTargetKind.AnyObject, null),
            "GameObject" => (ExpectedTargetKind.GameObject, null),
            "Component" or "Behaviour" => (ExpectedTargetKind.Component, null),
            "Transform" or "RectTransform" => (ExpectedTargetKind.Transform, null),
            "Mesh" => (ExpectedTargetKind.Mesh, null),
            "Material" or "ProceduralMaterial" => (ExpectedTargetKind.Material, null),
            "Shader" => (ExpectedTargetKind.Shader, null),
            "Texture" => (ExpectedTargetKind.Texture, null),
            "Texture2D" => (ExpectedTargetKind.Texture2D, null),
            "Sprite" => (ExpectedTargetKind.Sprite, null),
            "SpriteAtlas" => (ExpectedTargetKind.SpriteAtlas, null),
            "Avatar" => (ExpectedTargetKind.Avatar, null),
            "RuntimeAnimatorController" or "AnimatorController" or "AnimatorOverrideController" => (ExpectedTargetKind.RuntimeAnimatorController, null),
            "AnimationClip" or "Motion" => (ExpectedTargetKind.AnimationClip, null),
            "MonoScript" => (ExpectedTargetKind.MonoScript, null),
            "MonoBehaviour" or "ScriptableObject" => (ExpectedTargetKind.MonoBehaviour, null),
            "TerrainData" => (ExpectedTargetKind.TerrainData, null),
            "TerrainLayer" => (ExpectedTargetKind.TerrainLayer, null),
            "Renderer" => (ExpectedTargetKind.Renderer, null),
            "VideoClip" => (ExpectedTargetKind.VideoClip, null),
            "AudioClip" or "AudioResource" or "SampleClip" => (ExpectedTargetKind.AudioClip, null),
            "Light" => (ExpectedTargetKind.Light, null),
            "LightProbes" => (ExpectedTargetKind.LightProbes, null),
            _ when Enum.TryParse<ClassIDType>(clean, ignoreCase: false, out var parsed)
                && parsed != ClassIDType.UnknownType => (ExpectedTargetKind.ExactClassId, parsed),
            _ => (ExpectedTargetKind.AnyObject, null)
        };
    }

    private static bool IsCompatibleTargetType(
        ExpectedTargetKind expectedKind,
        ClassIDType? exactExpectedType,
        ClassIDType actualType)
    {
        if (actualType == ClassIDType.UnknownType)
        {
            return true;
        }

        return expectedKind switch
        {
            ExpectedTargetKind.AnyObject => true,
            ExpectedTargetKind.GameObject => actualType == ClassIDType.GameObject,
            ExpectedTargetKind.Component => !KnownNonComponentAssetTypes.Contains(actualType),
            ExpectedTargetKind.Transform => actualType is ClassIDType.Transform or ClassIDType.RectTransform,
            ExpectedTargetKind.Mesh => actualType == ClassIDType.Mesh,
            ExpectedTargetKind.Material => actualType is ClassIDType.Material or ClassIDType.ProceduralMaterial,
            ExpectedTargetKind.Shader => actualType == ClassIDType.Shader,
            ExpectedTargetKind.Texture => TextureClassTypes.Contains(actualType),
            ExpectedTargetKind.Texture2D => actualType is ClassIDType.Texture2D or ClassIDType.Texture,
            ExpectedTargetKind.Sprite => actualType == ClassIDType.Sprite,
            ExpectedTargetKind.SpriteAtlas => actualType is ClassIDType.SpriteAtlas or ClassIDType.SpriteAtlasAsset,
            ExpectedTargetKind.Avatar => actualType == ClassIDType.Avatar,
            ExpectedTargetKind.RuntimeAnimatorController => actualType is ClassIDType.RuntimeAnimatorController
                or ClassIDType.AnimatorController
                or ClassIDType.AnimatorOverrideController,
            ExpectedTargetKind.AnimationClip => actualType is ClassIDType.AnimationClip or ClassIDType.Motion or ClassIDType.BlendTree,
            ExpectedTargetKind.MonoScript => actualType == ClassIDType.MonoScript,
            ExpectedTargetKind.MonoBehaviour => actualType == ClassIDType.MonoBehaviour,
            ExpectedTargetKind.TerrainData => actualType == ClassIDType.TerrainData,
            ExpectedTargetKind.TerrainLayer => actualType == ClassIDType.TerrainLayer,
            ExpectedTargetKind.Renderer => RendererClassTypes.Contains(actualType),
            ExpectedTargetKind.VideoClip => actualType == ClassIDType.VideoClip,
            ExpectedTargetKind.AudioClip => actualType is ClassIDType.AudioClip or ClassIDType.SampleClip,
            ExpectedTargetKind.Light => actualType == ClassIDType.Light,
            ExpectedTargetKind.LightProbes => actualType is ClassIDType.LightProbes or ClassIDType.LightProbesLegacy,
            ExpectedTargetKind.ExactClassId => !exactExpectedType.HasValue || actualType == exactExpectedType.Value,
            _ => true
        };
    }

    private static string DescribeExpectedType(ExpectedTargetKind expectedKind, ClassIDType? exactExpectedType)
    {
        return expectedKind == ExpectedTargetKind.ExactClassId && exactExpectedType.HasValue
            ? exactExpectedType.Value.ToString()
            : expectedKind.ToString();
    }

    private void UpsertFileRecord(FileGraphRecord record)
    {
        _fileRecords[record.FileScopeKey] = record;
        for (int i = 0; i < record.Nodes.Count; i++)
        {
            var node = record.Nodes[i];
            _nodes[node.Key] = node;
        }
    }

    private void RemoveFileRecord(string fileScopeKey)
    {
        if (!_fileRecords.Remove(fileScopeKey, out var existing))
        {
            return;
        }

        for (int i = 0; i < existing.Nodes.Count; i++)
        {
            _nodes.Remove(existing.Nodes[i].Key);
        }
    }

    private void ResolveIntraFileEdges(FileGraphRecord record)
    {
        record.ResolvedIntraFileEdges.Clear();
        for (int i = 0; i < record.RawIntraFileReferences.Count; i++)
        {
            var raw = record.RawIntraFileReferences[i];
            if (!record.NodesByPathId.TryGetValue(raw.TargetPathId, out var targetNode))
            {
                record.ResolvedIntraFileEdges.Add(new ResolvedEdgeEntry
                {
                    Edge = new AssetDependencyEdge
                    {
                        Source = raw.SourceKey,
                        Target = null,
                        EvidenceKind = raw.LocalEvidenceKind,
                        ResolutionStatus = DependencyResolutionStatus.Missing,
                        RelationLabel = raw.RelationLabel,
                        ExternalFileName = string.Empty,
                        Reason = $"PathID {raw.TargetPathId} was not found in '{record.RelativeFilePath}'."
                    },
                    IsStructuralBackLink = raw.IsStructuralBackLink,
                    RawRef = raw
                });
                continue;
            }

            if (targetNode.Key == raw.SourceKey)
            {
                record.ResolvedIntraFileEdges.Add(new ResolvedEdgeEntry
                {
                    Edge = new AssetDependencyEdge
                    {
                        Source = raw.SourceKey,
                        Target = targetNode.Key,
                        EvidenceKind = raw.LocalEvidenceKind,
                        ResolutionStatus = DependencyResolutionStatus.Circular,
                        RelationLabel = raw.RelationLabel,
                        ExternalFileName = string.Empty,
                        Reason = $"Self-referential dependency on '{targetNode.Name}' via '{raw.RelationLabel}'."
                    },
                    IsStructuralBackLink = false,
                    RawRef = raw
                });
                continue;
            }

            if (!IsCompatibleTargetType(raw.ExpectedKind, raw.ExactExpectedType, targetNode.Type))
            {
                record.ResolvedIntraFileEdges.Add(new ResolvedEdgeEntry
                {
                    Edge = new AssetDependencyEdge
                    {
                        Source = raw.SourceKey,
                        Target = targetNode.Key,
                        EvidenceKind = raw.LocalEvidenceKind,
                        ResolutionStatus = DependencyResolutionStatus.Incompatible,
                        RelationLabel = raw.RelationLabel,
                        ExternalFileName = string.Empty,
                        Reason = $"Target '{targetNode.Name}' ({targetNode.Type}) is incompatible with expected type '{DescribeExpectedType(raw.ExpectedKind, raw.ExactExpectedType)}'."
                    },
                    IsStructuralBackLink = false,
                    RawRef = raw
                });
                continue;
            }

            record.ResolvedIntraFileEdges.Add(new ResolvedEdgeEntry
            {
                Edge = new AssetDependencyEdge
                {
                    Source = raw.SourceKey,
                    Target = targetNode.Key,
                    EvidenceKind = raw.LocalEvidenceKind,
                    ResolutionStatus = DependencyResolutionStatus.Resolved,
                    RelationLabel = raw.RelationLabel,
                    ExternalFileName = string.Empty,
                    Reason = $"Resolved intra-file reference (m_PathID={raw.TargetPathId})."
                },
                IsStructuralBackLink = raw.IsStructuralBackLink,
                RawRef = raw
            });
        }
    }

    private void ResolveCrossFileEdges(FileGraphRecord record)
    {
        record.ResolvedCrossFileEdges.Clear();
        for (int i = 0; i < record.RawCrossFileReferences.Count; i++)
        {
            var raw = record.RawCrossFileReferences[i];
            var resolved = ResolveSingleCrossFileReference(record, raw);
            record.ResolvedCrossFileEdges.Add(new ResolvedEdgeEntry
            {
                Edge = resolved,
                IsStructuralBackLink = raw.IsStructuralBackLink,
                RawRef = raw
            });
        }
    }

    private AssetDependencyEdge ResolveSingleCrossFileReference(FileGraphRecord sourceRecord, RawDependencyReference raw)
    {
        const DependencyEvidenceKind evidence = DependencyEvidenceKind.ExternalFileReference;

        if (raw.ExternalOutOfRange)
        {
            return new AssetDependencyEdge
            {
                Source = raw.SourceKey,
                Target = null,
                EvidenceKind = evidence,
                ResolutionStatus = DependencyResolutionStatus.Missing,
                RelationLabel = raw.RelationLabel,
                ExternalFileName = string.Empty,
                Reason = $"External file index m_FileID={raw.FileId} is out of range for '{sourceRecord.RelativeFilePath}'."
            };
        }

        string extDisplay = !string.IsNullOrWhiteSpace(raw.ExternalFileName)
            ? raw.ExternalFileName
            : raw.ExternalPathName;

        var matchingFiles = FindMatchingExternalFiles(sourceRecord, raw);
        if (matchingFiles.Count == 0)
        {
            return new AssetDependencyEdge
            {
                Source = raw.SourceKey,
                Target = null,
                EvidenceKind = evidence,
                ResolutionStatus = DependencyResolutionStatus.Missing,
                RelationLabel = raw.RelationLabel,
                ExternalFileName = extDisplay,
                Reason = $"External file '{extDisplay}' is not loaded."
            };
        }

        if (matchingFiles.Count == 1)
        {
            var targetFile = matchingFiles[0];
            if (!targetFile.NodesByPathId.TryGetValue(raw.TargetPathId, out var targetNode))
            {
                return new AssetDependencyEdge
                {
                    Source = raw.SourceKey,
                    Target = null,
                    EvidenceKind = evidence,
                    ResolutionStatus = DependencyResolutionStatus.Missing,
                    RelationLabel = raw.RelationLabel,
                    ExternalFileName = extDisplay,
                    Reason = $"PathID {raw.TargetPathId} was not found in external file '{targetFile.RelativeFilePath}'."
                };
            }

            if (targetNode.Key == raw.SourceKey)
            {
                return new AssetDependencyEdge
                {
                    Source = raw.SourceKey,
                    Target = targetNode.Key,
                    EvidenceKind = evidence,
                    ResolutionStatus = DependencyResolutionStatus.Circular,
                    RelationLabel = raw.RelationLabel,
                    ExternalFileName = extDisplay,
                    Reason = $"Self-referential external dependency via '{raw.RelationLabel}'."
                };
            }

            if (!IsCompatibleTargetType(raw.ExpectedKind, raw.ExactExpectedType, targetNode.Type))
            {
                return new AssetDependencyEdge
                {
                    Source = raw.SourceKey,
                    Target = targetNode.Key,
                    EvidenceKind = evidence,
                    ResolutionStatus = DependencyResolutionStatus.Incompatible,
                    RelationLabel = raw.RelationLabel,
                    ExternalFileName = extDisplay,
                    Reason = $"External target '{targetNode.Name}' ({targetNode.Type}) in '{targetFile.RelativeFilePath}' is incompatible with expected type '{DescribeExpectedType(raw.ExpectedKind, raw.ExactExpectedType)}'."
                };
            }

            return new AssetDependencyEdge
            {
                Source = raw.SourceKey,
                Target = targetNode.Key,
                EvidenceKind = evidence,
                ResolutionStatus = DependencyResolutionStatus.Resolved,
                RelationLabel = raw.RelationLabel,
                ExternalFileName = extDisplay,
                Reason = $"Resolved via external file '{targetFile.RelativeFilePath}' (m_FileID={raw.FileId}, m_PathID={raw.TargetPathId})."
            };
        }

        // Multiple loaded files match the external filename -> NEVER silently pick one as proven!
        var candidates = new List<ScopedAssetKey>();
        for (int i = 0; i < matchingFiles.Count; i++)
        {
            if (matchingFiles[i].NodesByPathId.TryGetValue(raw.TargetPathId, out var candidateNode))
            {
                candidates.Add(candidateNode.Key);
            }
        }

        candidates.Sort();

        if (candidates.Count == 0)
        {
            return new AssetDependencyEdge
            {
                Source = raw.SourceKey,
                Target = null,
                EvidenceKind = evidence,
                ResolutionStatus = DependencyResolutionStatus.Missing,
                RelationLabel = raw.RelationLabel,
                ExternalFileName = extDisplay,
                Reason = $"External file '{extDisplay}' matched {matchingFiles.Count} loaded files, but none contains PathID {raw.TargetPathId}."
            };
        }

        string fileList = string.Join(", ", matchingFiles.Select(static f => f.FileScopeKey).OrderBy(static s => s, ScopedAssetKey.ScopeComparer));
        return new AssetDependencyEdge
        {
            Source = raw.SourceKey,
            Target = null,
            CandidateTargets = candidates,
            EvidenceKind = evidence,
            ResolutionStatus = DependencyResolutionStatus.Ambiguous,
            RelationLabel = raw.RelationLabel,
            ExternalFileName = extDisplay,
            Reason = $"Ambiguous external reference '{extDisplay}' (PathID {raw.TargetPathId}) matches {matchingFiles.Count} loaded files [{fileList}] with {candidates.Count} candidate target(s)."
        };
    }

    private List<FileGraphRecord> FindMatchingExternalFiles(FileGraphRecord sourceRecord, RawDependencyReference raw)
    {
        var matches = new List<FileGraphRecord>();

        // 1. Exact standalone sibling path match (only when source is a standalone file on disk)
        if (!string.IsNullOrWhiteSpace(raw.ExternalStandalonePath))
        {
            string normalizedSibling = NormalizePathForComparison(raw.ExternalStandalonePath);
            foreach (var candidate in _fileRecords.Values)
            {
                if (!string.IsNullOrWhiteSpace(candidate.OriginalPath)
                    && string.Equals(NormalizePathForComparison(candidate.OriginalPath), normalizedSibling, ScopedAssetKey.ScopeComparison))
                {
                    matches.Add(candidate);
                }
            }

            if (matches.Count > 0)
            {
                return matches;
            }
        }

        // 2. Exact relative/pathName suffix match when pathName specifies a subdirectory
        string normalizedExtPath = (raw.ExternalPathName ?? string.Empty).Replace('\\', '/').Trim();
        if (normalizedExtPath.Contains('/', StringComparison.Ordinal)
            && !normalizedExtPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
            && !normalizedExtPath.StartsWith("library/", StringComparison.OrdinalIgnoreCase))
        {
            string trimmedExtPath = normalizedExtPath.TrimStart('/');
            foreach (var candidate in _fileRecords.Values)
            {
                string candRel = candidate.RelativeFilePath.Replace('\\', '/');
                string candOrig = candidate.OriginalPath.Replace('\\', '/');
                if (string.Equals(candRel, trimmedExtPath, ScopedAssetKey.ScopeComparison)
                    || candRel.EndsWith("/" + trimmedExtPath, ScopedAssetKey.ScopeComparison)
                    || candOrig.EndsWith("/" + trimmedExtPath, ScopedAssetKey.ScopeComparison))
                {
                    matches.Add(candidate);
                }
            }

            if (matches.Count > 0)
            {
                return matches;
            }
        }

        // 3. Filename match across loaded files (case-insensitive to match Unity m_Externals conventions)
        string extName = ExtractFileName(raw.ExternalFileName);
        string extPathFile = ExtractFileName(raw.ExternalPathName);

        foreach (var candidate in _fileRecords.Values)
        {
            if (IsExternalFilenameMatch(candidate, extName, extPathFile))
            {
                matches.Add(candidate);
            }
        }

        // If the only extra match was the source file itself alongside other distinct files, prefer non-self matches
        // unless the external filename actually matches multiple non-self files.
        if (matches.Count > 1 && matches.Any(m => !string.Equals(m.FileScopeKey, sourceRecord.FileScopeKey, ScopedAssetKey.ScopeComparison)))
        {
            matches.RemoveAll(m => string.Equals(m.FileScopeKey, sourceRecord.FileScopeKey, ScopedAssetKey.ScopeComparison));
        }

        return matches;
    }

    private static bool IsExternalFilenameMatch(FileGraphRecord candidate, string extName, string extPathFile)
    {
        if (!string.IsNullOrEmpty(extName)
            && (string.Equals(ExtractFileName(candidate.FileName), extName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ExtractFileName(candidate.OriginalPath), extName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ExtractFileName(candidate.FullName), extName, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(extPathFile)
            && (string.Equals(ExtractFileName(candidate.FileName), extPathFile, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ExtractFileName(candidate.OriginalPath), extPathFile, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ExtractFileName(candidate.FullName), extPathFile, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static void CollectFileMatchNames(FileGraphRecord record, HashSet<string> targetSet)
    {
        AddIfNonEmpty(targetSet, ExtractFileName(record.FileName));
        AddIfNonEmpty(targetSet, ExtractFileName(record.OriginalPath));
        AddIfNonEmpty(targetSet, ExtractFileName(record.FullName));
        AddIfNonEmpty(targetSet, ExtractFileName(record.RelativeFilePath));
    }

    private static void AddIfNonEmpty(HashSet<string> set, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            set.Add(value);
        }
    }

    private static bool NeedsCrossFileReresolution(
        FileGraphRecord record,
        HashSet<string> changedScopes,
        HashSet<string> affectedExternalNames)
    {
        if (record.RawCrossFileReferences.Count == 0)
        {
            return false;
        }

        foreach (var extName in record.ReferencedExternalFileNames)
        {
            if (affectedExternalNames.Contains(extName))
            {
                return true;
            }
        }

        for (int i = 0; i < record.ResolvedCrossFileEdges.Count; i++)
        {
            var edge = record.ResolvedCrossFileEdges[i].Edge;
            if (edge.Target.HasValue && changedScopes.Contains(edge.Target.Value.FileScopeKey))
            {
                return true;
            }

            for (int c = 0; c < edge.CandidateTargets.Count; c++)
            {
                if (changedScopes.Contains(edge.CandidateTargets[c].FileScopeKey))
                {
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(edge.ExternalFileName)
                && affectedExternalNames.Contains(ExtractFileName(edge.ExternalFileName)))
            {
                return true;
            }
        }

        return false;
    }

    private void FinalizeGraphState()
    {
        _allEdges.Clear();
        _outgoingBySource.Clear();
        _incomingByTarget.Clear();
        _ambiguousByCandidate.Clear();
        _addressablesEdges.Clear();
        _heuristicEdges.Clear();

        // 1. Gather all per-file resolved entries
        var workingEntries = new List<ResolvedEdgeEntry>();
        foreach (var record in _fileRecords.Values.OrderBy(static f => f.FileScopeKey, ScopedAssetKey.ScopeComparer))
        {
            workingEntries.AddRange(record.ResolvedIntraFileEdges);
            workingEntries.AddRange(record.ResolvedCrossFileEdges);
        }

        // 2. Build optional Addressables catalog dependency edges
        BuildAddressablesEdges(workingEntries);

        // 3. Detect multi-node cycles on non-structural-backlink resolved edges
        var cyclicEntryIndices = DetectCycleClosingEdgeIndices(workingEntries);

        // Also verify Transform.m_Father chains for cyclic parent pointers even if reciprocated by m_Children
        var extraCircularFatherEdges = DetectTransformFatherCycleEdges(workingEntries);

        for (int i = 0; i < workingEntries.Count; i++)
        {
            var entry = workingEntries[i];
            if (cyclicEntryIndices.Contains(i) && entry.Edge.ResolutionStatus == DependencyResolutionStatus.Resolved)
            {
                var orig = entry.Edge;
                _allEdges.Add(new AssetDependencyEdge
                {
                    Source = orig.Source,
                    Target = orig.Target,
                    CandidateTargets = orig.CandidateTargets,
                    EvidenceKind = orig.EvidenceKind,
                    ResolutionStatus = DependencyResolutionStatus.Circular,
                    RelationLabel = orig.RelationLabel,
                    ExternalFileName = orig.ExternalFileName,
                    Reason = $"Circular dependency detected along '{orig.RelationLabel}' ({orig.Source.FormattedKey} -> {orig.Target?.FormattedKey})."
                });
            }
            else
            {
                _allEdges.Add(entry.Edge);
            }
        }

        _allEdges.AddRange(extraCircularFatherEdges);

        // 4. Opt-in heuristic matches (strictly marked EvidenceKind = HeuristicMatch, IsProven = false)
        if (_options.IncludeHeuristicMatches)
        {
            BuildHeuristicEdges(workingEntries);
            _allEdges.AddRange(_heuristicEdges);
        }

        // 5. Sort deterministically and build adjacency indices
        _allEdges.Sort(CompareEdges);

        for (int i = 0; i < _allEdges.Count; i++)
        {
            var edge = _allEdges[i];
            if (!_outgoingBySource.TryGetValue(edge.Source, out var outList))
            {
                outList = new List<AssetDependencyEdge>();
                _outgoingBySource[edge.Source] = outList;
            }
            outList.Add(edge);

            if (edge.Target.HasValue)
            {
                var target = edge.Target.Value;
                if (!_incomingByTarget.TryGetValue(target, out var inList))
                {
                    inList = new List<AssetDependencyEdge>();
                    _incomingByTarget[target] = inList;
                }
                inList.Add(edge);
            }

            if (edge.ResolutionStatus == DependencyResolutionStatus.Ambiguous && edge.CandidateTargets.Count > 0)
            {
                for (int c = 0; c < edge.CandidateTargets.Count; c++)
                {
                    var candidateKey = edge.CandidateTargets[c];
                    if (!_ambiguousByCandidate.TryGetValue(candidateKey, out var ambList))
                    {
                        ambList = new List<AssetDependencyEdge>();
                        _ambiguousByCandidate[candidateKey] = ambList;
                    }
                    ambList.Add(edge);
                }
            }
        }

        // 6. Compute node grouping metadata (SceneOrPrefabGroup, MaterialGroup, SkeletonGroup)
        AssignNodeGroups();
    }

    private void BuildAddressablesEdges(List<ResolvedEdgeEntry> workingEntries)
    {
        var links = _options.AddressablesLinks;
        if (links == null || links.Count == 0)
        {
            return;
        }

        var filesByBundleName = new Dictionary<string, List<FileGraphRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in _fileRecords.Values)
        {
            string bundleName = ExtractFileName(record.OriginalPath);
            if (!string.IsNullOrWhiteSpace(bundleName))
            {
                AddFileToLookup(filesByBundleName, bundleName, record);
            }
            string fileName = ExtractFileName(record.FileName);
            if (!string.IsNullOrWhiteSpace(fileName) && !string.Equals(fileName, bundleName, StringComparison.OrdinalIgnoreCase))
            {
                AddFileToLookup(filesByBundleName, fileName, record);
            }
        }

        static void AddFileToLookup(Dictionary<string, List<FileGraphRecord>> map, string name, FileGraphRecord rec)
        {
            if (!map.TryGetValue(name, out var list))
            {
                list = new List<FileGraphRecord>();
                map[name] = list;
            }
            if (!list.Contains(rec))
            {
                list.Add(rec);
            }
        }

        foreach (var link in links)
        {
            if (link == null || string.IsNullOrWhiteSpace(link.SourceBundleFileName) || string.IsNullOrWhiteSpace(link.TargetBundleFileName))
            {
                continue;
            }

            string srcName = ExtractFileName(link.SourceBundleFileName);
            string dstName = ExtractFileName(link.TargetBundleFileName);
            if (!filesByBundleName.TryGetValue(srcName, out var sourceRecords) || sourceRecords.Count == 0)
            {
                continue;
            }

            string label = string.IsNullOrWhiteSpace(link.RelationLabel) ? "AddressablesDependency" : link.RelationLabel;
            filesByBundleName.TryGetValue(dstName, out var targetRecords);

            foreach (var srcRec in sourceRecords)
            {
                var srcAnchor = GetRepresentativeBundleNode(srcRec);
                if (srcAnchor == null)
                {
                    continue;
                }

                if (targetRecords == null || targetRecords.Count == 0)
                {
                    var missingEdge = new AssetDependencyEdge
                    {
                        Source = srcAnchor.Key,
                        Target = null,
                        EvidenceKind = DependencyEvidenceKind.AddressablesCatalog,
                        ResolutionStatus = DependencyResolutionStatus.Missing,
                        RelationLabel = label,
                        ExternalFileName = dstName,
                        Reason = $"Addressables catalog dependency bundle '{dstName}' is not loaded."
                    };
                    _addressablesEdges.Add(missingEdge);
                    workingEntries.Add(new ResolvedEdgeEntry { Edge = missingEdge });
                }
                else if (targetRecords.Count == 1)
                {
                    var dstAnchor = GetRepresentativeBundleNode(targetRecords[0]);
                    if (dstAnchor == null)
                    {
                        continue;
                    }

                    bool selfLoop = dstAnchor.Key == srcAnchor.Key;
                    var resolvedEdge = new AssetDependencyEdge
                    {
                        Source = srcAnchor.Key,
                        Target = dstAnchor.Key,
                        EvidenceKind = DependencyEvidenceKind.AddressablesCatalog,
                        ResolutionStatus = selfLoop ? DependencyResolutionStatus.Circular : DependencyResolutionStatus.Resolved,
                        RelationLabel = label,
                        ExternalFileName = dstName,
                        Reason = selfLoop
                            ? $"Circular Addressables catalog dependency on bundle '{dstName}'."
                            : $"Resolved via Addressables catalog dependency to '{targetRecords[0].RelativeFilePath}'."
                    };
                    _addressablesEdges.Add(resolvedEdge);
                    workingEntries.Add(new ResolvedEdgeEntry { Edge = resolvedEdge });
                }
                else
                {
                    var candidates = targetRecords
                        .Select(GetRepresentativeBundleNode)
                        .Where(static n => n != null)
                        .Select(static n => n!.Key)
                        .OrderBy(static k => k)
                        .ToList();
                    var ambEdge = new AssetDependencyEdge
                    {
                        Source = srcAnchor.Key,
                        Target = null,
                        CandidateTargets = candidates,
                        EvidenceKind = DependencyEvidenceKind.AddressablesCatalog,
                        ResolutionStatus = DependencyResolutionStatus.Ambiguous,
                        RelationLabel = label,
                        ExternalFileName = dstName,
                        Reason = $"Ambiguous Addressables catalog dependency '{dstName}' matches {candidates.Count} loaded bundles."
                    };
                    _addressablesEdges.Add(ambEdge);
                    workingEntries.Add(new ResolvedEdgeEntry { Edge = ambEdge });
                }
            }
        }
    }

    private static AssetGraphNode? GetRepresentativeBundleNode(FileGraphRecord record)
    {
        for (int i = 0; i < record.Nodes.Count; i++)
        {
            if (record.Nodes[i].Type == ClassIDType.AssetBundle)
            {
                return record.Nodes[i];
            }
        }

        return record.Nodes.Count > 0 ? record.Nodes.OrderBy(static n => n.Key).First() : null;
    }

    private HashSet<int> DetectCycleClosingEdgeIndices(List<ResolvedEdgeEntry> entries)
    {
        var outgoingIndices = new Dictionary<ScopedAssetKey, List<int>>();
        var allNodes = new SortedSet<ScopedAssetKey>();

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.IsStructuralBackLink
                || entry.Edge.ResolutionStatus != DependencyResolutionStatus.Resolved
                || !entry.Edge.Target.HasValue
                || entry.Edge.EvidenceKind == DependencyEvidenceKind.HeuristicMatch)
            {
                continue;
            }

            if (!outgoingIndices.TryGetValue(entry.Edge.Source, out var list))
            {
                list = new List<int>();
                outgoingIndices[entry.Edge.Source] = list;
            }

            list.Add(i);
            allNodes.Add(entry.Edge.Source);
            allNodes.Add(entry.Edge.Target.Value);
        }

        // Sort each adjacency list deterministically by (Target, RelationLabel)
        foreach (var list in outgoingIndices.Values)
        {
            list.Sort((a, b) => CompareEdges(entries[a].Edge, entries[b].Edge));
        }

        var state = new Dictionary<ScopedAssetKey, byte>(); // 0 = unvisited, 1 = visiting (on stack), 2 = finished
        var cycleClosing = new HashSet<int>();
        var stack = new Stack<(ScopedAssetKey Node, int EdgeOffset)>();

        foreach (var startNode in allNodes)
        {
            if (state.ContainsKey(startNode))
            {
                continue;
            }

            state[startNode] = 1;
            stack.Push((startNode, 0));

            while (stack.Count > 0)
            {
                var (node, edgeOffset) = stack.Pop();
                if (!outgoingIndices.TryGetValue(node, out var adj) || edgeOffset >= adj.Count)
                {
                    state[node] = 2;
                    continue;
                }

                stack.Push((node, edgeOffset + 1));

                int edgeIdx = adj[edgeOffset];
                var target = entries[edgeIdx].Edge.Target!.Value;

                if (!state.TryGetValue(target, out byte targetState))
                {
                    state[target] = 1;
                    stack.Push((target, 0));
                }
                else if (targetState == 1)
                {
                    cycleClosing.Add(edgeIdx);
                }
            }
        }

        return cycleClosing;
    }

    private List<AssetDependencyEdge> DetectTransformFatherCycleEdges(List<ResolvedEdgeEntry> existingEntries)
    {
        var extraCircular = new List<AssetDependencyEdge>();
        var existingFatherSources = new HashSet<(ScopedAssetKey Source, ScopedAssetKey Target)>();
        for (int i = 0; i < existingEntries.Count; i++)
        {
            var e = existingEntries[i].Edge;
            if (e.RelationLabel == "m_Father" && e.Target.HasValue)
            {
                existingFatherSources.Add((e.Source, e.Target.Value));
            }
        }

        var fatherTargetByTransform = new Dictionary<ScopedAssetKey, (ScopedAssetKey Target, RawDependencyReference Raw)>();
        foreach (var record in _fileRecords.Values)
        {
            for (int i = 0; i < record.TransformFatherRefs.Count; i++)
            {
                var raw = record.TransformFatherRefs[i];
                if (raw.FileId == 0 && record.NodesByPathId.TryGetValue(raw.TargetPathId, out var targetNode))
                {
                    fatherTargetByTransform[raw.SourceKey] = (targetNode.Key, raw);
                }
                else if (raw.FileId > 0)
                {
                    var matchingFiles = FindMatchingExternalFiles(record, raw);
                    if (matchingFiles.Count == 1 && matchingFiles[0].NodesByPathId.TryGetValue(raw.TargetPathId, out var extTarget))
                    {
                        fatherTargetByTransform[raw.SourceKey] = (extTarget.Key, raw);
                    }
                }
            }
        }

        var globalVisited = new HashSet<ScopedAssetKey>();
        foreach (var start in fatherTargetByTransform.Keys.OrderBy(static k => k))
        {
            if (globalVisited.Contains(start))
            {
                continue;
            }

            var pathVisited = new HashSet<ScopedAssetKey>();
            var current = start;
            while (fatherTargetByTransform.TryGetValue(current, out var step))
            {
                pathVisited.Add(current);
                globalVisited.Add(current);

                if (pathVisited.Contains(step.Target))
                {
                    if (existingFatherSources.Add((current, step.Target)))
                    {
                        extraCircular.Add(new AssetDependencyEdge
                        {
                            Source = current,
                            Target = step.Target,
                            EvidenceKind = step.Raw.FileId == 0
                                ? DependencyEvidenceKind.SerializedPPtr
                                : DependencyEvidenceKind.ExternalFileReference,
                            ResolutionStatus = DependencyResolutionStatus.Circular,
                            RelationLabel = "m_Father",
                            ExternalFileName = step.Raw.ExternalFileName,
                            Reason = $"Circular Transform m_Father hierarchy loop ({current.FormattedKey} -> {step.Target.FormattedKey})."
                        });
                    }
                    break;
                }

                if (globalVisited.Contains(step.Target))
                {
                    break;
                }

                current = step.Target;
            }
        }

        return extraCircular;
    }

    private void BuildHeuristicEdges(List<ResolvedEdgeEntry> workingEntries)
    {
        var existingPairs = new HashSet<(ScopedAssetKey Source, ScopedAssetKey Target)>();
        var nodesWithProvenIncoming = new HashSet<ScopedAssetKey>();

        for (int i = 0; i < workingEntries.Count; i++)
        {
            var edge = workingEntries[i].Edge;
            if (edge.Target.HasValue)
            {
                existingPairs.Add((edge.Source, edge.Target.Value));
                if (edge.IsProven)
                {
                    nodesWithProvenIncoming.Add(edge.Target.Value);
                }
            }
        }

        var emittedHeuristics = new HashSet<(ScopedAssetKey Source, ScopedAssetKey Target, string Relation)>();

        // Index nodes by PathId for unresolved external PathId heuristic matching
        var nodesByPathId = new Dictionary<long, List<AssetGraphNode>>();
        var shadersByName = new Dictionary<string, List<AssetGraphNode>>(StringComparer.OrdinalIgnoreCase);
        var materials = new List<AssetGraphNode>();
        var unreferencedTextures = new List<AssetGraphNode>();

        foreach (var node in _nodes.Values.OrderBy(static n => n.Key))
        {
            if (!nodesByPathId.TryGetValue(node.Key.PathId, out var pathList))
            {
                pathList = new List<AssetGraphNode>();
                nodesByPathId[node.Key.PathId] = pathList;
            }
            pathList.Add(node);

            if (node.Type == ClassIDType.Shader && !string.IsNullOrWhiteSpace(node.Name))
            {
                if (!shadersByName.TryGetValue(node.Name, out var shaderList))
                {
                    shaderList = new List<AssetGraphNode>();
                    shadersByName[node.Name] = shaderList;
                }
                shaderList.Add(node);
            }
            else if (node.Type is ClassIDType.Material or ClassIDType.ProceduralMaterial && !string.IsNullOrWhiteSpace(node.Name))
            {
                materials.Add(node);
            }
            else if (node.Type == ClassIDType.Texture2D && !string.IsNullOrWhiteSpace(node.Name) && !nodesWithProvenIncoming.Contains(node.Key))
            {
                unreferencedTextures.Add(node);
            }
        }

        // H1: Unresolved Missing cross-file PPtrs -> compatible PathID in another loaded file
        for (int i = 0; i < workingEntries.Count; i++)
        {
            var entry = workingEntries[i];
            if (entry.RawRef == null
                || entry.RawRef.FileId <= 0
                || entry.Edge.ResolutionStatus != DependencyResolutionStatus.Missing)
            {
                continue;
            }

            if (!nodesByPathId.TryGetValue(entry.RawRef.TargetPathId, out var candidates))
            {
                continue;
            }

            for (int c = 0; c < candidates.Count; c++)
            {
                var candidate = candidates[c];
                if (string.Equals(candidate.Key.FileScopeKey, entry.Edge.Source.FileScopeKey, ScopedAssetKey.ScopeComparison))
                {
                    continue;
                }

                if (!IsCompatibleTargetType(entry.RawRef.ExpectedKind, entry.RawRef.ExactExpectedType, candidate.Type))
                {
                    continue;
                }

                if (emittedHeuristics.Add((entry.Edge.Source, candidate.Key, entry.Edge.RelationLabel)))
                {
                    _heuristicEdges.Add(new AssetDependencyEdge
                    {
                        Source = entry.Edge.Source,
                        Target = candidate.Key,
                        EvidenceKind = DependencyEvidenceKind.HeuristicMatch,
                        ResolutionStatus = DependencyResolutionStatus.Resolved,
                        RelationLabel = entry.Edge.RelationLabel,
                        ExternalFileName = entry.Edge.ExternalFileName,
                        Reason = $"Heuristic match (unproven): external '{entry.Edge.ExternalFileName}' is missing, but '{candidate.RelativeFilePath}' contains compatible {candidate.Type} at PathID {candidate.Key.PathId}."
                    });
                }
            }
        }

        // H2: Shader m_FallbackName name match
        foreach (var record in _fileRecords.Values)
        {
            foreach (var kvp in record.ShaderFallbackNames)
            {
                if (!shadersByName.TryGetValue(kvp.Value, out var matchedShaders))
                {
                    continue;
                }

                for (int s = 0; s < matchedShaders.Count; s++)
                {
                    var targetShader = matchedShaders[s];
                    if (targetShader.Key == kvp.Key || existingPairs.Contains((kvp.Key, targetShader.Key)))
                    {
                        continue;
                    }

                    if (emittedHeuristics.Add((kvp.Key, targetShader.Key, "m_FallbackName")))
                    {
                        _heuristicEdges.Add(new AssetDependencyEdge
                        {
                            Source = kvp.Key,
                            Target = targetShader.Key,
                            EvidenceKind = DependencyEvidenceKind.HeuristicMatch,
                            ResolutionStatus = DependencyResolutionStatus.Resolved,
                            RelationLabel = "m_FallbackName",
                            ExternalFileName = string.Empty,
                            Reason = $"Heuristic match (unproven): shader fallback name '{kvp.Value}' matches loaded shader '{targetShader.Name}'."
                        });
                    }
                }
            }
        }

        // H3: Naming convention match between Material and unreferenced Texture2D (e.g. "hero_mat" -> "hero_mat_albedo")
        for (int m = 0; m < materials.Count; m++)
        {
            var mat = materials[m];
            for (int t = 0; t < unreferencedTextures.Count; t++)
            {
                var tex = unreferencedTextures[t];
                if (existingPairs.Contains((mat.Key, tex.Key)))
                {
                    continue;
                }

                if (MatchesHeuristicMaterialTextureName(mat.Name, tex.Name)
                    && emittedHeuristics.Add((mat.Key, tex.Key, "HeuristicTextureNameMatch")))
                {
                    _heuristicEdges.Add(new AssetDependencyEdge
                    {
                        Source = mat.Key,
                        Target = tex.Key,
                        EvidenceKind = DependencyEvidenceKind.HeuristicMatch,
                        ResolutionStatus = DependencyResolutionStatus.Resolved,
                        RelationLabel = "HeuristicTextureNameMatch",
                        ExternalFileName = string.Empty,
                        Reason = $"Heuristic match (unproven): texture '{tex.Name}' follows naming convention for material '{mat.Name}'."
                    });
                }
            }
        }
    }

    private static bool MatchesHeuristicMaterialTextureName(string materialName, string textureName)
    {
        if (textureName.Length <= materialName.Length
            || !textureName.StartsWith(materialName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string suffix = textureName.Substring(materialName.Length);
        for (int i = 0; i < HeuristicTextureNameSuffixes.Length; i++)
        {
            if (string.Equals(suffix, HeuristicTextureNameSuffixes[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void AssignNodeGroups()
    {
        foreach (var node in _nodes.Values)
        {
            node.SceneOrPrefabGroup = null;
            node.MaterialGroup = null;
            node.SkeletonGroup = null;
        }

        // Build Transform parent map (from m_Children and m_Father) and GameObject <-> Transform maps
        var parentByTransform = new Dictionary<ScopedAssetKey, ScopedAssetKey>();
        var gameObjectByTransform = new Dictionary<ScopedAssetKey, ScopedAssetKey>();
        var transformByGameObject = new Dictionary<ScopedAssetKey, ScopedAssetKey>();
        var ownerGameObjectByComponent = new Dictionary<ScopedAssetKey, ScopedAssetKey>();

        foreach (var edge in _allEdges)
        {
            if (!edge.IsProven || !edge.Target.HasValue)
            {
                continue;
            }

            if (edge.RelationLabel.StartsWith("m_Children[", StringComparison.Ordinal))
            {
                parentByTransform.TryAdd(edge.Target.Value, edge.Source);
            }
            else if (edge.RelationLabel == "m_Father")
            {
                parentByTransform.TryAdd(edge.Source, edge.Target.Value);
            }
            else if (edge.RelationLabel == "m_GameObject"
                && _nodes.TryGetValue(edge.Source, out var srcNode)
                && srcNode.Type is ClassIDType.Transform or ClassIDType.RectTransform)
            {
                gameObjectByTransform.TryAdd(edge.Source, edge.Target.Value);
                transformByGameObject.TryAdd(edge.Target.Value, edge.Source);
            }
            else if (edge.RelationLabel.StartsWith("m_Components[", StringComparison.Ordinal))
            {
                ownerGameObjectByComponent.TryAdd(edge.Target.Value, edge.Source);
                if (_nodes.TryGetValue(edge.Target.Value, out var compNode)
                    && compNode.Type is ClassIDType.Transform or ClassIDType.RectTransform)
                {
                    gameObjectByTransform.TryAdd(edge.Target.Value, edge.Source);
                    transformByGameObject.TryAdd(edge.Source, edge.Target.Value);
                }
            }
        }

        ScopedAssetKey FindRootTransform(ScopedAssetKey transformKey)
        {
            var visited = new HashSet<ScopedAssetKey> { transformKey };
            var current = transformKey;
            while (parentByTransform.TryGetValue(current, out var parent) && visited.Add(parent))
            {
                current = parent;
            }

            return current;
        }

        // 1. Scene / Prefab / Hierarchy grouping
        foreach (var node in _nodes.Values.OrderBy(static n => n.Key))
        {
            ScopedAssetKey? rootGoKey = null;
            if (node.Type is ClassIDType.Transform or ClassIDType.RectTransform)
            {
                var rootTr = FindRootTransform(node.Key);
                if (gameObjectByTransform.TryGetValue(rootTr, out var goKey))
                {
                    rootGoKey = goKey;
                }
            }
            else if (node.Type == ClassIDType.GameObject)
            {
                if (transformByGameObject.TryGetValue(node.Key, out var trKey))
                {
                    var rootTr = FindRootTransform(trKey);
                    rootGoKey = gameObjectByTransform.TryGetValue(rootTr, out var goKey) ? goKey : node.Key;
                }
                else
                {
                    rootGoKey = node.Key;
                }
            }
            else if (ownerGameObjectByComponent.TryGetValue(node.Key, out var ownerGo))
            {
                if (transformByGameObject.TryGetValue(ownerGo, out var trKey))
                {
                    var rootTr = FindRootTransform(trKey);
                    rootGoKey = gameObjectByTransform.TryGetValue(rootTr, out var goKey) ? goKey : ownerGo;
                }
                else
                {
                    rootGoKey = ownerGo;
                }
            }

            if (rootGoKey.HasValue && _nodes.TryGetValue(rootGoKey.Value, out var rootGo))
            {
                node.SceneOrPrefabGroup = !string.IsNullOrWhiteSpace(rootGo.ContainerPath)
                    ? rootGo.ContainerPath
                    : (!string.IsNullOrWhiteSpace(rootGo.Name) ? rootGo.Name : rootGo.Key.FormattedKey);
            }
            else if (!string.IsNullOrWhiteSpace(node.ContainerPath)
                && (node.ContainerPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)
                    || node.ContainerPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)))
            {
                node.SceneOrPrefabGroup = node.ContainerPath;
            }
            else if (_fileRecords.TryGetValue(node.Key.FileScopeKey, out var rec) && rec.IsSceneFile)
            {
                node.SceneOrPrefabGroup = rec.RelativeFilePath;
            }
        }

        // 2. Material grouping
        foreach (var matNode in _nodes.Values
            .Where(static n => n.Type is ClassIDType.Material or ClassIDType.ProceduralMaterial)
            .OrderBy(static n => n.Key))
        {
            string groupLabel = !string.IsNullOrWhiteSpace(matNode.Name)
                ? matNode.Name
                : matNode.Key.FormattedKey;
            matNode.MaterialGroup = groupLabel;

            if (_outgoingBySource.TryGetValue(matNode.Key, out var matDeps))
            {
                for (int i = 0; i < matDeps.Count; i++)
                {
                    var edge = matDeps[i];
                    if (edge.IsProven && edge.Target.HasValue
                        && _nodes.TryGetValue(edge.Target.Value, out var depNode)
                        && string.IsNullOrEmpty(depNode.MaterialGroup))
                    {
                        depNode.MaterialGroup = groupLabel;
                    }
                }
            }

            if (_incomingByTarget.TryGetValue(matNode.Key, out var matConsumers))
            {
                for (int i = 0; i < matConsumers.Count; i++)
                {
                    var edge = matConsumers[i];
                    if (edge.IsProven
                        && _nodes.TryGetValue(edge.Source, out var consumerNode)
                        && RendererClassTypes.Contains(consumerNode.Type)
                        && string.IsNullOrEmpty(consumerNode.MaterialGroup))
                    {
                        consumerNode.MaterialGroup = groupLabel;
                    }
                }
            }
        }

        // 3. Skeleton grouping (SkinnedMeshRenderer -> m_RootBone, m_Bones, m_Mesh, owning GameObject, and Animator/Avatar)
        foreach (var smrNode in _nodes.Values
            .Where(static n => n.Type == ClassIDType.SkinnedMeshRenderer)
            .OrderBy(static n => n.Key))
        {
            string skeletonLabel = !string.IsNullOrWhiteSpace(smrNode.SceneOrPrefabGroup)
                ? smrNode.SceneOrPrefabGroup!
                : (!string.IsNullOrWhiteSpace(smrNode.Name) ? smrNode.Name : smrNode.Key.FormattedKey);

            if (_outgoingBySource.TryGetValue(smrNode.Key, out var smrEdges))
            {
                for (int i = 0; i < smrEdges.Count; i++)
                {
                    var edge = smrEdges[i];
                    if (edge.IsProven && edge.RelationLabel == "m_RootBone" && edge.Target.HasValue
                        && _nodes.TryGetValue(edge.Target.Value, out var rootBoneNode)
                        && !string.IsNullOrWhiteSpace(rootBoneNode.Name))
                    {
                        skeletonLabel = rootBoneNode.Name;
                        break;
                    }
                }

                smrNode.SkeletonGroup = skeletonLabel;
                for (int i = 0; i < smrEdges.Count; i++)
                {
                    var edge = smrEdges[i];
                    if (!edge.IsProven || !edge.Target.HasValue)
                    {
                        continue;
                    }

                    if (edge.RelationLabel == "m_RootBone"
                        || edge.RelationLabel.StartsWith("m_Bones[", StringComparison.Ordinal)
                        || edge.RelationLabel == "m_Mesh")
                    {
                        if (_nodes.TryGetValue(edge.Target.Value, out var targetNode))
                        {
                            targetNode.SkeletonGroup ??= skeletonLabel;
                            if (gameObjectByTransform.TryGetValue(targetNode.Key, out var boneGoKey)
                                && _nodes.TryGetValue(boneGoKey, out var boneGo))
                            {
                                boneGo.SkeletonGroup ??= skeletonLabel;
                            }
                        }
                    }
                }
            }
        }

        foreach (var animNode in _nodes.Values
            .Where(static n => n.Type == ClassIDType.Animator)
            .OrderBy(static n => n.Key))
        {
            string skeletonLabel = !string.IsNullOrWhiteSpace(animNode.SceneOrPrefabGroup)
                ? animNode.SceneOrPrefabGroup!
                : (!string.IsNullOrWhiteSpace(animNode.Name) ? animNode.Name : animNode.Key.FormattedKey);
            animNode.SkeletonGroup ??= skeletonLabel;

            if (_outgoingBySource.TryGetValue(animNode.Key, out var animEdges))
            {
                for (int i = 0; i < animEdges.Count; i++)
                {
                    var edge = animEdges[i];
                    if (edge.IsProven && edge.Target.HasValue && _nodes.TryGetValue(edge.Target.Value, out var dep))
                    {
                        dep.SkeletonGroup ??= animNode.SkeletonGroup;
                    }
                }
            }
        }
    }

    private bool TryGetSceneGroupName(AssetGraphNode node, out string sceneName)
    {
        if (!string.IsNullOrWhiteSpace(node.ContainerPath)
            && node.ContainerPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
        {
            sceneName = node.ContainerPath;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(node.SceneOrPrefabGroup)
            && node.SceneOrPrefabGroup.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
        {
            sceneName = node.SceneOrPrefabGroup!;
            return true;
        }

        if (_fileRecords.TryGetValue(node.Key.FileScopeKey, out var rec) && rec.IsSceneFile)
        {
            sceneName = rec.RelativeFilePath;
            return true;
        }

        sceneName = string.Empty;
        return false;
    }

    private static bool TryGetPrefabGroupName(AssetGraphNode node, out string prefabName)
    {
        if (!string.IsNullOrWhiteSpace(node.SceneOrPrefabGroup)
            && node.SceneOrPrefabGroup.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
        {
            prefabName = node.SceneOrPrefabGroup!;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(node.ContainerPath)
            && node.ContainerPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
        {
            prefabName = node.ContainerPath;
            return true;
        }

        prefabName = string.Empty;
        return false;
    }

    private string BuildPathExplanation(IReadOnlyList<AssetDependencyEdge> edges)
    {
        if (edges.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.Append(FormatNodeLabel(edges[0].Source));
        for (int i = 0; i < edges.Count; i++)
        {
            var e = edges[i];
            sb.Append(" --[")
                .Append(e.RelationLabel)
                .Append(" | ")
                .Append(e.EvidenceKind)
                .Append(':')
                .Append(e.ResolutionStatus);
            if (!string.IsNullOrWhiteSpace(e.ExternalFileName))
            {
                sb.Append(" via ").Append(e.ExternalFileName);
            }
            sb.Append("]--> ");
            sb.Append(e.Target.HasValue ? FormatNodeLabel(e.Target.Value) : "<unresolved>");
        }

        return sb.ToString();
    }

    private string FormatNodeLabel(ScopedAssetKey key)
    {
        if (_nodes.TryGetValue(key, out var node))
        {
            string name = string.IsNullOrWhiteSpace(node.Name) ? key.FormattedKey : node.Name;
            return $"{name} ({node.Type})";
        }

        return key.FormattedKey;
    }

    private static string ResolveObjectDisplayName(Object obj, Dictionary<long, Object> sameFileObjects)
    {
        switch (obj)
        {
            case GameObject go:
                return go.m_Name ?? string.Empty;

            case Shader shader:
                if (!string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name))
                {
                    return shader.m_ParsedForm.m_Name;
                }
                return shader.m_Name ?? string.Empty;

            case MonoBehaviour mb:
                if (!string.IsNullOrWhiteSpace(mb.m_Name))
                {
                    return mb.m_Name;
                }
                if (mb.m_Script is { IsNull: false, m_FileID: 0 }
                    && sameFileObjects.TryGetValue(mb.m_Script.m_PathID, out var scriptObj)
                    && scriptObj is MonoScript ms
                    && !string.IsNullOrWhiteSpace(ms.m_ClassName))
                {
                    return ms.m_ClassName;
                }
                if (mb.m_GameObject is { IsNull: false, m_FileID: 0 }
                    && sameFileObjects.TryGetValue(mb.m_GameObject.m_PathID, out var mbGoObj)
                    && mbGoObj is GameObject mbGo
                    && !string.IsNullOrWhiteSpace(mbGo.m_Name))
                {
                    return mbGo.m_Name;
                }
                return ClassIDType.MonoBehaviour.ToString();

            case NamedObject named:
                return !string.IsNullOrWhiteSpace(named.m_Name)
                    ? named.m_Name
                    : obj.type.ToString();

            case Component comp:
                if (comp.m_GameObject is { IsNull: false, m_FileID: 0 }
                    && sameFileObjects.TryGetValue(comp.m_GameObject.m_PathID, out var goObj)
                    && goObj is GameObject ownerGo
                    && !string.IsNullOrWhiteSpace(ownerGo.m_Name))
                {
                    return ownerGo.m_Name;
                }
                return obj.type.ToString();

            default:
                return obj.type.ToString();
        }
    }

    private static DependencyGraphBuildOptions CloneOptions(DependencyGraphBuildOptions? options)
    {
        if (options == null)
        {
            return new DependencyGraphBuildOptions();
        }

        return new DependencyGraphBuildOptions
        {
            BaseDirectory = string.IsNullOrWhiteSpace(options.BaseDirectory)
                ? null
                : Path.GetFullPath(options.BaseDirectory),
            IncludeTypeTreeReferences = options.IncludeTypeTreeReferences,
            IncludeHeuristicMatches = options.IncludeHeuristicMatches,
            IncludeHierarchyParentBackLinks = options.IncludeHierarchyParentBackLinks,
            IncludeComponentOwnerBackLinks = options.IncludeComponentOwnerBackLinks,
            AddressablesLinks = options.AddressablesLinks?.ToArray()
        };
    }

    private static string NormalizeRelativeOrCanonicalPath(string? rawPath, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        string trimmed = rawPath.Trim();
        if (!string.IsNullOrWhiteSpace(baseDirectory) && Path.IsPathFullyQualified(trimmed))
        {
            try
            {
                string fullBase = Path.GetFullPath(baseDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                string fullPath = Path.GetFullPath(trimmed);
                if (fullPath.StartsWith(fullBase, ScopedAssetKey.ScopeComparison))
                {
                    return Path.GetRelativePath(baseDirectory, fullPath).Replace('\\', '/');
                }
            }
            catch
            {
            }
        }

        return trimmed.Replace('\\', '/');
    }

    private static string NormalizePathForComparison(string path)
    {
        try
        {
            return Path.GetFullPath(path).Replace('\\', '/');
        }
        catch
        {
            return path.Replace('\\', '/');
        }
    }

    private static string ExtractFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string normalized = path.Trim().Replace('\\', '/').TrimEnd('/');
        int slash = normalized.LastIndexOf('/');
        return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
    }

    private static void AddToMultiMap(Dictionary<long, HashSet<long>> map, long key, long value)
    {
        if (!map.TryGetValue(key, out var set))
        {
            set = new HashSet<long>();
            map[key] = set;
        }

        set.Add(value);
    }

    private static int CompareEdges(AssetDependencyEdge left, AssetDependencyEdge right)
    {
        int cmp = left.Source.CompareTo(right.Source);
        if (cmp != 0) return cmp;
        cmp = string.Compare(left.RelationLabel, right.RelationLabel, StringComparison.Ordinal);
        if (cmp != 0) return cmp;
        cmp = left.EvidenceKind.CompareTo(right.EvidenceKind);
        if (cmp != 0) return cmp;
        cmp = left.ResolutionStatus.CompareTo(right.ResolutionStatus);
        if (cmp != 0) return cmp;
        if (left.Target.HasValue && right.Target.HasValue)
        {
            cmp = left.Target.Value.CompareTo(right.Target.Value);
            if (cmp != 0) return cmp;
        }
        else if (left.Target.HasValue != right.Target.HasValue)
        {
            return left.Target.HasValue ? -1 : 1;
        }

        return string.Compare(left.ExternalFileName, right.ExternalFileName, StringComparison.OrdinalIgnoreCase);
    }

    private enum ExpectedTargetKind
    {
        AnyObject = 0,
        GameObject = 1,
        Component = 2,
        Transform = 3,
        Mesh = 4,
        Material = 5,
        Shader = 6,
        Texture = 7,
        Texture2D = 8,
        Sprite = 9,
        SpriteAtlas = 10,
        Avatar = 11,
        RuntimeAnimatorController = 12,
        AnimationClip = 13,
        MonoScript = 14,
        MonoBehaviour = 15,
        TerrainData = 16,
        TerrainLayer = 17,
        Renderer = 18,
        VideoClip = 19,
        AudioClip = 20,
        Light = 21,
        LightProbes = 22,
        ExactClassId = 23
    }

    private sealed class TypeTreeSchemaNode
    {
        public string? PPtrTargetTypeName { get; set; }
        public Dictionary<string, TypeTreeSchemaNode> Children { get; } = new(StringComparer.Ordinal);
        public TypeTreeSchemaNode? ArrayElementSchema { get; set; }
        public TypeTreeSchemaNode? MapKeySchema { get; set; }
        public TypeTreeSchemaNode? MapValueSchema { get; set; }
    }

    private sealed class RawDependencyReference
    {
        public ScopedAssetKey SourceKey { get; init; }
        public int FileId { get; init; }
        public long TargetPathId { get; init; }
        public string RelationLabel { get; init; } = string.Empty;
        public ExpectedTargetKind ExpectedKind { get; init; }
        public ClassIDType? ExactExpectedType { get; init; }
        public DependencyEvidenceKind LocalEvidenceKind { get; init; }
        public bool IsStructuralBackLink { get; init; }
        public bool IsHierarchyFather { get; init; }
        public string ExternalFileName { get; init; } = string.Empty;
        public string ExternalPathName { get; init; } = string.Empty;
        public string? ExternalStandalonePath { get; init; }
        public bool ExternalOutOfRange { get; init; }
    }

    private sealed class ResolvedEdgeEntry
    {
        public AssetDependencyEdge Edge { get; init; } = null!;
        public bool IsStructuralBackLink { get; init; }
        public RawDependencyReference? RawRef { get; init; }
    }

    private sealed class FileGraphRecord
    {
        public string FileScopeKey { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;
        public string RelativeFilePath { get; init; } = string.Empty;
        public string OriginalPath { get; init; } = string.Empty;
        public string FullName { get; init; } = string.Empty;
        public bool IsSceneFile { get; set; }
        public List<AssetGraphNode> Nodes { get; } = new();
        public Dictionary<long, AssetGraphNode> NodesByPathId { get; } = new();
        public List<RawDependencyReference> RawIntraFileReferences { get; } = new();
        public List<RawDependencyReference> RawCrossFileReferences { get; } = new();
        public List<RawDependencyReference> TransformFatherRefs { get; } = new();
        public List<ResolvedEdgeEntry> ResolvedIntraFileEdges { get; } = new();
        public List<ResolvedEdgeEntry> ResolvedCrossFileEdges { get; } = new();
        public HashSet<string> ReferencedExternalFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<ScopedAssetKey, string> ShaderFallbackNames { get; } = new();
    }

    private sealed class GraphFileExportDto
    {
        public string FileScopeKey { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;
        public string RelativeFilePath { get; init; } = string.Empty;
        public int NodeCount { get; init; }
    }

    private sealed class DependencyGraphExportDto
    {
        public int SchemaVersion { get; init; }
        public int FileCount { get; init; }
        public int NodeCount { get; init; }
        public int EdgeCount { get; init; }
        public int ProvenEdgeCount { get; init; }
        public int BrokenEdgeCount { get; init; }
        public int HeuristicEdgeCount { get; init; }
        public int RebuildCount { get; init; }
        public int IncrementalUpdateCount { get; init; }
        public int LastUpdatedFilesCount { get; init; }
        public List<GraphFileExportDto> Files { get; init; } = new();
        public List<AssetGraphNode> Nodes { get; init; } = new();
        public List<AssetDependencyEdge> Edges { get; init; } = new();
    }
}
