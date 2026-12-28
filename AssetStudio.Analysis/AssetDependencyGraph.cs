#nullable enable

using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.Indexing.Graph;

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
    private string? _reason;
    internal AssetDependencyGraph.EdgeReasonSnapshot? _reasonSnapshot;
    internal int _reasonEdgeId;

    public ScopedAssetKey Source { get; init; }
    public ScopedAssetKey? Target { get; init; }
    public IReadOnlyList<ScopedAssetKey> CandidateTargets { get; init; } = Array.Empty<ScopedAssetKey>();
    public DependencyEvidenceKind EvidenceKind { get; init; }
    public DependencyResolutionStatus ResolutionStatus { get; init; }
    public string RelationLabel { get; init; } = string.Empty;
    public string ExternalFileName { get; init; } = string.Empty;
    public string Reason
    {
        get
        {
            string? reason = Volatile.Read(ref _reason);
            if (reason != null)
            {
                return reason;
            }

            AssetDependencyGraph.EdgeReasonSnapshot? snapshot = Volatile.Read(ref _reasonSnapshot);
            if (snapshot == null)
            {
                return Volatile.Read(ref _reason) ?? string.Empty;
            }

            reason = snapshot.FormatEdgeReason(_reasonEdgeId, this);
            Volatile.Write(ref _reason, reason);
            Volatile.Write(ref _reasonSnapshot, null);
            return reason;
        }
        init
        {
            Volatile.Write(ref _reason, value ?? string.Empty);
            Volatile.Write(ref _reasonSnapshot, null);
        }
    }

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

    private const int PartitionAddressables = 0;
    private const int PartitionHeuristic = 1;
    private const int PartitionFileBase = 2;

    private const int MaxPathSearchExpansions = 100_000;

    private const byte RawFlagStructuralBackLink = 1 << 0;
    private const byte RawFlagHierarchyFather = 1 << 1;
    private const byte RawFlagExternalOutOfRange = 1 << 2;

    private const string LabelComponentsTemplate = "m_Components[{0}]";
    private const string LabelMaterialsTemplate = "m_Materials[{0}]";
    private const string LabelChildrenTemplate = "m_Children[{0}]";
    private const string LabelBonesTemplate = "m_Bones[{0}]";
    private const string LabelTexEnvsTemplate = "m_TexEnvs[{0}]";
    private const string LabelDependenciesTemplate = "m_Dependencies[{0}]";
    private const string LabelNonModifiableTexturesTemplate = "m_NonModifiableTextures[{0}]";
    private const string LabelSecondaryTexturesTemplate = "m_RD.secondaryTextures[{0}]";
    private const string LabelScriptableObjectsTemplate = "m_ScriptableObjects[{0}]";
    private const string LabelPackedSpritesTemplate = "m_PackedSprites[{0}]";
    private const string LabelRenderDataMapTextureTemplate = "m_RenderDataMap[{0}].texture";
    private const string LabelRenderDataMapAlphaTextureTemplate = "m_RenderDataMap[{0}].alphaTexture";
    private const string LabelAnimationClipsTemplate = "m_AnimationClips[{0}]";
    private const string LabelStateMachineBehavioursTemplate = "m_StateMachineBehaviours[{0}]";
    private const string LabelClipsOriginalTemplate = "m_Clips[{0}].m_OriginalClip";
    private const string LabelClipsOverrideTemplate = "m_Clips[{0}].m_OverrideClip";
    private const string LabelAnimationsTemplate = "m_Animations[{0}]";
    private const string LabelPPtrCurveMappingTemplate = "pptrCurveMapping[{0}]";
    private const string LabelGenericBindingsScriptTemplate = "genericBindings[{0}].script";
    private const string LabelPPtrCurvesScriptTemplate = "m_PPtrCurves[{0}].script";
    private const string LabelTerrainLayersTemplate = "m_TerrainLayers[{0}]";
    private const string LabelAlphaTexturesTemplate = "m_AlphaTextures[{0}]";
    private const string LabelSplatsTextureTemplate = "m_Splats[{0}].texture";
    private const string LabelSplatsNormalMapTemplate = "m_Splats[{0}].normalMap";
    private const string LabelLightmapsLightmapTemplate = "m_Lightmaps[{0}].m_Lightmap";
    private const string LabelLightmapsDirLightmapTemplate = "m_Lightmaps[{0}].m_DirLightmap";
    private const string LabelLightmapsShadowMaskTemplate = "m_Lightmaps[{0}].m_ShadowMask";

    private const string LabelFather = "m_Father";
    private const string LabelGameObject = "m_GameObject";
    private const string LabelRootBone = "m_RootBone";
    private const string LabelMesh = "m_Mesh";
    private const string LabelFallbackName = "m_FallbackName";
    private const string LabelHeuristicTextureNameMatch = "HeuristicTextureNameMatch";

    private static readonly CompactEdgeFilter DirectDependencyFilterStrict = new(
        includeProven: true,
        includeHeuristic: false,
        includeAmbiguous: true,
        includeMissing: true,
        includeIncompatible: true,
        includeCircular: true);

    private static readonly CompactEdgeFilter TraversalFilterHeuristic = new(
        includeProven: true,
        includeHeuristic: true,
        includeAmbiguous: false,
        includeMissing: false,
        includeIncompatible: false,
        includeCircular: true);

    private static readonly CompactEdgeFilter SccFilterHeuristic = new(
        includeProven: true,
        includeHeuristic: true,
        includeAmbiguous: false,
        includeMissing: false,
        includeIncompatible: false,
        includeCircular: true);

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
    private readonly CompactStringTable _scopeTable;
    private readonly CompactStringTable _labelTable;
    private readonly CompactStringTable _externalTable;
    private readonly CompactStringTable _containerTable;
    private readonly CompactStringTable _groupNameTable;
    private readonly Dictionary<string, int> _fileParseCounts;
    private readonly Dictionary<string, FileGraphRecord> _fileRecords;
    private readonly Dictionary<int, FileGraphRecord> _fileRecordsByScopeId;
    private readonly Dictionary<string, List<int>> _fileIdsByCanonicalOriginalPath;
    private readonly Dictionary<string, List<int>> _fileIdsByPathSuffix;
    private readonly Dictionary<string, List<int>> _fileIdsByBasename;

    private readonly int _labelIdChildren;
    private readonly int _labelIdFather;
    private readonly int _labelIdGameObject;
    private readonly int _labelIdComponents;
    private readonly int _labelIdRootBone;
    private readonly int _labelIdBones;
    private readonly int _labelIdMesh;
    private readonly int _labelIdFallbackName;
    private readonly int _labelIdHeuristicTextureNameMatch;

    private CompactNodeIdTable _nodeTable;
    private string[] _nodeNames;
    private int[] _nodeContainerIds;
    private int[] _nodeTypes;
    private long[] _nodeByteSizes;
    private int[] _nodeSceneOrPrefabGroupIds;
    private int[] _nodeMaterialGroupIds;
    private int[] _nodeSkeletonGroupIds;
    private bool _nodesSortedByKey;

    private CompactDirectedGraph _compactGraph;
    private EdgeAuxRecord[] _auxRecords;
    private AmbiguousEdgeMeta[] _ambigMeta;
    private EdgeReasonSnapshot _edgeReasonSnapshot;

    private Dictionary<string, int[]>? _nameIndex;
    private CompactSccResult? _cachedStrictScc;
    private CompactSccResult? _cachedHeuristicScc;
    private MaterializedNodeCollectionView? _nodesView;
    private MaterializedEdgeListView? _edgesView;

    private AssetDependencyGraph(DependencyGraphBuildOptions options)
    {
        _options = options;
        _scopeTable = new CompactStringTable(ScopedAssetKey.ScopeComparer);
        _labelTable = new CompactStringTable(StringComparer.Ordinal);
        _externalTable = new CompactStringTable(StringComparer.OrdinalIgnoreCase);
        _containerTable = new CompactStringTable(StringComparer.Ordinal);
        _groupNameTable = new CompactStringTable(StringComparer.Ordinal);
        _fileParseCounts = new Dictionary<string, int>(ScopedAssetKey.ScopeComparer);
        _fileRecords = new Dictionary<string, FileGraphRecord>(ScopedAssetKey.ScopeComparer);
        _fileRecordsByScopeId = new Dictionary<int, FileGraphRecord>();
        _fileIdsByCanonicalOriginalPath = new Dictionary<string, List<int>>(ScopedAssetKey.ScopeComparer);
        _fileIdsByPathSuffix = new Dictionary<string, List<int>>(ScopedAssetKey.ScopeComparer);
        _fileIdsByBasename = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

        _labelIdChildren = _labelTable.GetOrAdd(LabelChildrenTemplate);
        _labelIdFather = _labelTable.GetOrAdd(LabelFather);
        _labelIdGameObject = _labelTable.GetOrAdd(LabelGameObject);
        _labelIdComponents = _labelTable.GetOrAdd(LabelComponentsTemplate);
        _labelIdRootBone = _labelTable.GetOrAdd(LabelRootBone);
        _labelIdBones = _labelTable.GetOrAdd(LabelBonesTemplate);
        _labelIdMesh = _labelTable.GetOrAdd(LabelMesh);
        _labelIdFallbackName = _labelTable.GetOrAdd(LabelFallbackName);
        _labelIdHeuristicTextureNameMatch = _labelTable.GetOrAdd(LabelHeuristicTextureNameMatch);

        _nodeTable = new CompactNodeIdTable();
        _nodeNames = Array.Empty<string>();
        _nodeContainerIds = Array.Empty<int>();
        _nodeTypes = Array.Empty<int>();
        _nodeByteSizes = Array.Empty<long>();
        _nodeSceneOrPrefabGroupIds = Array.Empty<int>();
        _nodeMaterialGroupIds = Array.Empty<int>();
        _nodeSkeletonGroupIds = Array.Empty<int>();
        _nodesSortedByKey = true;

        _compactGraph = CompactDirectedGraph.Empty;
        _auxRecords = Array.Empty<EdgeAuxRecord>();
        _ambigMeta = Array.Empty<AmbiguousEdgeMeta>();
        _edgeReasonSnapshot = EdgeReasonSnapshot.Empty;
    }

    public int SchemaVersion => CurrentSchemaVersion;
    public int FileCount => _fileRecords.Count;
    public int NodeCount => _nodeTable.Count;
    public int EdgeCount => _compactGraph.EdgeCount;
    public int RebuildCount { get; private set; }
    public int IncrementalUpdateCount { get; private set; }
    public int LastUpdatedFilesCount { get; private set; }
    public int LastReresolvedFilesCount { get; private set; }
    public int TotalFileParseCount { get; private set; }

    public IReadOnlyCollection<string> LoadedFileScopeKeys => _fileRecords.Keys;
    public IReadOnlyCollection<AssetGraphNode> Nodes => _nodesView ??= new MaterializedNodeCollectionView(this);
    public IReadOnlyList<AssetDependencyEdge> Edges => _edgesView ??= new MaterializedEdgeListView(this);

    internal CompactDirectedGraph CompactGraph => _compactGraph;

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
        var schemaCache = new Dictionary<SerializedType, TypeTreeSchemaNode>(ReferenceEqualityComparer.Instance);

        var stagedFiles = new List<StagedFileExtraction>(files.Count);
        var stagedByScope = new Dictionary<string, int>(ScopedAssetKey.ScopeComparer);
        int parsedCount = 0;

        for (int i = 0; i < files.Count; i++)
        {
            var file = files[i];
            if (file == null)
            {
                continue;
            }

            var staged = graph.ExtractFileRecord(file, schemaCache);
            parsedCount++;

            if (stagedByScope.TryGetValue(staged.Record.FileScopeKey, out int existingIndex))
            {
                stagedFiles[existingIndex] = staged;
            }
            else
            {
                stagedByScope[staged.Record.FileScopeKey] = stagedFiles.Count;
                stagedFiles.Add(staged);
            }
        }

        stagedFiles.Sort(static (a, b) => ScopedAssetKey.ScopeComparer.Compare(a.Record.FileScopeKey, b.Record.FileScopeKey));

        int totalNodes = 0;
        for (int i = 0; i < stagedFiles.Count; i++)
        {
            totalNodes += stagedFiles[i].Nodes.Count;
        }

        var nodeTable = new CompactNodeIdTable(totalNodes);
        var nodeNames = totalNodes == 0 ? Array.Empty<string>() : new string[totalNodes];
        var nodeContainerIds = totalNodes == 0 ? Array.Empty<int>() : new int[totalNodes];
        var nodeTypes = totalNodes == 0 ? Array.Empty<int>() : new int[totalNodes];
        var nodeByteSizes = totalNodes == 0 ? Array.Empty<long>() : new long[totalNodes];

        int cursor = 0;
        for (int f = 0; f < stagedFiles.Count; f++)
        {
            var staged = stagedFiles[f];
            var record = staged.Record;
            int fileNodeStart = cursor;
            var localNodes = staged.Nodes;
            int localCount = localNodes.Count;
            var sortedOrder = localCount == 0 ? Array.Empty<int>() : new int[localCount];
            for (int n = 0; n < localCount; n++)
            {
                sortedOrder[n] = n;
            }
            if (localCount > 1)
            {
                Array.Sort(sortedOrder, (a, b) => localNodes[a].PathId.CompareTo(localNodes[b].PathId));
            }

            var localIndexToNodeId = localCount == 0 ? Array.Empty<int>() : new int[localCount];

            for (int n = 0; n < localCount; n++)
            {
                int origIdx = sortedOrder[n];
                var info = localNodes[origIdx];
                int nodeId = nodeTable.GetOrAdd(record.ScopeId, info.PathId);
                localIndexToNodeId[origIdx] = nodeId;
                nodeNames[nodeId] = info.Name;
                nodeContainerIds[nodeId] = info.ContainerId;
                nodeTypes[nodeId] = info.ClassType;
                nodeByteSizes[nodeId] = info.ByteSize;
                cursor++;
            }

            record.NodeStart = fileNodeStart;
            record.NodeCount = localCount;
            graph.RegisterFileRecord(record);

            if (staged.ShaderFallbacks != null && staged.ShaderFallbacks.Count > 0)
            {
                var fallbacks = new (int NodeId, int FallbackNameId)[staged.ShaderFallbacks.Count];
                for (int k = 0; k < staged.ShaderFallbacks.Count; k++)
                {
                    var fb = staged.ShaderFallbacks[k];
                    fallbacks[k] = (localIndexToNodeId[fb.LocalNodeIndex], fb.FallbackNameId);
                }
                record.ShaderFallbackNames = fallbacks;
            }

            if (staged.TransformFatherRefs != null && staged.TransformFatherRefs.Count > 0)
            {
                var fathers = new CompactTransformFatherRef[staged.TransformFatherRefs.Count];
                for (int k = 0; k < staged.TransformFatherRefs.Count; k++)
                {
                    var fr = staged.TransformFatherRefs[k];
                    fathers[k] = new CompactTransformFatherRef(
                        localIndexToNodeId[fr.SourceLocalIndex],
                        fr.FileId,
                        fr.TargetPathId,
                        fr.ExternalFileNameId,
                        fr.ExternalPathNameId,
                        fr.ExternalStandalonePathId);
                }
                record.TransformFatherRefs = fathers;
            }

            if (staged.RawCrossFileRefs.Count > 0)
            {
                var crossRefs = new CompactRawCrossFileRef[staged.RawCrossFileRefs.Count];
                for (int k = 0; k < staged.RawCrossFileRefs.Count; k++)
                {
                    var cr = staged.RawCrossFileRefs[k];
                    crossRefs[k] = new CompactRawCrossFileRef(
                        cr.TargetPathId,
                        localIndexToNodeId[cr.SourceLocalIndex],
                        cr.FileId,
                        cr.LabelId,
                        cr.LabelSlotIndex,
                        cr.ExternalFileNameId,
                        cr.ExternalPathNameId,
                        cr.ExternalStandalonePathId,
                        cr.ExactExpectedType,
                        cr.ExpectedKind,
                        cr.Flags);
                }
                record.RawCrossFileRefs = crossRefs;
            }

            staged.LocalIndexToNodeId = localIndexToNodeId;
        }

        graph._nodeTable = nodeTable;
        graph._nodeNames = nodeNames;
        graph._nodeContainerIds = nodeContainerIds;
        graph._nodeTypes = nodeTypes;
        graph._nodeByteSizes = nodeByteSizes;
        graph._nodeSceneOrPrefabGroupIds = totalNodes == 0 ? Array.Empty<int>() : CreateFilledArray(totalNodes, -1);
        graph._nodeMaterialGroupIds = totalNodes == 0 ? Array.Empty<int>() : CreateFilledArray(totalNodes, -1);
        graph._nodeSkeletonGroupIds = totalNodes == 0 ? Array.Empty<int>() : CreateFilledArray(totalNodes, -1);
        graph._nodesSortedByKey = true;

        var edgeStage = new EdgeStagingBuffer();
        var matchScratch = new List<int>(4);

        for (int f = 0; f < stagedFiles.Count; f++)
        {
            var staged = stagedFiles[f];
            var record = staged.Record;
            var localMap = staged.LocalIndexToNodeId!;
            int intraPartition = PartitionFileBase + (record.ScopeId << 1);
            graph.ResolveIntraFileEdgesInto(record, staged.RawIntraFileRefs, localMap, intraPartition, edgeStage);
        }

        for (int f = 0; f < stagedFiles.Count; f++)
        {
            var record = stagedFiles[f].Record;
            if (record.RawCrossFileRefs.Length > 0)
            {
                int crossPartition = PartitionFileBase + (record.ScopeId << 1) + 1;
                graph.ResolveCrossFileEdgesInto(record, crossPartition, edgeStage, matchScratch);
            }
        }

        graph.RebuildCount = 1;
        graph.IncrementalUpdateCount = 0;
        graph.LastUpdatedFilesCount = parsedCount;
        graph.LastReresolvedFilesCount = graph._fileRecords.Count;

        graph.FinalizeFromStagedEdges(edgeStage, matchScratch);
        return graph;
    }

    public static AssetDependencyGraph? BuildForLocalizedTarget(
        SerializedFile file,
        long pathId,
        DependencyGraphBuildOptions? options = null,
        IReadOnlyList<SerializedFile>? candidateFiles = null)
    {
        ArgumentNullException.ThrowIfNull(file);

        Object? targetObj = null;
        if (file.TryGetObject(pathId, out var existingObj) && existingObj != null)
        {
            targetObj = existingObj;
        }
        else if (file.ObjectInfoDic != null && file.ObjectInfoDic.TryGetValue(pathId, out var info))
        {
            try
            {
                using var localReader = file.reader.Clone();
                targetObj = AssetsManager.CreateObjectFromReader(new ObjectReader(localReader, file, info));
                targetObj?.DetachTemporaryReader();
            }
            catch
            {
                targetObj = null;
            }
        }

        if (targetObj == null)
        {
            return null;
        }

        var clonedOptions = CloneOptions(options);
        clonedOptions.IncludeHeuristicMatches = false;
        clonedOptions.AddressablesLinks = null;

        var graph = new AssetDependencyGraph(clonedOptions);
        var schemaCache = new Dictionary<SerializedType, TypeTreeSchemaNode>(ReferenceEqualityComparer.Instance);
        IReadOnlyList<SerializedFile> candidates = candidateFiles
            ?? (IReadOnlyList<SerializedFile>?)file.assetsManager?.assetsFileList
            ?? new[] { file };

        string sourceScopeKey = ComputeFileScopeKey(file, clonedOptions.BaseDirectory);
        var sourceRecord = graph.CreateMinimalFileRecord(file, sourceScopeKey);
        graph.RegisterFileRecord(sourceRecord);

        var fileMetaByScope = new Dictionary<string, SerializedFile>(ScopedAssetKey.ScopeComparer)
        {
            [sourceScopeKey] = file
        };
        for (int i = 0; i < candidates.Count; i++)
        {
            var cand = candidates[i];
            if (cand == null)
            {
                continue;
            }

            string candScope = ComputeFileScopeKey(cand, clonedOptions.BaseDirectory);
            if (!fileMetaByScope.ContainsKey(candScope))
            {
                fileMetaByScope[candScope] = cand;
                var candRecord = graph.CreateMinimalFileRecord(cand, candScope);
                graph.RegisterFileRecord(candRecord);
            }
        }

        var ownedComponentToGameObject = new Dictionary<long, HashSet<long>>();
        var childTransformToParent = new Dictionary<long, HashSet<long>>();
        var packedSpriteToAtlas = new Dictionary<long, HashSet<long>>();
        if (targetObj is Component comp && comp.m_GameObject is { IsNull: false, m_FileID: 0 } goPtr
            && file.TryGetObject(goPtr.m_PathID, out var ownerObj) && ownerObj is GameObject ownerGo && ownerGo.m_Components != null)
        {
            for (int i = 0; i < ownerGo.m_Components.Length; i++)
            {
                var c = ownerGo.m_Components[i];
                if (c is { IsNull: false, m_FileID: 0 })
                {
                    AddToMultiMap(ownedComponentToGameObject, c.m_PathID, ownerGo.m_PathID);
                }
            }
        }
        else if (targetObj is Transform tr && tr.m_Father is { IsNull: false, m_FileID: 0 } fatherPtr
            && file.TryGetObject(fatherPtr.m_PathID, out var fatherObj) && fatherObj is Transform fatherTr && fatherTr.m_Children != null)
        {
            for (int i = 0; i < fatherTr.m_Children.Length; i++)
            {
                var c = fatherTr.m_Children[i];
                if (c is { IsNull: false, m_FileID: 0 })
                {
                    AddToMultiMap(childTransformToParent, c.m_PathID, fatherTr.m_PathID);
                }
            }
        }
        else if (targetObj is Sprite sp && sp.m_SpriteAtlas is { IsNull: false, m_FileID: 0 } atlasPtr
            && file.TryGetObject(atlasPtr.m_PathID, out var atlasObj) && atlasObj is SpriteAtlas atlas && atlas.m_PackedSprites != null)
        {
            for (int i = 0; i < atlas.m_PackedSprites.Length; i++)
            {
                var s = atlas.m_PackedSprites[i];
                if (s is { IsNull: false, m_FileID: 0 })
                {
                    AddToMultiMap(packedSpriteToAtlas, s.m_PathID, atlas.m_PathID);
                }
            }
        }

        var localRefCollector = new StagedFileExtraction(sourceRecord);
        localRefCollector.Nodes.Add(new StagedNodeInfo(
            targetObj.m_PathID,
            ResolveSingleObjectDisplayName(targetObj, file),
            -1,
            (int)targetObj.type,
            targetObj.byteSize));
        graph.ExtractObjectReferences(
            file,
            localRefCollector,
            targetObj,
            sourceLocalIndex: 0,
            ownedComponentToGameObject,
            childTransformToParent,
            packedSpriteToAtlas,
            schemaCache);

        var discoveredNodes = new List<(int ScopeId, long PathId, string Name, int ClassType, long ByteSize)>
        {
            (sourceRecord.ScopeId, targetObj.m_PathID, localRefCollector.Nodes[0].Name, localRefCollector.Nodes[0].ClassType, localRefCollector.Nodes[0].ByteSize)
        };
        var discoveredSet = new HashSet<(int ScopeId, long PathId)> { (sourceRecord.ScopeId, targetObj.m_PathID) };
        var matchScratch = new List<int>(4);

        for (int i = 0; i < localRefCollector.RawIntraFileRefs.Count; i++)
        {
            long depPathId = localRefCollector.RawIntraFileRefs[i].TargetPathId;
            if (discoveredSet.Contains((sourceRecord.ScopeId, depPathId)))
            {
                continue;
            }

            if (TryReadObjectSummary(file, depPathId, out var depName, out var depType, out var depSize))
            {
                discoveredSet.Add((sourceRecord.ScopeId, depPathId));
                discoveredNodes.Add((sourceRecord.ScopeId, depPathId, depName, (int)depType, depSize));
            }
        }

        for (int i = 0; i < localRefCollector.RawCrossFileRefs.Count; i++)
        {
            var raw = localRefCollector.RawCrossFileRefs[i];
            if ((raw.Flags & RawFlagExternalOutOfRange) != 0)
            {
                continue;
            }

            string extFile = raw.ExternalFileNameId >= 0 ? graph._externalTable.GetString(raw.ExternalFileNameId) : string.Empty;
            string extPath = raw.ExternalPathNameId >= 0 ? graph._externalTable.GetString(raw.ExternalPathNameId) : string.Empty;
            string? extStandalone = raw.ExternalStandalonePathId >= 0 ? graph._externalTable.GetString(raw.ExternalStandalonePathId) : null;
            graph.FindMatchingExternalFileIds(sourceRecord.ScopeId, extFile, extPath, extStandalone, matchScratch);
            for (int m = 0; m < matchScratch.Count; m++)
            {
                var targetRec = graph._fileRecordsByScopeId[matchScratch[m]];
                if (discoveredSet.Contains((targetRec.ScopeId, raw.TargetPathId)))
                {
                    continue;
                }

                if (fileMetaByScope.TryGetValue(targetRec.FileScopeKey, out var targetSf)
                    && TryReadObjectSummary(targetSf, raw.TargetPathId, out var depName, out var depType, out var depSize))
                {
                    discoveredSet.Add((targetRec.ScopeId, raw.TargetPathId));
                    discoveredNodes.Add((targetRec.ScopeId, raw.TargetPathId, depName, (int)depType, depSize));
                }
            }
        }

        discoveredNodes.Sort((a, b) =>
        {
            int cmp = ScopedAssetKey.ScopeComparer.Compare(
                graph._scopeTable.GetString(a.ScopeId),
                graph._scopeTable.GetString(b.ScopeId));
            return cmp != 0 ? cmp : a.PathId.CompareTo(b.PathId);
        });

        var nodeTable = new CompactNodeIdTable(discoveredNodes.Count);
        var nodeNames = new string[discoveredNodes.Count];
        var nodeContainerIds = CreateFilledArray(discoveredNodes.Count, -1);
        var nodeTypes = new int[discoveredNodes.Count];
        var nodeByteSizes = new long[discoveredNodes.Count];
        int targetNodeId = -1;

        int prevScopeId = -1;
        for (int i = 0; i < discoveredNodes.Count; i++)
        {
            var dn = discoveredNodes[i];
            int nodeId = nodeTable.GetOrAdd(dn.ScopeId, dn.PathId);
            nodeNames[nodeId] = dn.Name;
            nodeTypes[nodeId] = dn.ClassType;
            nodeByteSizes[nodeId] = dn.ByteSize;
            if (dn.ScopeId != prevScopeId)
            {
                var rec = graph._fileRecordsByScopeId[dn.ScopeId];
                rec.NodeStart = nodeId;
                rec.NodeCount = 1;
                prevScopeId = dn.ScopeId;
            }
            else
            {
                graph._fileRecordsByScopeId[dn.ScopeId].NodeCount++;
            }
            if (dn.ScopeId == sourceRecord.ScopeId && dn.PathId == targetObj.m_PathID)
            {
                targetNodeId = nodeId;
            }
        }

        graph._nodeTable = nodeTable;
        graph._nodeNames = nodeNames;
        graph._nodeContainerIds = nodeContainerIds;
        graph._nodeTypes = nodeTypes;
        graph._nodeByteSizes = nodeByteSizes;
        graph._nodeSceneOrPrefabGroupIds = CreateFilledArray(discoveredNodes.Count, -1);
        graph._nodeMaterialGroupIds = CreateFilledArray(discoveredNodes.Count, -1);
        graph._nodeSkeletonGroupIds = CreateFilledArray(discoveredNodes.Count, -1);
        graph._nodesSortedByKey = true;

        var localMap = new[] { targetNodeId };
        var edgeStage = new EdgeStagingBuffer();
        graph.ResolveIntraFileEdgesInto(sourceRecord, localRefCollector.RawIntraFileRefs, localMap, PartitionFileBase + (sourceRecord.ScopeId << 1), edgeStage);

        var crossRefs = new CompactRawCrossFileRef[localRefCollector.RawCrossFileRefs.Count];
        for (int i = 0; i < localRefCollector.RawCrossFileRefs.Count; i++)
        {
            var cr = localRefCollector.RawCrossFileRefs[i];
            crossRefs[i] = new CompactRawCrossFileRef(
                cr.TargetPathId,
                targetNodeId,
                cr.FileId,
                cr.LabelId,
                cr.LabelSlotIndex,
                cr.ExternalFileNameId,
                cr.ExternalPathNameId,
                cr.ExternalStandalonePathId,
                cr.ExactExpectedType,
                cr.ExpectedKind,
                cr.Flags);
        }
        sourceRecord.RawCrossFileRefs = crossRefs;
        if (crossRefs.Length > 0)
        {
            graph.ResolveCrossFileEdgesInto(sourceRecord, PartitionFileBase + (sourceRecord.ScopeId << 1) + 1, edgeStage, matchScratch);
        }

        graph.TotalFileParseCount = 1;
        graph._fileParseCounts[sourceScopeKey] = 1;
        graph.RebuildCount = 1;
        graph.LastUpdatedFilesCount = 1;
        graph.LastReresolvedFilesCount = 1;
        graph.FinalizeFromStagedEdges(edgeStage, matchScratch);
        return graph;
    }

    public static bool TryExtractDirectDependencies(
        SerializedFile file,
        long pathId,
        out IReadOnlyList<AssetDependencyEdge> edges,
        DependencyGraphBuildOptions? options = null,
        IReadOnlyList<SerializedFile>? candidateFiles = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        var localized = BuildForLocalizedTarget(file, pathId, options, candidateFiles);
        if (localized == null)
        {
            edges = Array.Empty<AssetDependencyEdge>();
            return false;
        }

        var key = new ScopedAssetKey(localized.GetFileScopeKey(file), pathId);
        edges = localized.GetDirectDependencies(key, includeHeuristic: false);
        return true;
    }

    public void ApplyDelta(
        IReadOnlyList<SerializedFile>? addedOrUpdatedFiles,
        IEnumerable<string>? removedFileScopeKeys = null)
    {
        var affectedExternalNameIds = new HashSet<int>();
        var changedScopes = new HashSet<string>(ScopedAssetKey.ScopeComparer);
        var changedScopeIds = new HashSet<int>();
        var removedOrUpdatedScopeIds = new HashSet<int>();
        var updatedScopes = new HashSet<string>(ScopedAssetKey.ScopeComparer);
        var updatedScopeIds = new HashSet<int>();
        var stagedUpdatedFiles = new List<StagedFileExtraction>();
        var stagedUpdatedIndexByScope = new Dictionary<string, int>(ScopedAssetKey.ScopeComparer);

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
                    CollectFileMatchNameIds(existing, affectedExternalNameIds, registerIfMissing: false);
                    UnregisterFileRecord(existing);
                    changedScopes.Add(scope);
                    changedScopeIds.Add(existing.ScopeId);
                    removedOrUpdatedScopeIds.Add(existing.ScopeId);
                }
            }
        }

        if (addedOrUpdatedFiles != null)
        {
            Dictionary<SerializedType, TypeTreeSchemaNode>? schemaCache = null;
            for (int i = 0; i < addedOrUpdatedFiles.Count; i++)
            {
                var file = addedOrUpdatedFiles[i];
                if (file == null)
                {
                    continue;
                }

                schemaCache ??= new Dictionary<SerializedType, TypeTreeSchemaNode>(ReferenceEqualityComparer.Instance);
                string scope = ComputeFileScopeKey(file, _options.BaseDirectory);
                if (_fileRecords.TryGetValue(scope, out var previous))
                {
                    CollectFileMatchNameIds(previous, affectedExternalNameIds, registerIfMissing: false);
                    UnregisterFileRecord(previous);
                    changedScopeIds.Add(previous.ScopeId);
                    removedOrUpdatedScopeIds.Add(previous.ScopeId);
                }

                var staged = ExtractFileRecord(file, schemaCache);
                RegisterFileRecord(staged.Record);
                CollectFileMatchNameIds(staged.Record, affectedExternalNameIds, registerIfMissing: false);

                changedScopes.Add(scope);
                changedScopeIds.Add(staged.Record.ScopeId);
                removedOrUpdatedScopeIds.Add(staged.Record.ScopeId);
                updatedScopes.Add(scope);
                updatedScopeIds.Add(staged.Record.ScopeId);

                if (stagedUpdatedIndexByScope.TryGetValue(scope, out int existingIdx))
                {
                    stagedUpdatedFiles[existingIdx] = staged;
                }
                else
                {
                    stagedUpdatedIndexByScope[scope] = stagedUpdatedFiles.Count;
                    stagedUpdatedFiles.Add(staged);
                }
            }
        }

        var reresolvedCrossScopeIds = new HashSet<int>();
        foreach (var record in _fileRecords.Values)
        {
            if (updatedScopeIds.Contains(record.ScopeId))
            {
                continue;
            }

            if (NeedsCrossFileReresolution(record, changedScopeIds, affectedExternalNameIds))
            {
                reresolvedCrossScopeIds.Add(record.ScopeId);
            }
        }

        int oldNodeCount = _nodeTable.Count;
        var oldNodeTable = _nodeTable;
        var oldNodeNames = _nodeNames;
        var oldNodeContainerIds = _nodeContainerIds;
        var oldNodeTypes = _nodeTypes;
        var oldNodeByteSizes = _nodeByteSizes;
        var oldGraph = _compactGraph;
        var oldAuxRecords = _auxRecords;
        var oldAmbigMeta = _ambigMeta;

        var survivingRecords = _fileRecords.Values
            .Where(r => !updatedScopeIds.Contains(r.ScopeId))
            .OrderBy(static r => r.FileScopeKey, ScopedAssetKey.ScopeComparer)
            .ToList();

        stagedUpdatedFiles.Sort(static (a, b) => ScopedAssetKey.ScopeComparer.Compare(a.Record.FileScopeKey, b.Record.FileScopeKey));

        int totalNodes = 0;
        for (int i = 0; i < survivingRecords.Count; i++)
        {
            totalNodes += survivingRecords[i].NodeCount;
        }
        for (int i = 0; i < stagedUpdatedFiles.Count; i++)
        {
            totalNodes += stagedUpdatedFiles[i].Nodes.Count;
        }

        int[] oldToNewNode = oldNodeCount == 0 ? Array.Empty<int>() : ArrayPool<int>.Shared.Rent(oldNodeCount);
        try
        {
            if (oldNodeCount > 0)
            {
                Array.Fill(oldToNewNode, -1, 0, oldNodeCount);
            }

            var newNodeTable = new CompactNodeIdTable(totalNodes);
            var newNodeNames = totalNodes == 0 ? Array.Empty<string>() : new string[totalNodes];
            var newNodeContainerIds = totalNodes == 0 ? Array.Empty<int>() : new int[totalNodes];
            var newNodeTypes = totalNodes == 0 ? Array.Empty<int>() : new int[totalNodes];
            var newNodeByteSizes = totalNodes == 0 ? Array.Empty<long>() : new long[totalNodes];

            int newCursor = 0;
            for (int f = 0; f < survivingRecords.Count; f++)
            {
                var record = survivingRecords[f];
                int oldStart = record.NodeStart;
                int oldCount = record.NodeCount;
                int newStart = newCursor;
                for (int offset = 0; offset < oldCount; offset++)
                {
                    int oldId = oldStart + offset;
                    long pathId = oldNodeTable.GetPathId(oldId);
                    int newId = newNodeTable.GetOrAdd(record.ScopeId, pathId);
                    oldToNewNode[oldId] = newId;
                    newNodeNames[newId] = oldNodeNames[oldId];
                    newNodeContainerIds[newId] = oldNodeContainerIds[oldId];
                    newNodeTypes[newId] = oldNodeTypes[oldId];
                    newNodeByteSizes[newId] = oldNodeByteSizes[oldId];
                    newCursor++;
                }

                record.NodeStart = newStart;

                if (record.ShaderFallbackNames.Length > 0)
                {
                    for (int k = 0; k < record.ShaderFallbackNames.Length; k++)
                    {
                        var fb = record.ShaderFallbackNames[k];
                        record.ShaderFallbackNames[k] = (oldToNewNode[fb.NodeId], fb.FallbackNameId);
                    }
                }

                if (record.TransformFatherRefs.Length > 0)
                {
                    for (int k = 0; k < record.TransformFatherRefs.Length; k++)
                    {
                        var fr = record.TransformFatherRefs[k];
                        record.TransformFatherRefs[k] = fr.WithSourceNode(oldToNewNode[fr.SourceNode]);
                    }
                }

                if (record.RawCrossFileRefs.Length > 0)
                {
                    for (int k = 0; k < record.RawCrossFileRefs.Length; k++)
                    {
                        var cr = record.RawCrossFileRefs[k];
                        record.RawCrossFileRefs[k] = cr.WithSourceNode(oldToNewNode[cr.SourceNode]);
                    }
                }
            }

            for (int f = 0; f < stagedUpdatedFiles.Count; f++)
            {
                var staged = stagedUpdatedFiles[f];
                var record = staged.Record;
                var localNodes = staged.Nodes;
                int localCount = localNodes.Count;
                var sortedOrder = localCount == 0 ? Array.Empty<int>() : new int[localCount];
                for (int n = 0; n < localCount; n++)
                {
                    sortedOrder[n] = n;
                }
                if (localCount > 1)
                {
                    Array.Sort(sortedOrder, (a, b) => localNodes[a].PathId.CompareTo(localNodes[b].PathId));
                }

                var localMap = localCount == 0 ? Array.Empty<int>() : new int[localCount];
                int newStart = newCursor;

                for (int n = 0; n < localCount; n++)
                {
                    int origIdx = sortedOrder[n];
                    var info = localNodes[origIdx];
                    int newId = newNodeTable.GetOrAdd(record.ScopeId, info.PathId);
                    localMap[origIdx] = newId;
                    newNodeNames[newId] = info.Name;
                    newNodeContainerIds[newId] = info.ContainerId;
                    newNodeTypes[newId] = info.ClassType;
                    newNodeByteSizes[newId] = info.ByteSize;
                    newCursor++;
                }

                record.NodeStart = newStart;
                record.NodeCount = localCount;

                if (staged.ShaderFallbacks != null && staged.ShaderFallbacks.Count > 0)
                {
                    var fallbacks = new (int NodeId, int FallbackNameId)[staged.ShaderFallbacks.Count];
                    for (int k = 0; k < staged.ShaderFallbacks.Count; k++)
                    {
                        var fb = staged.ShaderFallbacks[k];
                        fallbacks[k] = (localMap[fb.LocalNodeIndex], fb.FallbackNameId);
                    }
                    record.ShaderFallbackNames = fallbacks;
                }

                if (staged.TransformFatherRefs != null && staged.TransformFatherRefs.Count > 0)
                {
                    var fathers = new CompactTransformFatherRef[staged.TransformFatherRefs.Count];
                    for (int k = 0; k < staged.TransformFatherRefs.Count; k++)
                    {
                        var fr = staged.TransformFatherRefs[k];
                        fathers[k] = new CompactTransformFatherRef(
                            localMap[fr.SourceLocalIndex],
                            fr.FileId,
                            fr.TargetPathId,
                            fr.ExternalFileNameId,
                            fr.ExternalPathNameId,
                            fr.ExternalStandalonePathId);
                    }
                    record.TransformFatherRefs = fathers;
                }

                if (staged.RawCrossFileRefs.Count > 0)
                {
                    var crossRefs = new CompactRawCrossFileRef[staged.RawCrossFileRefs.Count];
                    for (int k = 0; k < staged.RawCrossFileRefs.Count; k++)
                    {
                        var cr = staged.RawCrossFileRefs[k];
                        crossRefs[k] = new CompactRawCrossFileRef(
                            cr.TargetPathId,
                            localMap[cr.SourceLocalIndex],
                            cr.FileId,
                            cr.LabelId,
                            cr.LabelSlotIndex,
                            cr.ExternalFileNameId,
                            cr.ExternalPathNameId,
                            cr.ExternalStandalonePathId,
                            cr.ExactExpectedType,
                            cr.ExpectedKind,
                            cr.Flags);
                    }
                    record.RawCrossFileRefs = crossRefs;
                }

                staged.LocalIndexToNodeId = localMap;
            }

            _nodeTable = newNodeTable;
            _nodeNames = newNodeNames;
            _nodeContainerIds = newNodeContainerIds;
            _nodeTypes = newNodeTypes;
            _nodeByteSizes = newNodeByteSizes;
            _nodeSceneOrPrefabGroupIds = totalNodes == 0 ? Array.Empty<int>() : CreateFilledArray(totalNodes, -1);
            _nodeMaterialGroupIds = totalNodes == 0 ? Array.Empty<int>() : CreateFilledArray(totalNodes, -1);
            _nodeSkeletonGroupIds = totalNodes == 0 ? Array.Empty<int>() : CreateFilledArray(totalNodes, -1);
            _nodesSortedByKey = false;

            var edgeStage = new EdgeStagingBuffer();
            int oldEdgeCount = oldGraph.EdgeCount;
            int[] candidateScratch = Array.Empty<int>();

            for (int edgeId = 0; edgeId < oldEdgeCount; edgeId++)
            {
                int partition = oldGraph.GetEdgePartition(edgeId);
                if (partition < PartitionFileBase)
                {
                    continue;
                }

                int scopeId = (partition - PartitionFileBase) >> 1;
                bool isCross = ((partition - PartitionFileBase) & 1) != 0;
                if (removedOrUpdatedScopeIds.Contains(scopeId))
                {
                    continue;
                }

                if (isCross && reresolvedCrossScopeIds.Contains(scopeId))
                {
                    continue;
                }

                ref readonly CompactEdgeRecord oldEdge = ref oldGraph.GetEdge(edgeId);
                if (oldEdge.HasAuxData && (EdgeReasonCode)oldAuxRecords[oldEdge.AuxIndex].ReasonCode == EdgeReasonCode.TransformFatherCircular)
                {
                    continue;
                }

                int newSource = oldToNewNode[oldEdge.SourceNode];
                int newTarget = oldEdge.TargetNode >= 0 ? oldToNewNode[oldEdge.TargetNode] : -1;
                if (newSource < 0 || (oldEdge.TargetNode >= 0 && newTarget < 0))
                {
                    continue;
                }

                if (oldEdge.HasAmbiguousCandidates)
                {
                    var oldCandidates = oldGraph.GetAmbiguousCandidateNodes(oldEdge.AuxIndex);
                    if (candidateScratch.Length < oldCandidates.Length)
                    {
                        candidateScratch = new int[oldCandidates.Length];
                    }
                    int validCount = 0;
                    for (int c = 0; c < oldCandidates.Length; c++)
                    {
                        int mapped = oldToNewNode[oldCandidates[c]];
                        if (mapped >= 0)
                        {
                            candidateScratch[validCount++] = mapped;
                        }
                    }
                    var remappedCandidates = candidateScratch.AsSpan(0, validCount).ToArray();
                    var oldMeta = oldAmbigMeta[oldEdge.AuxIndex];
                    edgeStage.AddAmbiguous(
                        new CompactEdgeRecord(
                            newSource,
                            -1,
                            oldEdge.LabelId,
                            oldEdge.EvidenceKind,
                            oldEdge.ResolutionStatus,
                            oldEdge.LabelSlotIndex,
                            auxIndex: -1,
                            oldEdge.EdgeFlags,
                            oldEdge.ConfidenceBasisPoints),
                        remappedCandidates,
                        oldMeta,
                        partition);
                }
                else if (oldEdge.HasAuxData)
                {
                    var aux = oldAuxRecords[oldEdge.AuxIndex];
                    if ((EdgeReasonCode)aux.ReasonCode == EdgeReasonCode.MultiNodeCircular)
                    {
                        if (oldEdge.EvidenceKind == CompactEvidenceKind.ExternalFileReference)
                        {
                            if (CanPackExternalResolved(aux.SecondaryId, aux.ExternalNameId))
                            {
                                edgeStage.Add(
                                    new CompactEdgeRecord(
                                        newSource,
                                        newTarget,
                                        oldEdge.LabelId,
                                        oldEdge.EvidenceKind,
                                        CompactResolutionStatus.Resolved,
                                        oldEdge.LabelSlotIndex,
                                        PackExternalResolved(aux.SecondaryId, aux.ExternalNameId),
                                        oldEdge.EdgeFlags & ~CompactEdgeFlags.HasAuxData,
                                        oldEdge.ConfidenceBasisPoints),
                                    partition);
                            }
                            else
                            {
                                edgeStage.AddWithAux(
                                    new CompactEdgeRecord(
                                        newSource,
                                        newTarget,
                                        oldEdge.LabelId,
                                        oldEdge.EvidenceKind,
                                        CompactResolutionStatus.Resolved,
                                        oldEdge.LabelSlotIndex,
                                        auxIndex: -1,
                                        oldEdge.EdgeFlags | CompactEdgeFlags.HasAuxData,
                                        oldEdge.ConfidenceBasisPoints),
                                    new EdgeAuxRecord(0, aux.ExternalNameId, aux.SecondaryId, 0, EdgeReasonCode.ExternalResolved, 0),
                                    partition);
                            }
                        }
                        else
                        {
                            edgeStage.Add(
                                new CompactEdgeRecord(
                                    newSource,
                                    newTarget,
                                    oldEdge.LabelId,
                                    oldEdge.EvidenceKind,
                                    CompactResolutionStatus.Resolved,
                                    oldEdge.LabelSlotIndex,
                                    auxIndex: -1,
                                    oldEdge.EdgeFlags & ~CompactEdgeFlags.HasAuxData,
                                    oldEdge.ConfidenceBasisPoints),
                                partition);
                        }
                    }
                    else
                    {
                        edgeStage.AddWithAux(
                            new CompactEdgeRecord(
                                newSource,
                                newTarget,
                                oldEdge.LabelId,
                                oldEdge.EvidenceKind,
                                oldEdge.ResolutionStatus,
                                oldEdge.LabelSlotIndex,
                                auxIndex: -1,
                                oldEdge.EdgeFlags,
                                oldEdge.ConfidenceBasisPoints),
                            aux,
                            partition);
                    }
                }
                else
                {
                    edgeStage.Add(
                        new CompactEdgeRecord(
                            newSource,
                            newTarget,
                            oldEdge.LabelId,
                            oldEdge.EvidenceKind,
                            oldEdge.ResolutionStatus,
                            oldEdge.LabelSlotIndex,
                            oldEdge.AuxIndex,
                            oldEdge.EdgeFlags,
                            oldEdge.ConfidenceBasisPoints),
                        partition);
                }
            }

            var matchScratch = new List<int>(4);
            for (int f = 0; f < stagedUpdatedFiles.Count; f++)
            {
                var staged = stagedUpdatedFiles[f];
                var record = staged.Record;
                var localMap = staged.LocalIndexToNodeId!;
                ResolveIntraFileEdgesInto(record, staged.RawIntraFileRefs, localMap, PartitionFileBase + (record.ScopeId << 1), edgeStage);
                if (record.RawCrossFileRefs.Length > 0)
                {
                    ResolveCrossFileEdgesInto(record, PartitionFileBase + (record.ScopeId << 1) + 1, edgeStage, matchScratch);
                }
            }

            foreach (int scopeId in reresolvedCrossScopeIds)
            {
                if (_fileRecordsByScopeId.TryGetValue(scopeId, out var rec) && rec.RawCrossFileRefs.Length > 0)
                {
                    ResolveCrossFileEdgesInto(rec, PartitionFileBase + (scopeId << 1) + 1, edgeStage, matchScratch);
                }
            }

            IncrementalUpdateCount++;
            LastUpdatedFilesCount = changedScopes.Count;
            LastReresolvedFilesCount = updatedScopeIds.Count + reresolvedCrossScopeIds.Count;

            FinalizeFromStagedEdges(edgeStage, matchScratch);
        }
        finally
        {
            if (oldNodeCount > 0)
            {
                ArrayPool<int>.Shared.Return(oldToNewNode, clearArray: false);
            }
        }
    }

    public bool TryGetNode(ScopedAssetKey key, out AssetGraphNode? node)
    {
        if (TryGetNodeId(key, out int nodeId))
        {
            node = MaterializeNode(nodeId);
            return true;
        }

        node = null;
        return false;
    }

    public IReadOnlyList<AssetGraphNode> FindNodesByName(string name, ClassIDType? type = null)
    {
        if (string.IsNullOrEmpty(name))
        {
            return Array.Empty<AssetGraphNode>();
        }

        var nameIndex = EnsureNameIndex();
        if (!nameIndex.TryGetValue(name, out var nodeIds) || nodeIds.Length == 0)
        {
            return Array.Empty<AssetGraphNode>();
        }

        var results = new List<AssetGraphNode>(nodeIds.Length);
        for (int i = 0; i < nodeIds.Length; i++)
        {
            int nodeId = nodeIds[i];
            if (!type.HasValue || (ClassIDType)_nodeTypes[nodeId] == type.Value)
            {
                results.Add(MaterializeNode(nodeId));
            }
        }

        if (!_nodesSortedByKey && results.Count > 1)
        {
            results.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        }

        return results;
    }

    public IReadOnlyList<AssetGraphNode> FindNodesInFile(string fileScopeKey)
    {
        var normalized = ScopedAssetKey.NormalizeFileScopeKey(fileScopeKey);
        if (!_fileRecords.TryGetValue(normalized, out var record) || record.NodeCount == 0)
        {
            return Array.Empty<AssetGraphNode>();
        }

        var nodes = new List<AssetGraphNode>(record.NodeCount);
        int end = record.NodeStart + record.NodeCount;
        for (int nodeId = record.NodeStart; nodeId < end; nodeId++)
        {
            nodes.Add(MaterializeNode(nodeId));
        }

        nodes.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        return nodes;
    }

    public IReadOnlyList<AssetDependencyEdge> GetDirectDependencies(ScopedAssetKey key, bool includeHeuristic = false)
    {
        if (!TryGetNodeId(key, out int nodeId))
        {
            return Array.Empty<AssetDependencyEdge>();
        }

        int[] forwardOffsets = _compactGraph.RawForwardOffsets;
        int start = forwardOffsets[nodeId];
        int length = forwardOffsets[nodeId + 1] - start;
        if (length == 0)
        {
            return Array.Empty<AssetDependencyEdge>();
        }

        if (includeHeuristic)
        {
            return new MaterializedEdgeSliceView(this, _compactGraph.RawForwardEdgeIds, start, length);
        }

        return CreateFilteredEdgeSliceView(_compactGraph.RawForwardEdgeIds, start, length, in DirectDependencyFilterStrict);
    }

    public IReadOnlyList<AssetGraphNode> GetTransitiveDependencies(
        ScopedAssetKey key,
        bool includeHeuristic = false,
        int maxDepth = 64)
    {
        if (maxDepth <= 0 || !TryGetNodeId(key, out int nodeId))
        {
            return Array.Empty<AssetGraphNode>();
        }

        var filter = includeHeuristic ? TraversalFilterHeuristic : CompactEdgeFilter.ProvenAndCircular;
        ReadOnlySpan<int> start = stackalloc int[1] { nodeId };
        int[] reachable = CompactGraphAlgorithms.CollectTransitiveReachable(
            _compactGraph,
            start,
            GraphTraversalDirection.Outgoing,
            in filter,
            maxDepth,
            includeStartNodes: false);

        if (reachable.Length == 0)
        {
            return Array.Empty<AssetGraphNode>();
        }

        var result = new List<AssetGraphNode>(reachable.Length);
        AppendOrderedNodes(reachable, result);
        return result;
    }

    public IReadOnlyList<AssetDependencyEdge> GetDirectConsumers(ScopedAssetKey key, bool includeHeuristic = false)
    {
        if (!TryGetNodeId(key, out int nodeId))
        {
            return Array.Empty<AssetDependencyEdge>();
        }

        int[] reverseOffsets = _compactGraph.RawReverseOffsets;
        int start = reverseOffsets[nodeId];
        int length = reverseOffsets[nodeId + 1] - start;
        if (length == 0)
        {
            return Array.Empty<AssetDependencyEdge>();
        }

        var filter = includeHeuristic ? TraversalFilterHeuristic : CompactEdgeFilter.ProvenAndCircular;
        return CreateFilteredEdgeSliceView(_compactGraph.RawReverseEdgeIds, start, length, in filter);
    }

    private IReadOnlyList<AssetDependencyEdge> CreateFilteredEdgeSliceView(
        int[] backingEdgeIds,
        int offset,
        int length,
        in CompactEdgeFilter filter)
    {
        if (length == 0)
        {
            return Array.Empty<AssetDependencyEdge>();
        }

        int firstMismatch = -1;
        for (int i = 0; i < length; i++)
        {
            ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(backingEdgeIds[offset + i]);
            if (!edge.Matches(in filter))
            {
                firstMismatch = i;
                break;
            }
        }

        if (firstMismatch < 0)
        {
            return new MaterializedEdgeSliceView(this, backingEdgeIds, offset, length);
        }

        int matchCount = firstMismatch;
        for (int i = firstMismatch + 1; i < length; i++)
        {
            ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(backingEdgeIds[offset + i]);
            if (edge.Matches(in filter))
            {
                matchCount++;
            }
        }

        if (matchCount == 0)
        {
            return Array.Empty<AssetDependencyEdge>();
        }

        var filtered = new int[matchCount];
        if (firstMismatch > 0)
        {
            Array.Copy(backingEdgeIds, offset, filtered, 0, firstMismatch);
        }

        int write = firstMismatch;
        for (int i = firstMismatch + 1; i < length; i++)
        {
            int edgeId = backingEdgeIds[offset + i];
            ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(edgeId);
            if (edge.Matches(in filter))
            {
                filtered[write++] = edgeId;
            }
        }

        return new MaterializedEdgeSliceView(this, filtered, 0, matchCount);
    }

    public IReadOnlyList<AssetGraphNode> GetTransitiveConsumers(
        ScopedAssetKey key,
        bool includeHeuristic = false,
        int maxDepth = 64)
    {
        if (maxDepth <= 0 || !TryGetNodeId(key, out int nodeId))
        {
            return Array.Empty<AssetGraphNode>();
        }

        var filter = includeHeuristic ? TraversalFilterHeuristic : CompactEdgeFilter.ProvenAndCircular;
        ReadOnlySpan<int> start = stackalloc int[1] { nodeId };
        int[] reachable = CompactGraphAlgorithms.CollectTransitiveReachable(
            _compactGraph,
            start,
            GraphTraversalDirection.Incoming,
            in filter,
            maxDepth,
            includeStartNodes: false);

        if (reachable.Length == 0)
        {
            return Array.Empty<AssetGraphNode>();
        }

        var result = new List<AssetGraphNode>(reachable.Length);
        AppendOrderedNodes(reachable, result);
        return result;
    }

    public IReadOnlyList<DependencyReferencePath> ExplainReferencePaths(
        ScopedAssetKey from,
        ScopedAssetKey to,
        bool includeHeuristic = false,
        int maxPaths = 16,
        int maxDepth = 32)
    {
        if (maxPaths <= 0 || maxDepth <= 0 || !TryGetNodeId(from, out int fromId) || !TryGetNodeId(to, out int toId))
        {
            return Array.Empty<DependencyReferencePath>();
        }

        var filter = includeHeuristic ? TraversalFilterHeuristic : CompactEdgeFilter.ProvenAndCircular;
        var results = new List<DependencyReferencePath>();

        if (fromId == toId)
        {
            var outgoing = _compactGraph.GetOutgoingEdgeIds(fromId);
            for (int i = 0; i < outgoing.Length && results.Count < maxPaths; i++)
            {
                int edgeId = outgoing[i];
                ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(edgeId);
                if (edge.TargetNode == toId && edge.Matches(in filter))
                {
                    var chain = new[] { MaterializeEdge(edgeId) };
                    results.Add(new DependencyReferencePath
                    {
                        From = from,
                        To = to,
                        Edges = chain,
                        Explanation = BuildPathExplanation(chain)
                    });
                }
            }

            return results;
        }

        var edgePaths = CompactGraphAlgorithms.FindSimplePaths(
            _compactGraph,
            fromId,
            toId,
            in filter,
            maxDepth,
            maxPaths,
            MaxPathSearchExpansions);

        for (int p = 0; p < edgePaths.Count; p++)
        {
            var edgeIds = edgePaths[p];
            var materialized = new AssetDependencyEdge[edgeIds.Length];
            for (int e = 0; e < edgeIds.Length; e++)
            {
                materialized[e] = MaterializeEdge(edgeIds[e]);
            }

            results.Add(new DependencyReferencePath
            {
                From = from,
                To = to,
                Edges = materialized,
                Explanation = BuildPathExplanation(materialized)
            });
        }

        return results;
    }

    public IReadOnlyList<AssetGraphNode> GetOrphanNodes(bool includeHeuristic = false)
    {
        var filter = includeHeuristic ? TraversalFilterHeuristic : CompactEdgeFilter.ProvenAndCircular;
        int nodeCount = _nodeTable.Count;
        var orphans = new List<AssetGraphNode>();

        for (int nodeId = 0; nodeId < nodeCount; nodeId++)
        {
            var nodeType = (ClassIDType)_nodeTypes[nodeId];
            if (nodeType is ClassIDType.AssetBundle or ClassIDType.ResourceManager)
            {
                continue;
            }

            if (!HasExternalIncomingEdge(nodeId, in filter))
            {
                orphans.Add(MaterializeNode(nodeId));
            }
        }

        if (!_nodesSortedByKey && orphans.Count > 1)
        {
            orphans.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        }

        return orphans;
    }

    public IReadOnlyList<SharedResourceInfo> GetSharedResources(int minConsumerCount = 2, bool includeHeuristic = false)
    {
        int threshold = Math.Max(1, minConsumerCount);
        var filter = includeHeuristic ? TraversalFilterHeuristic : CompactEdgeFilter.ProvenAndCircular;
        int nodeCount = _nodeTable.Count;
        var shared = new List<SharedResourceInfo>();
        var seenSources = new CompactEpochSet(nodeCount);
        var sourceIdBuffer = new List<int>();

        for (int nodeId = 0; nodeId < nodeCount; nodeId++)
        {
            var incoming = _compactGraph.GetIncomingEdgeIds(nodeId);
            if (incoming.Length < threshold)
            {
                continue;
            }

            seenSources.Reset();
            sourceIdBuffer.Clear();
            for (int i = 0; i < incoming.Length; i++)
            {
                ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(incoming[i]);
                if (edge.SourceNode != nodeId && edge.Matches(in filter) && seenSources.TryAdd(edge.SourceNode))
                {
                    sourceIdBuffer.Add(edge.SourceNode);
                }
            }

            if (sourceIdBuffer.Count >= threshold)
            {
                var keys = new List<ScopedAssetKey>(sourceIdBuffer.Count);
                for (int i = 0; i < sourceIdBuffer.Count; i++)
                {
                    keys.Add(GetNodeKey(sourceIdBuffer[i]));
                }
                keys.Sort();

                shared.Add(new SharedResourceInfo
                {
                    Node = MaterializeNode(nodeId),
                    ConsumerCount = keys.Count,
                    ConsumerKeys = keys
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
        var edges = _compactGraph.Edges;
        for (int edgeId = 0; edgeId < edges.Length; edgeId++)
        {
            if (edges[edgeId].IsBroken)
            {
                broken.Add(MaterializeEdge(edgeId));
            }
        }

        return broken;
    }

    public IReadOnlyList<IReadOnlyList<AssetGraphNode>> GetStronglyConnectedComponents(
        bool includeHeuristic = false,
        bool cyclicOnly = false)
    {
        var scc = GetOrComputeScc(includeHeuristic);
        var components = new List<IReadOnlyList<AssetGraphNode>>(cyclicOnly ? scc.CyclicComponentCount : scc.ComponentCount);

        for (int compId = 0; compId < scc.ComponentCount; compId++)
        {
            if (cyclicOnly && !scc.IsComponentCyclic(compId))
            {
                continue;
            }

            var nodeIds = scc.GetComponentNodes(compId);
            var nodes = new List<AssetGraphNode>(nodeIds.Length);
            AppendOrderedNodes(nodeIds, nodes);
            components.Add(nodes);
        }

        components.Sort(static (a, b) =>
        {
            if (a.Count == 0 && b.Count == 0) return 0;
            if (a.Count == 0) return -1;
            if (b.Count == 0) return 1;
            return a[0].Key.CompareTo(b[0].Key);
        });
        return components;
    }

    public bool IsInCycle(ScopedAssetKey key, bool includeHeuristic = false)
    {
        if (!TryGetNodeId(key, out int nodeId))
        {
            return false;
        }

        return GetOrComputeScc(includeHeuristic).IsNodeInCycle(nodeId);
    }

    public GraphPageResult<AssetDependencyEdge> GetEdgesPage(GraphPageRequest page, CompactEdgeFilter? filter = null)
    {
        int totalEdges = _compactGraph.EdgeCount;
        if (!filter.HasValue || filter.Value == CompactEdgeFilter.All)
        {
            if (page.Offset >= totalEdges || page.Limit == 0)
            {
                return new GraphPageResult<AssetDependencyEdge>(Array.Empty<AssetDependencyEdge>(), page.Offset, page.Limit, totalEdges);
            }

            int take = (int)Math.Min(page.Limit, (long)totalEdges - page.Offset);
            var items = new AssetDependencyEdge[take];
            for (int i = 0; i < take; i++)
            {
                items[i] = MaterializeEdge(page.Offset + i);
            }

            return new GraphPageResult<AssetDependencyEdge>(items, page.Offset, page.Limit, totalEdges);
        }

        var activeFilter = filter.Value;
        long endOffset = (long)page.Offset + page.Limit;
        int seen = 0;
        var pageItems = page.Limit > 0 ? new List<AssetDependencyEdge>() : new List<AssetDependencyEdge>(0);
        var edges = _compactGraph.Edges;
        for (int edgeId = 0; edgeId < edges.Length; edgeId++)
        {
            if (!edges[edgeId].Matches(in activeFilter))
            {
                continue;
            }

            if (page.Limit > 0 && seen >= page.Offset && seen < endOffset)
            {
                pageItems.Add(MaterializeEdge(edgeId));
            }
            seen++;
        }

        return new GraphPageResult<AssetDependencyEdge>(
            pageItems.Count == 0 ? Array.Empty<AssetDependencyEdge>() : pageItems,
            page.Offset,
            page.Limit,
            seen);
    }

    public GraphPageResult<AssetDependencyEdge> GetDirectDependenciesPage(
        ScopedAssetKey key,
        GraphPageRequest page,
        bool includeHeuristic = false)
    {
        if (!TryGetNodeId(key, out int nodeId))
        {
            return new GraphPageResult<AssetDependencyEdge>(Array.Empty<AssetDependencyEdge>(), page.Offset, page.Limit, 0);
        }

        var filter = includeHeuristic ? CompactEdgeFilter.All : DirectDependencyFilterStrict;
        return PageEdgeSlice(_compactGraph.GetOutgoingEdgeIds(nodeId), in filter, page);
    }

    public GraphPageResult<AssetDependencyEdge> GetDirectConsumersPage(
        ScopedAssetKey key,
        GraphPageRequest page,
        bool includeHeuristic = false)
    {
        if (!TryGetNodeId(key, out int nodeId))
        {
            return new GraphPageResult<AssetDependencyEdge>(Array.Empty<AssetDependencyEdge>(), page.Offset, page.Limit, 0);
        }

        var filter = includeHeuristic ? TraversalFilterHeuristic : CompactEdgeFilter.ProvenAndCircular;
        return PageEdgeSlice(_compactGraph.GetIncomingEdgeIds(nodeId), in filter, page);
    }

    public GraphPageResult<AssetGraphNode> GetTransitiveDependenciesPage(
        ScopedAssetKey key,
        GraphPageRequest page,
        int maxDepth = 64,
        bool includeHeuristic = false)
    {
        if (maxDepth <= 0 || !TryGetNodeId(key, out int nodeId))
        {
            return new GraphPageResult<AssetGraphNode>(Array.Empty<AssetGraphNode>(), page.Offset, page.Limit, 0);
        }

        var filter = includeHeuristic ? TraversalFilterHeuristic : CompactEdgeFilter.ProvenAndCircular;
        ReadOnlySpan<int> start = stackalloc int[1] { nodeId };
        if (_nodesSortedByKey)
        {
            var idPage = CompactGraphAlgorithms.GetTransitivePage(
                _compactGraph,
                start,
                GraphTraversalDirection.Outgoing,
                in filter,
                page,
                maxDepth,
                includeStartNodes: false);
            return MaterializeNodePage(idPage);
        }

        int[] reachable = CompactGraphAlgorithms.CollectTransitiveReachable(
            _compactGraph,
            start,
            GraphTraversalDirection.Outgoing,
            in filter,
            maxDepth,
            includeStartNodes: false);
        return PageSortedNodeIds(reachable, page);
    }

    public GraphPageResult<AssetGraphNode> GetTransitiveConsumersPage(
        ScopedAssetKey key,
        GraphPageRequest page,
        int maxDepth = 64,
        bool includeHeuristic = false)
    {
        if (maxDepth <= 0 || !TryGetNodeId(key, out int nodeId))
        {
            return new GraphPageResult<AssetGraphNode>(Array.Empty<AssetGraphNode>(), page.Offset, page.Limit, 0);
        }

        var filter = includeHeuristic ? TraversalFilterHeuristic : CompactEdgeFilter.ProvenAndCircular;
        ReadOnlySpan<int> start = stackalloc int[1] { nodeId };
        if (_nodesSortedByKey)
        {
            var idPage = CompactGraphAlgorithms.GetTransitivePage(
                _compactGraph,
                start,
                GraphTraversalDirection.Incoming,
                in filter,
                page,
                maxDepth,
                includeStartNodes: false);
            return MaterializeNodePage(idPage);
        }

        int[] reachable = CompactGraphAlgorithms.CollectTransitiveReachable(
            _compactGraph,
            start,
            GraphTraversalDirection.Incoming,
            in filter,
            maxDepth,
            includeStartNodes: false);
        return PageSortedNodeIds(reachable, page);
    }

    public GraphPageResult<AssetGraphNode> GetOrphanNodesPage(GraphPageRequest page, bool includeHeuristic = false)
    {
        var filter = includeHeuristic ? TraversalFilterHeuristic : CompactEdgeFilter.ProvenAndCircular;
        int nodeCount = _nodeTable.Count;
        if (_nodesSortedByKey)
        {
            long endOffset = (long)page.Offset + page.Limit;
            int seen = 0;
            var items = page.Limit > 0 ? new List<AssetGraphNode>() : new List<AssetGraphNode>(0);
            for (int nodeId = 0; nodeId < nodeCount; nodeId++)
            {
                var nodeType = (ClassIDType)_nodeTypes[nodeId];
                if (nodeType is ClassIDType.AssetBundle or ClassIDType.ResourceManager || HasExternalIncomingEdge(nodeId, in filter))
                {
                    continue;
                }

                if (page.Limit > 0 && seen >= page.Offset && seen < endOffset)
                {
                    items.Add(MaterializeNode(nodeId));
                }
                seen++;
            }

            return new GraphPageResult<AssetGraphNode>(
                items.Count == 0 ? Array.Empty<AssetGraphNode>() : items,
                page.Offset,
                page.Limit,
                seen);
        }

        var orphanIds = new List<int>();
        for (int nodeId = 0; nodeId < nodeCount; nodeId++)
        {
            var nodeType = (ClassIDType)_nodeTypes[nodeId];
            if (nodeType is not (ClassIDType.AssetBundle or ClassIDType.ResourceManager) && !HasExternalIncomingEdge(nodeId, in filter))
            {
                orphanIds.Add(nodeId);
            }
        }

        return PageSortedNodeIds(CollectionsMarshal.AsSpan(orphanIds), page);
    }

    public GraphPageResult<SharedResourceInfo> GetSharedResourcesPage(
        GraphPageRequest page,
        int minConsumerCount = 2,
        bool includeHeuristic = false)
    {
        int threshold = Math.Max(1, minConsumerCount);
        var filter = includeHeuristic ? TraversalFilterHeuristic : CompactEdgeFilter.ProvenAndCircular;
        int nodeCount = _nodeTable.Count;
        var entries = new List<(int NodeId, int ConsumerCount)>();
        var seenSources = new CompactEpochSet(nodeCount);

        for (int nodeId = 0; nodeId < nodeCount; nodeId++)
        {
            var incoming = _compactGraph.GetIncomingEdgeIds(nodeId);
            if (incoming.Length < threshold)
            {
                continue;
            }

            seenSources.Reset();
            int count = 0;
            for (int i = 0; i < incoming.Length; i++)
            {
                ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(incoming[i]);
                if (edge.SourceNode != nodeId && edge.Matches(in filter) && seenSources.TryAdd(edge.SourceNode))
                {
                    count++;
                }
            }

            if (count >= threshold)
            {
                entries.Add((nodeId, count));
            }
        }

        entries.Sort((a, b) =>
        {
            int cmp = b.ConsumerCount.CompareTo(a.ConsumerCount);
            return cmp != 0 ? cmp : CompareNodeIdsByKey(a.NodeId, b.NodeId);
        });

        int totalCount = entries.Count;
        if (page.Offset >= totalCount || page.Limit == 0)
        {
            return new GraphPageResult<SharedResourceInfo>(Array.Empty<SharedResourceInfo>(), page.Offset, page.Limit, totalCount);
        }

        int take = (int)Math.Min(page.Limit, (long)totalCount - page.Offset);
        var pageItems = new List<SharedResourceInfo>(take);
        var consumerBuffer = new List<int>();
        for (int i = 0; i < take; i++)
        {
            int nodeId = entries[page.Offset + i].NodeId;
            var incoming = _compactGraph.GetIncomingEdgeIds(nodeId);
            seenSources.Reset();
            consumerBuffer.Clear();
            for (int e = 0; e < incoming.Length; e++)
            {
                ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(incoming[e]);
                if (edge.SourceNode != nodeId && edge.Matches(in filter) && seenSources.TryAdd(edge.SourceNode))
                {
                    consumerBuffer.Add(edge.SourceNode);
                }
            }

            var consumerKeys = new List<ScopedAssetKey>(consumerBuffer.Count);
            for (int k = 0; k < consumerBuffer.Count; k++)
            {
                consumerKeys.Add(GetNodeKey(consumerBuffer[k]));
            }
            consumerKeys.Sort();

            pageItems.Add(new SharedResourceInfo
            {
                Node = MaterializeNode(nodeId),
                ConsumerCount = consumerKeys.Count,
                ConsumerKeys = consumerKeys
            });
        }

        return new GraphPageResult<SharedResourceInfo>(pageItems, page.Offset, page.Limit, totalCount);
    }

    public GraphPageResult<AssetDependencyEdge> GetBrokenEdgesPage(GraphPageRequest page)
    {
        return GetEdgesPage(page, CompactEdgeFilter.BrokenOnly);
    }

    public void SaveBinaryIndex(string path, ReadOnlySpan<byte> sourceSignature)
    {
        CompactGraphBinaryIndex.WriteAtomic(
            path,
            sourceSignature,
            _nodeTable,
            _scopeTable,
            _labelTable,
            _externalTable,
            _compactGraph);
    }

    public static bool TryLoadCompactGraphIndex(
        string path,
        ReadOnlySpan<byte> expectedSignature,
        [NotNullWhen(true)] out CompactGraphSnapshot? snapshot)
    {
        return CompactGraphBinaryIndex.TryRead(
            path,
            expectedSignature,
            out snapshot,
            scopeComparer: ScopedAssetKey.ScopeComparer,
            labelComparer: StringComparer.Ordinal,
            externalComparer: StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<AssetNodeGroup> GroupNodes(AssetGroupingKind groupingKind)
    {
        int nodeCount = _nodeTable.Count;
        var buckets = new Dictionary<string, (string DisplayName, List<int> NodeIds)>(StringComparer.OrdinalIgnoreCase);
        var seenNodes = new PooledBitSet(nodeCount);

        try
        {
            static void AddToBucket(
                Dictionary<string, (string DisplayName, List<int> NodeIds)> targetBuckets,
                ref PooledBitSet seen,
                string key,
                string displayName,
                int nodeId)
            {
                if (!seen.TryAdd(nodeId))
                {
                    return;
                }

                if (!targetBuckets.TryGetValue(key, out var bucket))
                {
                    bucket = (displayName, new List<int>());
                    targetBuckets[key] = bucket;
                }

                bucket.NodeIds.Add(nodeId);
            }

            switch (groupingKind)
            {
                case AssetGroupingKind.Hierarchy:
                    for (int nodeId = 0; nodeId < nodeCount; nodeId++)
                    {
                        int groupId = _nodeSceneOrPrefabGroupIds[nodeId];
                        if (groupId < 0)
                        {
                            continue;
                        }

                        var nodeType = (ClassIDType)_nodeTypes[nodeId];
                        if (nodeType == ClassIDType.GameObject
                            || nodeType is ClassIDType.Transform or ClassIDType.RectTransform
                            || !KnownNonComponentAssetTypes.Contains(nodeType))
                        {
                            string groupName = _groupNameTable.GetString(groupId);
                            if (!string.IsNullOrWhiteSpace(groupName))
                            {
                                AddToBucket(buckets, ref seenNodes, groupName, groupName, nodeId);
                            }
                        }
                    }
                    break;

                case AssetGroupingKind.Material:
                    for (int nodeId = 0; nodeId < nodeCount; nodeId++)
                    {
                        int groupId = _nodeMaterialGroupIds[nodeId];
                        if (groupId >= 0)
                        {
                            string groupName = _groupNameTable.GetString(groupId);
                            if (!string.IsNullOrWhiteSpace(groupName))
                            {
                                AddToBucket(buckets, ref seenNodes, groupName, groupName, nodeId);
                            }
                        }
                    }
                    break;

                case AssetGroupingKind.Skeleton:
                    for (int nodeId = 0; nodeId < nodeCount; nodeId++)
                    {
                        int groupId = _nodeSkeletonGroupIds[nodeId];
                        if (groupId >= 0)
                        {
                            string groupName = _groupNameTable.GetString(groupId);
                            if (!string.IsNullOrWhiteSpace(groupName))
                            {
                                AddToBucket(buckets, ref seenNodes, groupName, groupName, nodeId);
                            }
                        }
                    }
                    break;

                case AssetGroupingKind.Scene:
                    for (int nodeId = 0; nodeId < nodeCount; nodeId++)
                    {
                        if (TryGetSceneGroupName(nodeId, out var sceneGroup))
                        {
                            AddToBucket(buckets, ref seenNodes, sceneGroup, sceneGroup, nodeId);
                        }
                    }
                    break;

                case AssetGroupingKind.Prefab:
                    for (int nodeId = 0; nodeId < nodeCount; nodeId++)
                    {
                        if (TryGetPrefabGroupName(nodeId, out var prefabGroup))
                        {
                            AddToBucket(buckets, ref seenNodes, prefabGroup, prefabGroup, nodeId);
                        }
                    }
                    break;

                case AssetGroupingKind.Container:
                    for (int nodeId = 0; nodeId < nodeCount; nodeId++)
                    {
                        int containerId = _nodeContainerIds[nodeId];
                        string containerKey = containerId >= 0 ? _containerTable.GetString(containerId) : string.Empty;
                        if (string.IsNullOrWhiteSpace(containerKey))
                        {
                            containerKey = "(unassigned)";
                        }
                        AddToBucket(buckets, ref seenNodes, containerKey, containerKey, nodeId);
                    }
                    break;
            }
        }
        finally
        {
            seenNodes.Dispose();
        }

        var result = new List<AssetNodeGroup>(buckets.Count);
        foreach (var kvp in buckets.OrderBy(static b => b.Key, StringComparer.OrdinalIgnoreCase))
        {
            var nodeIds = kvp.Value.NodeIds;
            var materialized = new List<AssetGraphNode>(nodeIds.Count);
            AppendOrderedNodes(CollectionsMarshal.AsSpan(nodeIds), materialized);
            result.Add(new AssetNodeGroup
            {
                GroupingKind = groupingKind,
                GroupKey = kvp.Key,
                DisplayName = kvp.Value.DisplayName,
                Nodes = materialized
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
                NodeCount = f.NodeCount
            })
            .ToList();

        int nodeCount = _nodeTable.Count;
        var nodes = new List<AssetGraphNode>(nodeCount);
        for (int nodeId = 0; nodeId < nodeCount; nodeId++)
        {
            nodes.Add(MaterializeNode(nodeId));
        }
        if (!_nodesSortedByKey && nodes.Count > 1)
        {
            nodes.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        }

        _compactGraph.CountEdgesByClassification(
            out int provenCount,
            out int heuristicCount,
            out int ambiguousCount,
            out int missingCount,
            out int incompatibleCount,
            out int circularCount);
        int brokenCount = ambiguousCount + missingCount + incompatibleCount + circularCount;

        var payload = new DependencyGraphExportDto
        {
            SchemaVersion = CurrentSchemaVersion,
            FileCount = files.Count,
            NodeCount = nodes.Count,
            EdgeCount = _compactGraph.EdgeCount,
            ProvenEdgeCount = provenCount,
            BrokenEdgeCount = brokenCount,
            HeuristicEdgeCount = heuristicCount,
            RebuildCount = RebuildCount,
            IncrementalUpdateCount = IncrementalUpdateCount,
            LastUpdatedFilesCount = LastUpdatedFilesCount,
            Files = files,
            Nodes = nodes,
            Edges = Edges
        };

        return JsonSerializer.Serialize(payload, indented ? JsonOptions : CompactJsonOptions);
    }

    internal bool TryGetNodeId(ScopedAssetKey key, out int nodeId)
    {
        if (!_scopeTable.TryGetId(key.FileScopeKey, out int scopeId))
        {
            nodeId = -1;
            return false;
        }

        return _nodeTable.TryGetNodeId(scopeId, key.PathId, out nodeId);
    }

    internal int GetNodeScopeId(int nodeId) => _nodeTable.GetScopeId(nodeId);

    internal string GetScopeKey(int scopeId) => _scopeTable.GetString(scopeId);

    internal ScopedAssetKey GetNodeKey(int nodeId)
    {
        var (scopeId, pathId) = _nodeTable.GetKey(nodeId);
        return new ScopedAssetKey(_scopeTable.GetString(scopeId), pathId);
    }

    internal string GetNodeKeyString(int nodeId)
    {
        var (scopeId, pathId) = _nodeTable.GetKey(nodeId);
        return string.Create(CultureInfo.InvariantCulture, $"{_scopeTable.GetString(scopeId)}#{pathId}");
    }

    internal ClassIDType GetNodeType(int nodeId) => (ClassIDType)_nodeTypes[nodeId];

    internal string GetNodeName(int nodeId) => _nodeNames[nodeId];

    internal void GetNodeSummary(int nodeId, out ScopedAssetKey key, out string name, out ClassIDType type)
    {
        key = GetNodeKey(nodeId);
        name = _nodeNames[nodeId];
        type = (ClassIDType)_nodeTypes[nodeId];
    }

    internal AssetGraphNode MaterializeNode(int nodeId)
    {
        var (scopeId, pathId) = _nodeTable.GetKey(nodeId);
        var record = _fileRecordsByScopeId[scopeId];
        int containerId = _nodeContainerIds[nodeId];
        int sceneOrPrefabId = _nodeSceneOrPrefabGroupIds[nodeId];
        int materialId = _nodeMaterialGroupIds[nodeId];
        int skeletonId = _nodeSkeletonGroupIds[nodeId];

        return new AssetGraphNode
        {
            Key = new ScopedAssetKey(record.FileScopeKey, pathId),
            FileName = record.FileName,
            RelativeFilePath = record.RelativeFilePath,
            Type = (ClassIDType)_nodeTypes[nodeId],
            Name = _nodeNames[nodeId],
            ContainerPath = containerId >= 0 ? _containerTable.GetString(containerId) : string.Empty,
            ByteSize = _nodeByteSizes[nodeId],
            SceneOrPrefabGroup = sceneOrPrefabId >= 0 ? _groupNameTable.GetString(sceneOrPrefabId) : null,
            MaterialGroup = materialId >= 0 ? _groupNameTable.GetString(materialId) : null,
            SkeletonGroup = skeletonId >= 0 ? _groupNameTable.GetString(skeletonId) : null
        };
    }

    internal AssetDependencyEdge MaterializeEdge(int edgeId)
    {
        ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(edgeId);
        ScopedAssetKey sourceKey = GetNodeKey(edge.SourceNode);
        ScopedAssetKey? targetKey = edge.TargetNode >= 0 ? GetNodeKey(edge.TargetNode) : null;
        IReadOnlyList<ScopedAssetKey> candidates = edge.HasAmbiguousCandidates
            ? MaterializeAmbiguousCandidates(edge.AuxIndex)
            : Array.Empty<ScopedAssetKey>();
        string relationLabel = FormatEdgeRelationLabel(in edge);
        string externalFileName = FormatEdgeExternalFileName(edgeId);
        EdgeReasonSnapshot reasonSnapshot = Volatile.Read(ref _edgeReasonSnapshot);

        return new AssetDependencyEdge
        {
            Source = sourceKey,
            Target = targetKey,
            CandidateTargets = candidates,
            EvidenceKind = ToPublicEvidenceKind(edge.EvidenceKind),
            ResolutionStatus = ToPublicResolutionStatus(edge.ResolutionStatus),
            RelationLabel = relationLabel,
            ExternalFileName = externalFileName,
            _reasonSnapshot = reasonSnapshot,
            _reasonEdgeId = edgeId
        };
    }

    internal ScopedAssetKey[] MaterializeAmbiguousCandidates(int ambigGroupIndex)
    {
        var candidateNodeIds = _compactGraph.GetAmbiguousCandidateNodes(ambigGroupIndex);
        if (candidateNodeIds.Length == 0)
        {
            return Array.Empty<ScopedAssetKey>();
        }

        var result = new ScopedAssetKey[candidateNodeIds.Length];
        for (int i = 0; i < candidateNodeIds.Length; i++)
        {
            result[i] = GetNodeKey(candidateNodeIds[i]);
        }

        if (!_nodesSortedByKey && result.Length > 1)
        {
            Array.Sort(result);
        }

        return result;
    }

    internal string FormatEdgeRelationLabel(in CompactEdgeRecord edge)
    {
        return FormatRelationLabel(edge.LabelId, edge.LabelSlotIndex);
    }

    internal int GetEdgeExternalNameId(int edgeId)
    {
        ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(edgeId);
        if (edge.HasAmbiguousCandidates)
        {
            return _ambigMeta[edge.AuxIndex].ExternalNameId;
        }

        if (edge.HasAuxData)
        {
            return _auxRecords[edge.AuxIndex].ExternalNameId;
        }

        if (edge.EvidenceKind == CompactEvidenceKind.ExternalFileReference
            && edge.ResolutionStatus == CompactResolutionStatus.Resolved
            && edge.AuxIndex >= 0)
        {
            UnpackExternalResolved(edge.AuxIndex, out _, out int extNameId);
            return extNameId;
        }

        return -1;
    }

    internal int GetEdgeReasonCode(int edgeId)
    {
        ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(edgeId);
        if (edge.HasAmbiguousCandidates)
        {
            return _ambigMeta[edge.AuxIndex].IsAddressables ? 101 : 100;
        }

        if (edge.HasAuxData)
        {
            return _auxRecords[edge.AuxIndex].ReasonCode;
        }

        if (edge.EvidenceKind == CompactEvidenceKind.ExternalFileReference
            && edge.ResolutionStatus == CompactResolutionStatus.Resolved)
        {
            return (int)EdgeReasonCode.ExternalResolved;
        }

        return (int)EdgeReasonCode.IntraResolved;
    }

    internal string FormatEdgeExternalFileName(int edgeId)
    {
        int extNameId = GetEdgeExternalNameId(edgeId);
        return extNameId >= 0 ? _externalTable.GetString(extNameId) : string.Empty;
    }

    internal string FormatEdgeReason(int edgeId, AssetDependencyEdge materialized)
    {
        return Volatile.Read(ref _edgeReasonSnapshot).FormatEdgeReason(edgeId, materialized);
    }

    internal string FormatEdgeReason(int edgeId)
    {
        ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(edgeId);
        ScopedAssetKey sourceKey = GetNodeKey(edge.SourceNode);
        ScopedAssetKey? targetKey = edge.TargetNode >= 0 ? GetNodeKey(edge.TargetNode) : null;
        IReadOnlyList<ScopedAssetKey> candidates = edge.HasAmbiguousCandidates
            ? MaterializeAmbiguousCandidates(edge.AuxIndex)
            : Array.Empty<ScopedAssetKey>();
        string relationLabel = FormatEdgeRelationLabel(in edge);
        string externalFileName = FormatEdgeExternalFileName(edgeId);
        return Volatile.Read(ref _edgeReasonSnapshot).FormatEdgeReason(in edge, sourceKey, targetKey, candidates, relationLabel, externalFileName);
    }

    internal void AppendOrderedNodes(ReadOnlySpan<int> nodeIds, List<AssetGraphNode> destination)
    {
        if (nodeIds.IsEmpty)
        {
            return;
        }

        int start = destination.Count;
        for (int i = 0; i < nodeIds.Length; i++)
        {
            destination.Add(MaterializeNode(nodeIds[i]));
        }

        if (!_nodesSortedByKey && nodeIds.Length > 1)
        {
            destination.Sort(start, nodeIds.Length, AssetGraphNodeKeyComparer.Instance);
        }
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

    internal int CompareEdgeIdsDeterministic(int leftEdgeId, int rightEdgeId)
    {
        ref readonly CompactEdgeRecord left = ref _compactGraph.GetEdge(leftEdgeId);
        ref readonly CompactEdgeRecord right = ref _compactGraph.GetEdge(rightEdgeId);
        return CompareCompactEdges(
            in left,
            GetEdgeExternalNameId(leftEdgeId),
            in right,
            GetEdgeExternalNameId(rightEdgeId));
    }

    internal sealed class EdgeReasonSnapshot
    {
        internal static readonly EdgeReasonSnapshot Empty = new(
            CompactDirectedGraph.Empty,
            Array.Empty<EdgeAuxRecord>(),
            Array.Empty<AmbiguousEdgeMeta>(),
            new CompactNodeIdTable(),
            Array.Empty<string>(),
            Array.Empty<int>(),
            Array.Empty<string?>(),
            Array.Empty<string>(),
            Array.Empty<string>());

        private readonly CompactDirectedGraph _compactGraph;
        private readonly EdgeAuxRecord[] _auxRecords;
        private readonly AmbiguousEdgeMeta[] _ambigMeta;
        private readonly CompactNodeIdTable _nodeTable;
        private readonly string[] _nodeNames;
        private readonly int[] _nodeTypes;
        private readonly string?[] _relativeFilePathsByScopeId;
        private readonly string[] _externalNames;
        private readonly string[] _groupNames;

        internal EdgeReasonSnapshot(
            CompactDirectedGraph compactGraph,
            EdgeAuxRecord[] auxRecords,
            AmbiguousEdgeMeta[] ambigMeta,
            CompactNodeIdTable nodeTable,
            string[] nodeNames,
            int[] nodeTypes,
            string?[] relativeFilePathsByScopeId,
            string[] externalNames,
            string[] groupNames)
        {
            _compactGraph = compactGraph;
            _auxRecords = auxRecords;
            _ambigMeta = ambigMeta;
            _nodeTable = nodeTable;
            _nodeNames = nodeNames;
            _nodeTypes = nodeTypes;
            _relativeFilePathsByScopeId = relativeFilePathsByScopeId;
            _externalNames = externalNames;
            _groupNames = groupNames;
        }

        internal string[] ExternalNames => _externalNames;
        internal string[] GroupNames => _groupNames;

        internal string FormatEdgeReason(int edgeId, AssetDependencyEdge materialized)
        {
            ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(edgeId);
            return FormatEdgeReason(
                in edge,
                materialized.Source,
                materialized.Target,
                materialized.CandidateTargets,
                materialized.RelationLabel,
                materialized.ExternalFileName);
        }

        internal string FormatEdgeReason(
            in CompactEdgeRecord edge,
            ScopedAssetKey sourceKey,
            ScopedAssetKey? targetKey,
            IReadOnlyList<ScopedAssetKey> candidates,
            string relationLabel,
            string externalFileName)
        {
            if (edge.HasAmbiguousCandidates)
            {
                var meta = _ambigMeta[edge.AuxIndex];
                if (meta.IsAddressables)
                {
                    return $"Ambiguous Addressables catalog dependency '{externalFileName}' matches {candidates.Count} loaded bundles.";
                }

                string fileList = meta.FileListStringId >= 0 ? _externalNames[meta.FileListStringId] : string.Empty;
                return $"Ambiguous external reference '{externalFileName}' (PathID {meta.TargetPathId}) matches {meta.MatchedFileCount} loaded files [{fileList}] with {candidates.Count} candidate target(s).";
            }

            if (!edge.HasAuxData)
            {
                if (edge.EvidenceKind == CompactEvidenceKind.ExternalFileReference
                    && edge.ResolutionStatus == CompactResolutionStatus.Resolved
                    && edge.TargetNode >= 0)
                {
                    UnpackExternalResolved(edge.AuxIndex, out int fileId, out _);
                    int targetScopeId = _nodeTable.GetScopeId(edge.TargetNode);
                    string targetRel = GetRequiredRelativeFilePath(targetScopeId);
                    return $"Resolved via external file '{targetRel}' (m_FileID={fileId}, m_PathID={targetKey!.Value.PathId}).";
                }

                long intraPathId = targetKey?.PathId ?? 0;
                return $"Resolved intra-file reference (m_PathID={intraPathId}).";
            }

            var aux = _auxRecords[edge.AuxIndex];
            var reasonCode = (EdgeReasonCode)aux.ReasonCode;
            switch (reasonCode)
            {
                case EdgeReasonCode.ExternalResolved:
                {
                    int targetScopeId = _nodeTable.GetScopeId(edge.TargetNode);
                    string targetRel = GetRequiredRelativeFilePath(targetScopeId);
                    return $"Resolved via external file '{targetRel}' (m_FileID={aux.SecondaryId}, m_PathID={targetKey!.Value.PathId}).";
                }

                case EdgeReasonCode.IntraMissingPathId:
                {
                    int srcScopeId = _nodeTable.GetScopeId(edge.SourceNode);
                    string srcRel = GetRequiredRelativeFilePath(srcScopeId);
                    return $"PathID {aux.Value} was not found in '{srcRel}'.";
                }

                case EdgeReasonCode.ExternalFileIdOutOfRange:
                {
                    int srcScopeId = _nodeTable.GetScopeId(edge.SourceNode);
                    string srcRel = GetRequiredRelativeFilePath(srcScopeId);
                    return $"External file index m_FileID={aux.SecondaryId} is out of range for '{srcRel}'.";
                }

                case EdgeReasonCode.ExternalFileNotLoaded:
                    return $"External file '{externalFileName}' is not loaded.";

                case EdgeReasonCode.ExternalMissingPathId:
                {
                    string matchedRel = TryGetRelativeFilePath(aux.SecondaryId, out string? matchedPath)
                        ? matchedPath
                        : externalFileName;
                    return $"PathID {aux.Value} was not found in external file '{matchedRel}'.";
                }

                case EdgeReasonCode.ExternalAmbiguousNoPathId:
                    return $"External file '{externalFileName}' matched {aux.SecondaryId} loaded files, but none contains PathID {aux.Value}.";

                case EdgeReasonCode.IntraSelfCircular:
                {
                    string targetName = edge.TargetNode >= 0 ? _nodeNames[edge.TargetNode] : string.Empty;
                    return $"Self-referential dependency on '{targetName}' via '{relationLabel}'.";
                }

                case EdgeReasonCode.ExternalSelfCircular:
                    return $"Self-referential external dependency via '{relationLabel}'.";

                case EdgeReasonCode.MultiNodeCircular:
                    return $"Circular dependency detected along '{relationLabel}' ({sourceKey.FormattedKey} -> {targetKey?.FormattedKey}).";

                case EdgeReasonCode.TransformFatherCircular:
                    return $"Circular Transform m_Father hierarchy loop ({sourceKey.FormattedKey} -> {targetKey?.FormattedKey}).";

                case EdgeReasonCode.IntraIncompatible:
                {
                    string targetName = edge.TargetNode >= 0 ? _nodeNames[edge.TargetNode] : string.Empty;
                    var targetType = edge.TargetNode >= 0 ? (ClassIDType)_nodeTypes[edge.TargetNode] : ClassIDType.UnknownType;
                    ClassIDType? exact = aux.ExactExpectedType != 0 ? (ClassIDType)aux.ExactExpectedType : null;
                    return $"Target '{targetName}' ({targetType}) is incompatible with expected type '{DescribeExpectedType((ExpectedTargetKind)aux.ExpectedKind, exact)}'.";
                }

                case EdgeReasonCode.ExternalIncompatible:
                {
                    string targetName = edge.TargetNode >= 0 ? _nodeNames[edge.TargetNode] : string.Empty;
                    var targetType = edge.TargetNode >= 0 ? (ClassIDType)_nodeTypes[edge.TargetNode] : ClassIDType.UnknownType;
                    int targetScopeId = _nodeTable.GetScopeId(edge.TargetNode);
                    string targetRel = GetRequiredRelativeFilePath(targetScopeId);
                    ClassIDType? exact = aux.ExactExpectedType != 0 ? (ClassIDType)aux.ExactExpectedType : null;
                    return $"External target '{targetName}' ({targetType}) in '{targetRel}' is incompatible with expected type '{DescribeExpectedType((ExpectedTargetKind)aux.ExpectedKind, exact)}'.";
                }

                case EdgeReasonCode.AddressablesMissing:
                    return $"Addressables catalog dependency bundle '{externalFileName}' is not loaded.";
                case EdgeReasonCode.AddressablesAmbiguousSource:
                    return $"The source bundle '{externalFileName}' belongs to multiple Unity projects. Its catalog path is required.";

                case EdgeReasonCode.AddressablesResolved:
                {
                    int targetScopeId = _nodeTable.GetScopeId(edge.TargetNode);
                    string targetRel = GetRequiredRelativeFilePath(targetScopeId);
                    return $"Resolved via Addressables catalog dependency to '{targetRel}'.";
                }

                case EdgeReasonCode.AddressablesSelfCircular:
                    return $"Circular Addressables catalog dependency on bundle '{externalFileName}'.";

                case EdgeReasonCode.HeuristicMissingExternalPathId:
                {
                    int targetScopeId = _nodeTable.GetScopeId(edge.TargetNode);
                    string targetRel = GetRequiredRelativeFilePath(targetScopeId);
                    var targetType = (ClassIDType)_nodeTypes[edge.TargetNode];
                    return $"Heuristic match (unproven): external '{externalFileName}' is missing, but '{targetRel}' contains compatible {targetType} at PathID {targetKey!.Value.PathId}.";
                }

                case EdgeReasonCode.HeuristicShaderFallback:
                {
                    string fallback = aux.SecondaryId >= 0 ? _groupNames[aux.SecondaryId] : string.Empty;
                    string targetName = edge.TargetNode >= 0 ? _nodeNames[edge.TargetNode] : string.Empty;
                    return $"Heuristic match (unproven): shader fallback name '{fallback}' matches loaded shader '{targetName}'.";
                }

                case EdgeReasonCode.HeuristicMaterialTextureName:
                {
                    string srcName = _nodeNames[edge.SourceNode];
                    string targetName = edge.TargetNode >= 0 ? _nodeNames[edge.TargetNode] : string.Empty;
                    return $"Heuristic match (unproven): texture '{targetName}' follows naming convention for material '{srcName}'.";
                }

                default:
                    return $"Resolved intra-file reference (m_PathID={targetKey?.PathId ?? 0}).";
            }
        }

        private string GetRequiredRelativeFilePath(int scopeId)
        {
            if (TryGetRelativeFilePath(scopeId, out string? path))
            {
                return path;
            }

            throw new KeyNotFoundException($"Scope ID {scopeId} is not present in the edge reason snapshot.");
        }

        private bool TryGetRelativeFilePath(int scopeId, [NotNullWhen(true)] out string? path)
        {
            if ((uint)scopeId < (uint)_relativeFilePathsByScopeId.Length)
            {
                path = _relativeFilePathsByScopeId[scopeId];
                return path != null;
            }

            path = null;
            return false;
        }
    }

    private CompactSccResult GetOrComputeScc(bool includeHeuristic)
    {
        if (includeHeuristic)
        {
            return _cachedHeuristicScc ??= CompactGraphAlgorithms.ComputeStronglyConnectedComponents(
                _compactGraph,
                in SccFilterHeuristic,
                ignoreStructuralBackLinks: true);
        }

        return _cachedStrictScc ??= CompactGraphAlgorithms.ComputeStronglyConnectedComponents(
            _compactGraph,
            CompactEdgeFilter.ProvenAndCircular,
            ignoreStructuralBackLinks: true);
    }

    private bool HasExternalIncomingEdge(int nodeId, in CompactEdgeFilter filter)
    {
        var incoming = _compactGraph.GetIncomingEdgeIds(nodeId);
        for (int i = 0; i < incoming.Length; i++)
        {
            ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(incoming[i]);
            if (edge.SourceNode != nodeId && edge.Matches(in filter))
            {
                return true;
            }
        }

        return false;
    }

    private GraphPageResult<AssetDependencyEdge> PageEdgeSlice(
        ReadOnlySpan<int> edgeIds,
        in CompactEdgeFilter filter,
        GraphPageRequest page)
    {
        if (edgeIds.IsEmpty)
        {
            return new GraphPageResult<AssetDependencyEdge>(Array.Empty<AssetDependencyEdge>(), page.Offset, page.Limit, 0);
        }

        long endOffset = (long)page.Offset + page.Limit;
        int seen = 0;
        var items = page.Limit > 0 ? new List<AssetDependencyEdge>() : new List<AssetDependencyEdge>(0);
        for (int i = 0; i < edgeIds.Length; i++)
        {
            int edgeId = edgeIds[i];
            if (!_compactGraph.GetEdge(edgeId).Matches(in filter))
            {
                continue;
            }

            if (page.Limit > 0 && seen >= page.Offset && seen < endOffset)
            {
                items.Add(MaterializeEdge(edgeId));
            }
            seen++;
        }

        return new GraphPageResult<AssetDependencyEdge>(
            items.Count == 0 ? Array.Empty<AssetDependencyEdge>() : items,
            page.Offset,
            page.Limit,
            seen);
    }

    private GraphPageResult<AssetGraphNode> MaterializeNodePage(GraphPageResult<int> idPage)
    {
        if (idPage.Items.Count == 0)
        {
            return new GraphPageResult<AssetGraphNode>(Array.Empty<AssetGraphNode>(), idPage.Offset, idPage.Limit, idPage.TotalCount);
        }

        var nodes = new AssetGraphNode[idPage.Items.Count];
        for (int i = 0; i < nodes.Length; i++)
        {
            nodes[i] = MaterializeNode(idPage.Items[i]);
        }

        return new GraphPageResult<AssetGraphNode>(nodes, idPage.Offset, idPage.Limit, idPage.TotalCount);
    }

    private GraphPageResult<AssetGraphNode> PageSortedNodeIds(ReadOnlySpan<int> nodeIds, GraphPageRequest page)
    {
        int totalCount = nodeIds.Length;
        if (totalCount == 0)
        {
            return new GraphPageResult<AssetGraphNode>(Array.Empty<AssetGraphNode>(), page.Offset, page.Limit, 0);
        }

        var sorted = nodeIds.ToArray();
        Array.Sort(sorted, CompareNodeIdsByKey);
        if (page.Offset >= totalCount || page.Limit == 0)
        {
            return new GraphPageResult<AssetGraphNode>(Array.Empty<AssetGraphNode>(), page.Offset, page.Limit, totalCount);
        }

        int take = (int)Math.Min(page.Limit, (long)totalCount - page.Offset);
        var items = new AssetGraphNode[take];
        for (int i = 0; i < take; i++)
        {
            items[i] = MaterializeNode(sorted[page.Offset + i]);
        }

        return new GraphPageResult<AssetGraphNode>(items, page.Offset, page.Limit, totalCount);
    }

    private int CompareNodeIdsByKey(int leftNodeId, int rightNodeId)
    {
        if (leftNodeId == rightNodeId)
        {
            return 0;
        }

        if (_nodesSortedByKey)
        {
            return leftNodeId.CompareTo(rightNodeId);
        }

        var (leftScopeId, leftPathId) = _nodeTable.GetKey(leftNodeId);
        var (rightScopeId, rightPathId) = _nodeTable.GetKey(rightNodeId);
        if (leftScopeId != rightScopeId)
        {
            int cmp = ScopedAssetKey.ScopeComparer.Compare(
                _scopeTable.GetString(leftScopeId),
                _scopeTable.GetString(rightScopeId));
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return leftPathId.CompareTo(rightPathId);
    }

    private Dictionary<string, int[]> EnsureNameIndex()
    {
        if (_nameIndex != null)
        {
            return _nameIndex;
        }

        int nodeCount = _nodeTable.Count;
        var builder = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (int nodeId = 0; nodeId < nodeCount; nodeId++)
        {
            string name = _nodeNames[nodeId];
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            if (!builder.TryGetValue(name, out var list))
            {
                list = new List<int>(1);
                builder[name] = list;
            }
            list.Add(nodeId);
        }

        var index = new Dictionary<string, int[]>(builder.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in builder)
        {
            index[kvp.Key] = kvp.Value.ToArray();
        }

        _nameIndex = index;
        return index;
    }

    private FileGraphRecord CreateMinimalFileRecord(SerializedFile file, string fileScopeKey)
    {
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
        string originalPath = file.originalPath ?? string.Empty;

        return new FileGraphRecord
        {
            ScopeId = _scopeTable.GetOrAdd(fileScopeKey),
            FileScopeKey = fileScopeKey,
            FileName = fileName,
            RelativeFilePath = relativeFilePath,
            OriginalPath = originalPath,
            SourcePath = sourcePath,
            FullName = file.fullName ?? string.Empty,
            CanonicalOriginalPath = !string.IsNullOrWhiteSpace(originalPath) ? NormalizePathForComparison(originalPath) : string.Empty
        };
    }

    private StagedFileExtraction ExtractFileRecord(
        SerializedFile file,
        Dictionary<SerializedType, TypeTreeSchemaNode> schemaCache)
    {
        string fileScopeKey = ComputeFileScopeKey(file, _options.BaseDirectory);
        TotalFileParseCount++;
        _fileParseCounts[fileScopeKey] = _fileParseCounts.TryGetValue(fileScopeKey, out int prev) ? prev + 1 : 1;

        var record = CreateMinimalFileRecord(file, fileScopeKey);
        var staged = new StagedFileExtraction(record);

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

        record.IsSceneFile = objects.Any(static o => o is RenderSettings or LightmapSettings)
            || record.FileName.StartsWith("level", StringComparison.OrdinalIgnoreCase);

        var createdNodePathIds = new HashSet<long>();
        var emittedKeys = new HashSet<(int FileId, long PathId, int LabelId, int LabelSlotIndex)>();
        var refExtNameIds = new HashSet<int>();

        for (int i = 0; i < objects.Length; i++)
        {
            var obj = objects[i];
            if (obj == null || !createdNodePathIds.Add(obj.m_PathID))
            {
                continue;
            }

            string nodeName = ResolveObjectDisplayName(obj, objectsByPathId);
            int containerId = -1;
            if (containerPathsByPathId.TryGetValue(obj.m_PathID, out var containerPath) && containerPath.Length > 0)
            {
                containerId = _containerTable.GetOrAdd(containerPath);
            }

            int localNodeIndex = staged.Nodes.Count;
            staged.Nodes.Add(new StagedNodeInfo(obj.m_PathID, nodeName, containerId, (int)obj.type, obj.byteSize));

            if (obj is Shader shader && shader.m_ParsedForm is { m_FallbackName: { } fallbackName } && !string.IsNullOrWhiteSpace(fallbackName))
            {
                staged.ShaderFallbacks ??= new List<(int, int)>();
                staged.ShaderFallbacks.Add((localNodeIndex, _groupNameTable.GetOrAdd(fallbackName)));
            }

            ExtractObjectReferences(
                file,
                staged,
                obj,
                localNodeIndex,
                ownedComponentToGameObject,
                childTransformToParent,
                packedSpriteToAtlas,
                schemaCache,
                emittedKeys,
                refExtNameIds);
        }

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
                int containerId = -1;
                if (containerPathsByPathId.TryGetValue(info.m_PathID, out var containerPath) && containerPath.Length > 0)
                {
                    containerId = _containerTable.GetOrAdd(containerPath);
                }

                staged.Nodes.Add(new StagedNodeInfo(info.m_PathID, classType.ToString(), containerId, (int)classType, info.byteSize));
            }
        }

        if (refExtNameIds.Count > 0)
        {
            record.ReferencedExternalNameIds = refExtNameIds.ToArray();
        }

        return staged;
    }

    private void ExtractObjectReferences(
        SerializedFile file,
        StagedFileExtraction staged,
        Object obj,
        int sourceLocalIndex,
        Dictionary<long, HashSet<long>> ownedComponentToGameObject,
        Dictionary<long, HashSet<long>> childTransformToParent,
        Dictionary<long, HashSet<long>> packedSpriteToAtlas,
        Dictionary<SerializedType, TypeTreeSchemaNode> schemaCache,
        HashSet<(int FileId, long PathId, int LabelId, int LabelSlotIndex)>? reusableEmittedKeys = null,
        HashSet<int>? reusableRefExtNameIds = null)
    {
        var emittedKeys = reusableEmittedKeys ?? new HashSet<(int FileId, long PathId, int LabelId, int LabelSlotIndex)>();
        emittedKeys.Clear();

        void AddPPtr<T>(
            PPtr<T>? pptr,
            string labelOrTemplate,
            int labelSlotIndex,
            ExpectedTargetKind expectedKind,
            ClassIDType? exactExpectedType = null,
            CompactEvidenceKind localEvidenceKind = CompactEvidenceKind.SerializedPPtr,
            byte rawFlags = 0) where T : Object
        {
            if (pptr == null || pptr.IsNull)
            {
                return;
            }

            AddRawReference(
                file,
                staged,
                sourceLocalIndex,
                pptr.m_FileID,
                pptr.m_PathID,
                _labelTable.GetOrAdd(labelOrTemplate),
                labelSlotIndex,
                expectedKind,
                exactExpectedType,
                localEvidenceKind,
                rawFlags,
                emittedKeys,
                reusableRefExtNameIds);
        }

        void AddPPtrByLabelId<T>(
            PPtr<T>? pptr,
            int labelId,
            int labelSlotIndex,
            ExpectedTargetKind expectedKind,
            ClassIDType? exactExpectedType = null,
            CompactEvidenceKind localEvidenceKind = CompactEvidenceKind.SerializedPPtr,
            byte rawFlags = 0) where T : Object
        {
            if (pptr == null || pptr.IsNull)
            {
                return;
            }

            AddRawReference(
                file,
                staged,
                sourceLocalIndex,
                pptr.m_FileID,
                pptr.m_PathID,
                labelId,
                labelSlotIndex,
                expectedKind,
                exactExpectedType,
                localEvidenceKind,
                rawFlags,
                emittedKeys,
                reusableRefExtNameIds);
        }

        void AddRendererCommon(Renderer r)
        {
            if (r.m_Materials != null)
            {
                for (int i = 0; i < r.m_Materials.Length; i++)
                {
                    AddPPtr(r.m_Materials[i], LabelMaterialsTemplate, i, ExpectedTargetKind.Material);
                }
            }

            AddPPtr(r.m_ProbeAnchor, "m_ProbeAnchor", -1, ExpectedTargetKind.Transform);
        }

        if (obj is Component component)
        {
            bool isTransform = obj is Transform;
            bool isOwnedLocally = component.m_GameObject is { IsNull: false, m_FileID: 0 }
                && ownedComponentToGameObject.TryGetValue(obj.m_PathID, out var owners)
                && owners.Contains(component.m_GameObject.m_PathID);

            if (isTransform)
            {
                AddPPtrByLabelId(
                    component.m_GameObject,
                    _labelIdGameObject,
                    -1,
                    ExpectedTargetKind.GameObject,
                    rawFlags: isOwnedLocally ? RawFlagStructuralBackLink : (byte)0);
            }
            else if (!isOwnedLocally || _options.IncludeComponentOwnerBackLinks)
            {
                AddPPtrByLabelId(
                    component.m_GameObject,
                    _labelIdGameObject,
                    -1,
                    ExpectedTargetKind.GameObject,
                    rawFlags: isOwnedLocally ? RawFlagStructuralBackLink : (byte)0);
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
                        AddPPtrByLabelId(go.m_Components[i], _labelIdComponents, i, ExpectedTargetKind.Component);
                    }
                }
                break;

            case Transform transform:
                if (transform.m_Children != null)
                {
                    for (int i = 0; i < transform.m_Children.Length; i++)
                    {
                        AddPPtrByLabelId(transform.m_Children[i], _labelIdChildren, i, ExpectedTargetKind.Transform);
                    }
                }

                if (transform.m_Father is { IsNull: false } fatherPtr)
                {
                    ExtractExternalStrings(file, fatherPtr.m_FileID, out int extFileId, out int extPathId, out int extStandaloneId, out bool outOfRange);
                    staged.TransformFatherRefs ??= new List<StagedTransformFatherRef>();
                    staged.TransformFatherRefs.Add(new StagedTransformFatherRef(
                        sourceLocalIndex,
                        fatherPtr.m_FileID,
                        fatherPtr.m_PathID,
                        extFileId,
                        extPathId,
                        extStandaloneId));

                    bool isReciprocalChild = fatherPtr.m_FileID == 0
                        && childTransformToParent.TryGetValue(transform.m_PathID, out var parents)
                        && parents.Contains(fatherPtr.m_PathID);
                    bool isSelfLoop = fatherPtr.m_FileID == 0 && fatherPtr.m_PathID == transform.m_PathID;

                    if (!isReciprocalChild || isSelfLoop || _options.IncludeHierarchyParentBackLinks)
                    {
                        byte flags = RawFlagHierarchyFather;
                        if (isReciprocalChild && !isSelfLoop)
                        {
                            flags |= RawFlagStructuralBackLink;
                        }
                        if (outOfRange)
                        {
                            flags |= RawFlagExternalOutOfRange;
                        }

                        AddPPtrByLabelId(
                            fatherPtr,
                            _labelIdFather,
                            -1,
                            ExpectedTargetKind.Transform,
                            rawFlags: flags);
                    }
                }
                break;

            case MeshFilter meshFilter:
                AddPPtrByLabelId(meshFilter.m_Mesh, _labelIdMesh, -1, ExpectedTargetKind.Mesh);
                break;

            case SkinnedMeshRenderer smr:
                AddRendererCommon(smr);
                AddPPtrByLabelId(smr.m_Mesh, _labelIdMesh, -1, ExpectedTargetKind.Mesh);
                AddPPtrByLabelId(smr.m_RootBone, _labelIdRootBone, -1, ExpectedTargetKind.Transform);
                if (smr.m_Bones != null)
                {
                    for (int i = 0; i < smr.m_Bones.Length; i++)
                    {
                        AddPPtrByLabelId(smr.m_Bones[i], _labelIdBones, i, ExpectedTargetKind.Transform);
                    }
                }
                break;

            case MeshRenderer mr:
                AddRendererCommon(mr);
                AddPPtr(mr.m_AdditionalVertexStreams, "m_AdditionalVertexStreams", -1, ExpectedTargetKind.Mesh);
                AddPPtr(mr.m_EnlightenVertexStream, "m_EnlightenVertexStream", -1, ExpectedTargetKind.Mesh);
                break;

            case Renderer renderer:
                AddRendererCommon(renderer);
                break;

            case Material material:
                AddPPtr(material.m_Shader, "m_Shader", -1, ExpectedTargetKind.Shader);
                AddPPtr(material.m_Parent, "m_Parent", -1, ExpectedTargetKind.Material);
                if (material.m_SavedProperties?.m_TexEnvs != null)
                {
                    for (int i = 0; i < material.m_SavedProperties.m_TexEnvs.Length; i++)
                    {
                        var kvp = material.m_SavedProperties.m_TexEnvs[i];
                        var texPtr = kvp.Value?.m_Texture;
                        if (texPtr != null && !texPtr.IsNull)
                        {
                            if (string.IsNullOrWhiteSpace(kvp.Key))
                            {
                                AddPPtr(texPtr, LabelTexEnvsTemplate, i, ExpectedTargetKind.Texture);
                            }
                            else
                            {
                                AddPPtr(texPtr, kvp.Key, -1, ExpectedTargetKind.Texture);
                            }
                        }
                    }
                }
                break;

            case Shader shader:
                if (shader.m_Dependencies != null)
                {
                    for (int i = 0; i < shader.m_Dependencies.Length; i++)
                    {
                        AddPPtr(shader.m_Dependencies[i], LabelDependenciesTemplate, i, ExpectedTargetKind.Shader);
                    }
                }
                if (shader.m_NonModifiableTextures != null)
                {
                    for (int i = 0; i < shader.m_NonModifiableTextures.Length; i++)
                    {
                        var kvp = shader.m_NonModifiableTextures[i];
                        if (string.IsNullOrWhiteSpace(kvp.Key))
                        {
                            AddPPtr(kvp.Value, LabelNonModifiableTexturesTemplate, i, ExpectedTargetKind.Texture);
                        }
                        else
                        {
                            AddPPtr(kvp.Value, $"m_NonModifiableTextures[{kvp.Key}]", -1, ExpectedTargetKind.Texture);
                        }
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
                        -1,
                        ExpectedTargetKind.SpriteAtlas,
                        rawFlags: isReciprocalAtlas ? RawFlagStructuralBackLink : (byte)0);
                }

                if (sprite.m_RD != null)
                {
                    AddPPtr(sprite.m_RD.texture, "m_RD.texture", -1, ExpectedTargetKind.Texture2D);
                    AddPPtr(sprite.m_RD.alphaTexture, "m_RD.alphaTexture", -1, ExpectedTargetKind.Texture2D);
                    if (sprite.m_RD.secondaryTextures != null)
                    {
                        for (int i = 0; i < sprite.m_RD.secondaryTextures.Length; i++)
                        {
                            var sec = sprite.m_RD.secondaryTextures[i];
                            if (sec != null)
                            {
                                if (string.IsNullOrWhiteSpace(sec.name))
                                {
                                    AddPPtr(sec.texture, LabelSecondaryTexturesTemplate, i, ExpectedTargetKind.Texture2D);
                                }
                                else
                                {
                                    AddPPtr(sec.texture, $"m_RD.secondaryTextures[{sec.name}]", -1, ExpectedTargetKind.Texture2D);
                                }
                            }
                        }
                    }
                }

                if (sprite.m_ScriptableObjects != null)
                {
                    for (int i = 0; i < sprite.m_ScriptableObjects.Length; i++)
                    {
                        AddPPtr(sprite.m_ScriptableObjects[i], LabelScriptableObjectsTemplate, i, ExpectedTargetKind.MonoBehaviour);
                    }
                }
                break;

            case SpriteAtlas spriteAtlas:
                if (spriteAtlas.m_PackedSprites != null)
                {
                    for (int i = 0; i < spriteAtlas.m_PackedSprites.Length; i++)
                    {
                        AddPPtr(spriteAtlas.m_PackedSprites[i], LabelPackedSpritesTemplate, i, ExpectedTargetKind.Sprite);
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
                            AddPPtr(tex, LabelRenderDataMapTextureTemplate, idx, ExpectedTargetKind.Texture2D);
                        }

                        if (data.alphaTexture is { IsNull: false } alphaTex
                            && seenAtlasTextures.Add((alphaTex.m_FileID, alphaTex.m_PathID, "alphaTexture")))
                        {
                            AddPPtr(alphaTex, LabelRenderDataMapAlphaTextureTemplate, idx, ExpectedTargetKind.Texture2D);
                        }

                        if (data.secondaryTextures != null)
                        {
                            for (int s = 0; s < data.secondaryTextures.Length; s++)
                            {
                                var sec = data.secondaryTextures[s];
                                if (sec?.texture is { IsNull: false } secTex
                                    && seenAtlasTextures.Add((secTex.m_FileID, secTex.m_PathID, $"sec:{sec.name}")))
                                {
                                    AddPPtr(secTex, $"m_RenderDataMap[{idx}].secondaryTextures[{s}]", -1, ExpectedTargetKind.Texture2D);
                                }
                            }
                        }

                        idx++;
                    }
                }
                break;

            case Animator animator:
                AddPPtr(animator.m_Avatar, "m_Avatar", -1, ExpectedTargetKind.Avatar);
                AddPPtr(animator.m_Controller, "m_Controller", -1, ExpectedTargetKind.RuntimeAnimatorController);
                break;

            case AnimatorController animatorController:
                if (animatorController.m_AnimationClips != null)
                {
                    for (int i = 0; i < animatorController.m_AnimationClips.Length; i++)
                    {
                        AddPPtr(animatorController.m_AnimationClips[i], LabelAnimationClipsTemplate, i, ExpectedTargetKind.AnimationClip);
                    }
                }
                if (animatorController.m_StateMachineBehaviours != null)
                {
                    for (int i = 0; i < animatorController.m_StateMachineBehaviours.Length; i++)
                    {
                        AddPPtr(animatorController.m_StateMachineBehaviours[i], LabelStateMachineBehavioursTemplate, i, ExpectedTargetKind.MonoBehaviour);
                    }
                }
                break;

            case AnimatorOverrideController overrideController:
                AddPPtr(overrideController.m_Controller, "m_Controller", -1, ExpectedTargetKind.RuntimeAnimatorController);
                if (overrideController.m_Clips != null)
                {
                    for (int i = 0; i < overrideController.m_Clips.Length; i++)
                    {
                        var pair = overrideController.m_Clips[i];
                        if (pair != null)
                        {
                            AddPPtr(pair.m_OriginalClip, LabelClipsOriginalTemplate, i, ExpectedTargetKind.AnimationClip);
                            AddPPtr(pair.m_OverrideClip, LabelClipsOverrideTemplate, i, ExpectedTargetKind.AnimationClip);
                        }
                    }
                }
                break;

            case Animation animation:
                if (animation.m_Animations != null)
                {
                    for (int i = 0; i < animation.m_Animations.Length; i++)
                    {
                        AddPPtr(animation.m_Animations[i], LabelAnimationsTemplate, i, ExpectedTargetKind.AnimationClip);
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
                            AddPPtr(pptr, LabelPPtrCurveMappingTemplate, i, ExpectedTargetKind.AnyObject);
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
                            AddPPtr(scriptPtr, LabelGenericBindingsScriptTemplate, i, ExpectedTargetKind.MonoScript);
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
                            AddPPtr(curve.script, LabelPPtrCurvesScriptTemplate, i, ExpectedTargetKind.MonoScript);
                        }
                        if (curve?.curve != null)
                        {
                            for (int k = 0; k < curve.curve.Length; k++)
                            {
                                var valPtr = curve.curve[k]?.value;
                                if (valPtr != null && !valPtr.IsNull && clipSeenTargets.Add((valPtr.m_FileID, valPtr.m_PathID)))
                                {
                                    AddPPtr(valPtr, $"m_PPtrCurves[{i}].curve[{k}]", -1, ExpectedTargetKind.AnyObject);
                                }
                            }
                        }
                    }
                }
                break;

            case MonoBehaviour monoBehaviour:
                AddPPtr(monoBehaviour.m_Script, "m_Script", -1, ExpectedTargetKind.MonoScript);
                runTypeTreeScan = true;
                break;

            case Terrain terrain:
                AddPPtr(terrain.m_TerrainData, "m_TerrainData", -1, ExpectedTargetKind.TerrainData);
                AddPPtr(terrain.m_MaterialTemplate, "m_MaterialTemplate", -1, ExpectedTargetKind.Material);
                break;

            case TerrainData terrainData:
                if (terrainData.m_SplatDatabase != null)
                {
                    for (int i = 0; i < terrainData.m_SplatDatabase.m_TerrainLayers.Count; i++)
                    {
                        AddPPtr(terrainData.m_SplatDatabase.m_TerrainLayers[i], LabelTerrainLayersTemplate, i, ExpectedTargetKind.TerrainLayer);
                    }
                    for (int i = 0; i < terrainData.m_SplatDatabase.m_AlphaTextures.Count; i++)
                    {
                        AddPPtr(terrainData.m_SplatDatabase.m_AlphaTextures[i], LabelAlphaTexturesTemplate, i, ExpectedTargetKind.Texture2D);
                    }
                    for (int i = 0; i < terrainData.m_SplatDatabase.m_Splats.Count; i++)
                    {
                        var splat = terrainData.m_SplatDatabase.m_Splats[i];
                        if (splat != null)
                        {
                            AddPPtr(splat.texture, LabelSplatsTextureTemplate, i, ExpectedTargetKind.Texture2D);
                            AddPPtr(splat.normalMap, LabelSplatsNormalMapTemplate, i, ExpectedTargetKind.Texture2D);
                        }
                    }
                }
                break;

            case TerrainLayer terrainLayer:
                AddPPtr(terrainLayer.m_DiffuseTexture, "m_DiffuseTexture", -1, ExpectedTargetKind.Texture2D);
                AddPPtr(terrainLayer.m_NormalMapTexture, "m_NormalMapTexture", -1, ExpectedTargetKind.Texture2D);
                AddPPtr(terrainLayer.m_MaskMapTexture, "m_MaskMapTexture", -1, ExpectedTargetKind.Texture2D);
                break;

            case Font font:
                AddPPtr(font.m_DefaultMaterial, "m_DefaultMaterial", -1, ExpectedTargetKind.Material);
                AddPPtr(font.m_Texture, "m_Texture", -1, ExpectedTargetKind.Texture);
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
                            AddPPtr(lod.renderers[r], $"m_LODs[{i}].renderers[{r}]", -1, ExpectedTargetKind.Renderer);
                        }
                    }
                }
                break;

            case VideoPlayer videoPlayer:
                AddPPtr(videoPlayer.m_VideoClip, "m_VideoClip", -1, ExpectedTargetKind.VideoClip);
                break;

            case Light light:
                AddPPtr(light.m_Cookie, "m_Cookie", -1, ExpectedTargetKind.Texture);
                break;

            case ReflectionProbe reflectionProbe:
                AddPPtr(reflectionProbe.m_BakedTexture, "m_BakedTexture", -1, ExpectedTargetKind.Texture);
                AddPPtr(reflectionProbe.m_CustomBakedTexture, "m_CustomBakedTexture", -1, ExpectedTargetKind.Texture);
                break;

            case LightmapSettings lightmapSettings:
                AddPPtr(lightmapSettings.m_LightProbes, "m_LightProbes", -1, ExpectedTargetKind.LightProbes);
                if (lightmapSettings.m_Lightmaps != null)
                {
                    for (int i = 0; i < lightmapSettings.m_Lightmaps.Length; i++)
                    {
                        var lm = lightmapSettings.m_Lightmaps[i];
                        if (lm != null)
                        {
                            AddPPtr(lm.m_Lightmap, LabelLightmapsLightmapTemplate, i, ExpectedTargetKind.Texture2D);
                            AddPPtr(lm.m_DirLightmap, LabelLightmapsDirLightmapTemplate, i, ExpectedTargetKind.Texture2D);
                            AddPPtr(lm.m_ShadowMask, LabelLightmapsShadowMaskTemplate, i, ExpectedTargetKind.Texture2D);
                        }
                    }
                }
                break;

            case RenderSettings renderSettings:
                AddPPtr(renderSettings.m_SkyboxMaterial, "m_SkyboxMaterial", -1, ExpectedTargetKind.Material);
                AddPPtr(renderSettings.m_HaloTexture, "m_HaloTexture", -1, ExpectedTargetKind.Texture);
                AddPPtr(renderSettings.m_SpotCookie, "m_SpotCookie", -1, ExpectedTargetKind.Texture);
                AddPPtr(renderSettings.m_CustomReflection, "m_CustomReflection", -1, ExpectedTargetKind.Texture);
                AddPPtr(renderSettings.m_GeneratedSkyboxReflection, "m_GeneratedSkyboxReflection", -1, ExpectedTargetKind.Texture);
                AddPPtr(renderSettings.m_Sun, "m_Sun", -1, ExpectedTargetKind.Light);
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
                runTypeTreeScan = true;
                break;
        }

        if (runTypeTreeScan && _options.IncludeTypeTreeReferences)
        {
            ExtractTypeTreePPtrReferences(file, staged, obj, sourceLocalIndex, schemaCache, emittedKeys, reusableRefExtNameIds);
        }
    }

    private void AddRawReference(
        SerializedFile file,
        StagedFileExtraction staged,
        int sourceLocalIndex,
        int fileId,
        long pathId,
        int labelId,
        int labelSlotIndex,
        ExpectedTargetKind expectedKind,
        ClassIDType? exactExpectedType,
        CompactEvidenceKind localEvidenceKind,
        byte rawFlags,
        HashSet<(int FileId, long PathId, int LabelId, int LabelSlotIndex)> emittedKeys,
        HashSet<int>? refExtNameIds)
    {
        if (pathId == 0 || fileId < 0)
        {
            return;
        }

        if (!emittedKeys.Add((fileId, pathId, labelId, labelSlotIndex)))
        {
            return;
        }

        if (fileId == 0)
        {
            staged.RawIntraFileRefs.Add(new StagedIntraFileRef(
                sourceLocalIndex,
                pathId,
                labelId,
                labelSlotIndex,
                (byte)expectedKind,
                exactExpectedType.HasValue ? (int)exactExpectedType.Value : 0,
                (byte)localEvidenceKind,
                rawFlags));
            return;
        }

        ExtractExternalStrings(file, fileId, out int extFileId, out int extPathId, out int extStandaloneId, out bool outOfRange);
        if (outOfRange)
        {
            rawFlags |= RawFlagExternalOutOfRange;
        }

        staged.RawCrossFileRefs.Add(new StagedCrossFileRef(
            sourceLocalIndex,
            fileId,
            pathId,
            labelId,
            labelSlotIndex,
            extFileId,
            extPathId,
            extStandaloneId,
            (byte)expectedKind,
            exactExpectedType.HasValue ? (int)exactExpectedType.Value : 0,
            rawFlags));

        if (refExtNameIds != null)
        {
            if (extFileId >= 0)
            {
                string extBase = ExtractFileName(_externalTable.GetString(extFileId));
                if (!string.IsNullOrWhiteSpace(extBase))
                {
                    refExtNameIds.Add(_externalTable.GetOrAdd(extBase));
                }
            }
            if (extPathId >= 0)
            {
                string pathBase = ExtractFileName(_externalTable.GetString(extPathId));
                if (!string.IsNullOrWhiteSpace(pathBase))
                {
                    refExtNameIds.Add(_externalTable.GetOrAdd(pathBase));
                }
            }
        }
    }

    private void ExtractExternalStrings(
        SerializedFile file,
        int fileId,
        out int extFileNameId,
        out int extPathNameId,
        out int extStandalonePathId,
        out bool externalOutOfRange)
    {
        extFileNameId = -1;
        extPathNameId = -1;
        extStandalonePathId = -1;
        externalOutOfRange = false;

        if (fileId <= 0)
        {
            return;
        }

        if (file.m_Externals != null && fileId - 1 < file.m_Externals.Count)
        {
            var ext = file.m_Externals[fileId - 1];
            string pathName = ext.pathName ?? string.Empty;
            string fileName = !string.IsNullOrWhiteSpace(ext.fileName)
                ? ext.fileName
                : ExtractFileName(pathName);
            string? standalone = file.GetStandaloneExternalPath(ext);

            if (!string.IsNullOrEmpty(fileName))
            {
                extFileNameId = _externalTable.GetOrAdd(fileName);
            }
            if (!string.IsNullOrEmpty(pathName))
            {
                extPathNameId = _externalTable.GetOrAdd(pathName);
            }
            if (!string.IsNullOrWhiteSpace(standalone))
            {
                extStandalonePathId = _externalTable.GetOrAdd(NormalizePathForComparison(standalone));
            }
        }
        else
        {
            externalOutOfRange = true;
        }
    }

    private void ExtractTypeTreePPtrReferences(
        SerializedFile file,
        StagedFileExtraction staged,
        Object obj,
        int sourceLocalIndex,
        Dictionary<SerializedType, TypeTreeSchemaNode> schemaCache,
        HashSet<(int FileId, long PathId, int LabelId, int LabelSlotIndex)> emittedKeys,
        HashSet<int>? refExtNameIds)
    {
        var serializedType = obj.serializedType;
        var nodes = serializedType?.m_Type?.m_Nodes;
        if (nodes == null || nodes.Count == 0)
        {
            return;
        }

        TypeTreeSchemaNode schemaRoot;
        if (serializedType != null && schemaCache.TryGetValue(serializedType, out var cachedSchema))
        {
            if (!cachedSchema.MayContainPPtr)
            {
                return;
            }
            schemaRoot = cachedSchema;
        }
        else
        {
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
                if (serializedType != null)
                {
                    schemaCache[serializedType] = new TypeTreeSchemaNode();
                }
                return;
            }

            schemaRoot = BuildTypeTreeSchema(nodes);
            if (serializedType != null)
            {
                schemaCache[serializedType] = schemaRoot;
            }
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

        var stack = new Stack<TypeTreeWalkFrame>();
        stack.Push(new TypeTreeWalkFrame(dict, schemaRoot, string.Empty, 0));

        while (stack.Count > 0)
        {
            var frame = stack.Pop();
            object? value = frame.Value;
            if (value == null)
            {
                continue;
            }

            if (value is IDictionary currentDict)
            {
                if (TryReadPPtrDictionary(currentDict, out int fileId, out long pathId))
                {
                    if (pathId != 0 && fileId >= 0)
                    {
                        string label = string.IsNullOrEmpty(frame.Path) ? "PPtr" : frame.Path;
                        if (!TypeTreeSkipFieldNames.Contains(label))
                        {
                            var (expectedKind, exactType) = ParsePPtrExpectedType(frame.Schema?.PPtrTargetTypeName);
                            SplitTrailingIndexLabel(label, out string templateOrLabel, out int slotIndex);
                            AddRawReference(
                                file,
                                staged,
                                sourceLocalIndex,
                                fileId,
                                pathId,
                                _labelTable.GetOrAdd(templateOrLabel),
                                slotIndex,
                                expectedKind,
                                exactType,
                                CompactEvidenceKind.TypeTreeReference,
                                rawFlags: 0,
                                emittedKeys,
                                refExtNameIds);
                        }
                    }

                    continue;
                }

                if (frame.Schema != null && !frame.Schema.MayContainPPtr)
                {
                    continue;
                }

                var pending = new List<TypeTreeWalkFrame>(currentDict.Count);
                foreach (DictionaryEntry entry in currentDict)
                {
                    string keyName = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                    if (frame.Depth == 0 && TypeTreeSkipFieldNames.Contains(keyName))
                    {
                        continue;
                    }

                    TypeTreeSchemaNode? childSchema = null;
                    frame.Schema?.Children.TryGetValue(keyName, out childSchema);
                    if (childSchema != null && !childSchema.MayContainPPtr)
                    {
                        continue;
                    }

                    if (entry.Value is IDictionary or (IList and not byte[]))
                    {
                        string nextPath = string.IsNullOrEmpty(frame.Path) ? keyName : $"{frame.Path}.{keyName}";
                        pending.Add(new TypeTreeWalkFrame(entry.Value, childSchema, nextPath, frame.Depth + 1));
                    }
                }

                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    stack.Push(pending[i]);
                }

                continue;
            }

            if (value is IList list && value is not byte[])
            {
                if (frame.Schema != null && !frame.Schema.MayContainPPtr)
                {
                    continue;
                }

                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var item = list[i];
                    if (item is KeyValuePair<object, object> mapPair)
                    {
                        string keyLabel = FormatMapKey(mapPair.Key, i);
                        if (frame.Schema?.MapValueSchema == null || frame.Schema.MapValueSchema.MayContainPPtr)
                        {
                            if (mapPair.Value is IDictionary or (IList and not byte[]))
                            {
                                stack.Push(new TypeTreeWalkFrame(mapPair.Value, frame.Schema?.MapValueSchema, $"{frame.Path}[{keyLabel}]", frame.Depth + 1));
                            }
                        }
                        if (frame.Schema?.MapKeySchema == null || frame.Schema.MapKeySchema.MayContainPPtr)
                        {
                            if (mapPair.Key is IDictionary or (IList and not byte[]))
                            {
                                stack.Push(new TypeTreeWalkFrame(mapPair.Key, frame.Schema?.MapKeySchema, $"{frame.Path}[{keyLabel}].Key", frame.Depth + 1));
                            }
                        }
                    }
                    else if (item is IDictionary or (IList and not byte[]))
                    {
                        if (frame.Schema?.ArrayElementSchema == null || frame.Schema.ArrayElementSchema.MayContainPPtr)
                        {
                            stack.Push(new TypeTreeWalkFrame(item, frame.Schema?.ArrayElementSchema, $"{frame.Path}[{i}]", frame.Depth + 1));
                        }
                    }
                }
            }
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

        var buildStack = new Stack<TypeTreeBuildFrame>();
        var created = new List<(TypeTreeSchemaNode Node, TypeTreeSchemaNode Parent)>();
        buildStack.Push(new TypeTreeBuildFrame(1, nodes.Count, root, SchemaAttachKind.ChildrenRange));

        while (buildStack.Count > 0)
        {
            var frame = buildStack.Pop();
            if (frame.AttachKind == SchemaAttachKind.ChildrenRange)
            {
                for (int i = frame.StartIndex; i < frame.EndIndex; i++)
                {
                    var node = nodes[i];
                    int childEnd = nextSibling[i];
                    var schemaNode = new TypeTreeSchemaNode();
                    created.Add((schemaNode, frame.Owner));

                    if (!string.IsNullOrEmpty(node.m_Name) && !frame.Owner.Children.ContainsKey(node.m_Name))
                    {
                        frame.Owner.Children[node.m_Name] = schemaNode;
                    }

                    PushSchemaNodeChildren(nodes, nextSibling, i, childEnd, schemaNode, allowBareArray: true, buildStack);
                    i = childEnd - 1;
                }
            }
            else
            {
                int index = frame.StartIndex;
                if (index >= nodes.Count)
                {
                    continue;
                }

                int childEnd = frame.EndIndex;
                var schemaNode = new TypeTreeSchemaNode();
                created.Add((schemaNode, frame.Owner));

                switch (frame.AttachKind)
                {
                    case SchemaAttachKind.MapKey:
                        frame.Owner.MapKeySchema = schemaNode;
                        break;
                    case SchemaAttachKind.MapValue:
                        frame.Owner.MapValueSchema = schemaNode;
                        break;
                    case SchemaAttachKind.ArrayElement:
                        frame.Owner.ArrayElementSchema = schemaNode;
                        break;
                }

                PushSchemaNodeChildren(nodes, nextSibling, index, childEnd, schemaNode, allowBareArray: false, buildStack);
            }
        }

        for (int i = created.Count - 1; i >= 0; i--)
        {
            if (created[i].Node.MayContainPPtr)
            {
                created[i].Parent.MayContainPPtr = true;
            }
        }

        return root;
    }

    private static void PushSchemaNodeChildren(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int index,
        int childEnd,
        TypeTreeSchemaNode schemaNode,
        bool allowBareArray,
        Stack<TypeTreeBuildFrame> buildStack)
    {
        var node = nodes[index];
        if (node.m_Type.StartsWith("PPtr<", StringComparison.Ordinal) && node.m_Type.EndsWith('>'))
        {
            schemaNode.PPtrTargetTypeName = node.m_Type.Substring(5, node.m_Type.Length - 6).TrimStart('$');
            schemaNode.MayContainPPtr = true;
        }
        else if (string.Equals(node.m_Type, "ManagedReferencesRegistry", StringComparison.Ordinal))
        {
            schemaNode.MayContainPPtr = true;
        }
        else if (string.Equals(node.m_Type, "map", StringComparison.Ordinal))
        {
            int firstIndex = index + 4;
            int secondIndex = firstIndex < childEnd && firstIndex < nodes.Count ? nextSibling[firstIndex] : childEnd;
            if (secondIndex < childEnd && secondIndex < nodes.Count)
            {
                buildStack.Push(new TypeTreeBuildFrame(secondIndex, nextSibling[secondIndex], schemaNode, SchemaAttachKind.MapValue));
            }
            if (firstIndex < childEnd && firstIndex < nodes.Count)
            {
                buildStack.Push(new TypeTreeBuildFrame(firstIndex, nextSibling[firstIndex], schemaNode, SchemaAttachKind.MapKey));
            }
        }
        else if (index + 1 < childEnd && index + 1 < nodes.Count && string.Equals(nodes[index + 1].m_Type, "Array", StringComparison.Ordinal))
        {
            int arrayEnd = nextSibling[index + 1];
            int dataIndex = index + 3;
            if (dataIndex < arrayEnd && dataIndex < nodes.Count)
            {
                buildStack.Push(new TypeTreeBuildFrame(dataIndex, nextSibling[dataIndex], schemaNode, SchemaAttachKind.ArrayElement));
            }
        }
        else if (allowBareArray && string.Equals(node.m_Type, "Array", StringComparison.Ordinal))
        {
            int dataIndex = index + 2;
            if (dataIndex < childEnd && dataIndex < nodes.Count)
            {
                buildStack.Push(new TypeTreeBuildFrame(dataIndex, nextSibling[dataIndex], schemaNode, SchemaAttachKind.ArrayElement));
            }
        }
        else if (index + 1 < childEnd)
        {
            buildStack.Push(new TypeTreeBuildFrame(index + 1, childEnd, schemaNode, SchemaAttachKind.ChildrenRange));
        }
    }

    private static void SplitTrailingIndexLabel(string label, out string templateOrLabel, out int slotIndex)
    {
        if (label.Length >= 4 && label[^1] == ']')
        {
            int open = label.LastIndexOf('[');
            if (open > 0 && open < label.Length - 2 && label.IndexOf('[') == open)
            {
                ReadOnlySpan<char> indexSpan = label.AsSpan(open + 1, label.Length - open - 2);
                if ((indexSpan.Length == 1 || indexSpan[0] != '0')
                    && int.TryParse(indexSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
                {
                    templateOrLabel = string.Concat(label.AsSpan(0, open + 1), "{0}]");
                    slotIndex = parsed;
                    return;
                }
            }
        }

        templateOrLabel = label;
        slotIndex = -1;
    }

    private string FormatRelationLabel(int labelId, int slotIndex)
    {
        string template = _labelTable.GetString(labelId);
        if (slotIndex < 0)
        {
            return template;
        }

        int marker = template.IndexOf("{0}", StringComparison.Ordinal);
        if (marker < 0)
        {
            return template;
        }

        return string.Concat(
            template.AsSpan(0, marker),
            slotIndex.ToString(CultureInfo.InvariantCulture),
            template.AsSpan(marker + 3));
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

    private void RegisterFileRecord(FileGraphRecord record)
    {
        _fileRecords[record.FileScopeKey] = record;
        _fileRecordsByScopeId[record.ScopeId] = record;

        if (!string.IsNullOrEmpty(record.CanonicalOriginalPath))
        {
            AddUniqueToFileBucket(_fileIdsByCanonicalOriginalPath, record.CanonicalOriginalPath, record.ScopeId);
        }

        IndexFilePathSuffixes(record.ScopeId, record.RelativeFilePath);
        IndexFilePathSuffixes(record.ScopeId, record.OriginalPath);

        AddFileBasename(record.ScopeId, ExtractFileName(record.FileName));
        AddFileBasename(record.ScopeId, ExtractFileName(record.OriginalPath));
        AddFileBasename(record.ScopeId, ExtractFileName(record.FullName));
    }

    private void UnregisterFileRecord(FileGraphRecord record)
    {
        _fileRecords.Remove(record.FileScopeKey);
        _fileRecordsByScopeId.Remove(record.ScopeId);

        if (!string.IsNullOrEmpty(record.CanonicalOriginalPath))
        {
            RemoveFromFileBucket(_fileIdsByCanonicalOriginalPath, record.CanonicalOriginalPath, record.ScopeId);
        }

        UnindexFilePathSuffixes(record.ScopeId, record.RelativeFilePath);
        UnindexFilePathSuffixes(record.ScopeId, record.OriginalPath);

        RemoveFileBasename(record.ScopeId, ExtractFileName(record.FileName));
        RemoveFileBasename(record.ScopeId, ExtractFileName(record.OriginalPath));
        RemoveFileBasename(record.ScopeId, ExtractFileName(record.FullName));
    }

    private void IndexFilePathSuffixes(int scopeId, string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }

        string normalized = rawPath.Replace('\\', '/').Trim().TrimStart('/');
        if (normalized.Length == 0)
        {
            return;
        }

        AddUniqueToFileBucket(_fileIdsByPathSuffix, normalized, scopeId);
        int slash = normalized.IndexOf('/');
        while (slash >= 0 && slash + 1 < normalized.Length)
        {
            AddUniqueToFileBucket(_fileIdsByPathSuffix, normalized.Substring(slash + 1), scopeId);
            slash = normalized.IndexOf('/', slash + 1);
        }
    }

    private void UnindexFilePathSuffixes(int scopeId, string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }

        string normalized = rawPath.Replace('\\', '/').Trim().TrimStart('/');
        if (normalized.Length == 0)
        {
            return;
        }

        RemoveFromFileBucket(_fileIdsByPathSuffix, normalized, scopeId);
        int slash = normalized.IndexOf('/');
        while (slash >= 0 && slash + 1 < normalized.Length)
        {
            RemoveFromFileBucket(_fileIdsByPathSuffix, normalized.Substring(slash + 1), scopeId);
            slash = normalized.IndexOf('/', slash + 1);
        }
    }

    private void AddFileBasename(int scopeId, string baseName)
    {
        if (!string.IsNullOrWhiteSpace(baseName))
        {
            AddUniqueToFileBucket(_fileIdsByBasename, baseName, scopeId);
        }
    }

    private void RemoveFileBasename(int scopeId, string baseName)
    {
        if (!string.IsNullOrWhiteSpace(baseName))
        {
            RemoveFromFileBucket(_fileIdsByBasename, baseName, scopeId);
        }
    }

    private static void AddUniqueToFileBucket(Dictionary<string, List<int>> map, string key, int scopeId)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<int>(1) { scopeId };
            map[key] = list;
            return;
        }

        if (!list.Contains(scopeId))
        {
            list.Add(scopeId);
        }
    }

    private static void RemoveFromFileBucket(Dictionary<string, List<int>> map, string key, int scopeId)
    {
        if (!map.TryGetValue(key, out var list))
        {
            return;
        }

        list.Remove(scopeId);
        if (list.Count == 0)
        {
            map.Remove(key);
        }
    }

    private void CollectFileMatchNameIds(FileGraphRecord record, HashSet<int> targetIds, bool registerIfMissing)
    {
        AddMatchNameId(ExtractFileName(record.FileName), targetIds, registerIfMissing);
        AddMatchNameId(ExtractFileName(record.OriginalPath), targetIds, registerIfMissing);
        AddMatchNameId(ExtractFileName(record.FullName), targetIds, registerIfMissing);
        AddMatchNameId(ExtractFileName(record.RelativeFilePath), targetIds, registerIfMissing);
    }

    private void AddMatchNameId(string name, HashSet<int> targetIds, bool registerIfMissing)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (registerIfMissing)
        {
            targetIds.Add(_externalTable.GetOrAdd(name));
        }
        else if (_externalTable.TryGetId(name, out int id))
        {
            targetIds.Add(id);
        }
    }

    private bool NeedsCrossFileReresolution(
        FileGraphRecord record,
        HashSet<int> changedScopeIds,
        HashSet<int> affectedExternalNameIds)
    {
        if (record.RawCrossFileRefs.Length == 0)
        {
            return false;
        }

        if (affectedExternalNameIds.Count > 0)
        {
            for (int i = 0; i < record.ReferencedExternalNameIds.Length; i++)
            {
                if (affectedExternalNameIds.Contains(record.ReferencedExternalNameIds[i]))
                {
                    return true;
                }
            }
        }

        int crossPartition = PartitionFileBase + (record.ScopeId << 1) + 1;
        int end = record.NodeStart + record.NodeCount;
        for (int nodeId = record.NodeStart; nodeId < end; nodeId++)
        {
            var outgoing = _compactGraph.GetOutgoingEdgeIds(nodeId);
            for (int i = 0; i < outgoing.Length; i++)
            {
                int edgeId = outgoing[i];
                if (_compactGraph.GetEdgePartition(edgeId) != crossPartition)
                {
                    continue;
                }

                ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(edgeId);
                if (edge.TargetNode >= 0 && changedScopeIds.Contains(_nodeTable.GetScopeId(edge.TargetNode)))
                {
                    return true;
                }

                if (edge.HasAmbiguousCandidates)
                {
                    var candidates = _compactGraph.GetAmbiguousCandidateNodes(edge.AuxIndex);
                    for (int c = 0; c < candidates.Length; c++)
                    {
                        if (changedScopeIds.Contains(_nodeTable.GetScopeId(candidates[c])))
                        {
                            return true;
                        }
                    }
                }

                if (affectedExternalNameIds.Count > 0)
                {
                    int extNameId = GetEdgeExternalNameId(edgeId);
                    if (extNameId >= 0)
                    {
                        string extBase = ExtractFileName(_externalTable.GetString(extNameId));
                        if (!string.IsNullOrWhiteSpace(extBase)
                            && _externalTable.TryGetId(extBase, out int extBaseId)
                            && affectedExternalNameIds.Contains(extBaseId))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    private void ResolveIntraFileEdgesInto(
        FileGraphRecord record,
        List<StagedIntraFileRef> rawRefs,
        int[] localIndexToNodeId,
        int partitionId,
        EdgeStagingBuffer stage)
    {
        for (int i = 0; i < rawRefs.Count; i++)
        {
            var raw = rawRefs[i];
            int sourceNode = localIndexToNodeId[raw.SourceLocalIndex];
            var evidence = (CompactEvidenceKind)raw.EvidenceKind;
            var edgeFlags = ToCompactEdgeFlags(raw.Flags);

            if (!_nodeTable.TryGetNodeId(record.ScopeId, raw.TargetPathId, out int targetNode))
            {
                stage.AddWithAux(
                    new CompactEdgeRecord(sourceNode, -1, raw.LabelId, evidence, CompactResolutionStatus.Missing, raw.LabelSlotIndex, -1, edgeFlags | CompactEdgeFlags.HasAuxData),
                    new EdgeAuxRecord(raw.TargetPathId, -1, -1, 0, EdgeReasonCode.IntraMissingPathId, raw.ExpectedKind),
                    partitionId);
                continue;
            }

            if (targetNode == sourceNode)
            {
                stage.AddWithAux(
                    new CompactEdgeRecord(sourceNode, targetNode, raw.LabelId, evidence, CompactResolutionStatus.Circular, raw.LabelSlotIndex, -1, (edgeFlags & ~CompactEdgeFlags.IsStructuralBackLink) | CompactEdgeFlags.HasAuxData),
                    new EdgeAuxRecord(0, -1, -1, 0, EdgeReasonCode.IntraSelfCircular, raw.ExpectedKind),
                    partitionId);
                continue;
            }

            var targetType = (ClassIDType)_nodeTypes[targetNode];
            ClassIDType? exact = raw.ExactExpectedType != 0 ? (ClassIDType)raw.ExactExpectedType : null;
            if (!IsCompatibleTargetType((ExpectedTargetKind)raw.ExpectedKind, exact, targetType))
            {
                stage.AddWithAux(
                    new CompactEdgeRecord(sourceNode, targetNode, raw.LabelId, evidence, CompactResolutionStatus.Incompatible, raw.LabelSlotIndex, -1, (edgeFlags & ~CompactEdgeFlags.IsStructuralBackLink) | CompactEdgeFlags.HasAuxData),
                    new EdgeAuxRecord(0, -1, -1, raw.ExactExpectedType, EdgeReasonCode.IntraIncompatible, raw.ExpectedKind),
                    partitionId);
                continue;
            }

            stage.Add(
                new CompactEdgeRecord(sourceNode, targetNode, raw.LabelId, evidence, CompactResolutionStatus.Resolved, raw.LabelSlotIndex, -1, edgeFlags),
                partitionId);
        }
    }

    private void ResolveCrossFileEdgesInto(
        FileGraphRecord sourceRecord,
        int partitionId,
        EdgeStagingBuffer stage,
        List<int> matchScratch)
    {
        var refs = sourceRecord.RawCrossFileRefs;
        for (int i = 0; i < refs.Length; i++)
        {
            var raw = refs[i];
            var edgeFlags = ToCompactEdgeFlags(raw.Flags);
            const CompactEvidenceKind evidence = CompactEvidenceKind.ExternalFileReference;

            if ((raw.Flags & RawFlagExternalOutOfRange) != 0)
            {
                stage.AddWithAux(
                    new CompactEdgeRecord(raw.SourceNode, -1, raw.LabelId, evidence, CompactResolutionStatus.Missing, raw.LabelSlotIndex, -1, (edgeFlags & ~CompactEdgeFlags.IsStructuralBackLink) | CompactEdgeFlags.HasAuxData),
                    new EdgeAuxRecord(raw.TargetPathId, -1, raw.FileId, 0, EdgeReasonCode.ExternalFileIdOutOfRange, raw.ExpectedKind),
                    partitionId);
                continue;
            }

            int extDisplayId = raw.ExternalFileNameId >= 0 ? raw.ExternalFileNameId : raw.ExternalPathNameId;
            string extFileName = raw.ExternalFileNameId >= 0 ? _externalTable.GetString(raw.ExternalFileNameId) : string.Empty;
            string extPathName = raw.ExternalPathNameId >= 0 ? _externalTable.GetString(raw.ExternalPathNameId) : string.Empty;
            string? extStandalone = raw.ExternalStandalonePathId >= 0 ? _externalTable.GetString(raw.ExternalStandalonePathId) : null;

            FindMatchingExternalFileIds(sourceRecord.ScopeId, extFileName, extPathName, extStandalone, matchScratch);
            if (matchScratch.Count == 0)
            {
                stage.AddWithAux(
                    new CompactEdgeRecord(raw.SourceNode, -1, raw.LabelId, evidence, CompactResolutionStatus.Missing, raw.LabelSlotIndex, -1, (edgeFlags & ~CompactEdgeFlags.IsStructuralBackLink) | CompactEdgeFlags.HasAuxData),
                    new EdgeAuxRecord(raw.TargetPathId, extDisplayId, raw.FileId, raw.ExactExpectedType, EdgeReasonCode.ExternalFileNotLoaded, raw.ExpectedKind),
                    partitionId);
                continue;
            }

            if (matchScratch.Count == 1)
            {
                int targetScopeId = matchScratch[0];
                if (!_nodeTable.TryGetNodeId(targetScopeId, raw.TargetPathId, out int targetNode))
                {
                    stage.AddWithAux(
                        new CompactEdgeRecord(raw.SourceNode, -1, raw.LabelId, evidence, CompactResolutionStatus.Missing, raw.LabelSlotIndex, -1, (edgeFlags & ~CompactEdgeFlags.IsStructuralBackLink) | CompactEdgeFlags.HasAuxData),
                        new EdgeAuxRecord(raw.TargetPathId, extDisplayId, targetScopeId, raw.ExactExpectedType, EdgeReasonCode.ExternalMissingPathId, raw.ExpectedKind),
                        partitionId);
                    continue;
                }

                if (targetNode == raw.SourceNode)
                {
                    stage.AddWithAux(
                        new CompactEdgeRecord(raw.SourceNode, targetNode, raw.LabelId, evidence, CompactResolutionStatus.Circular, raw.LabelSlotIndex, -1, (edgeFlags & ~CompactEdgeFlags.IsStructuralBackLink) | CompactEdgeFlags.HasAuxData),
                        new EdgeAuxRecord(0, extDisplayId, raw.FileId, 0, EdgeReasonCode.ExternalSelfCircular, raw.ExpectedKind),
                        partitionId);
                    continue;
                }

                var targetType = (ClassIDType)_nodeTypes[targetNode];
                ClassIDType? exact = raw.ExactExpectedType != 0 ? (ClassIDType)raw.ExactExpectedType : null;
                if (!IsCompatibleTargetType((ExpectedTargetKind)raw.ExpectedKind, exact, targetType))
                {
                    stage.AddWithAux(
                        new CompactEdgeRecord(raw.SourceNode, targetNode, raw.LabelId, evidence, CompactResolutionStatus.Incompatible, raw.LabelSlotIndex, -1, (edgeFlags & ~CompactEdgeFlags.IsStructuralBackLink) | CompactEdgeFlags.HasAuxData),
                        new EdgeAuxRecord(0, extDisplayId, raw.FileId, raw.ExactExpectedType, EdgeReasonCode.ExternalIncompatible, raw.ExpectedKind),
                        partitionId);
                    continue;
                }

                if (CanPackExternalResolved(raw.FileId, extDisplayId))
                {
                    stage.Add(
                        new CompactEdgeRecord(raw.SourceNode, targetNode, raw.LabelId, evidence, CompactResolutionStatus.Resolved, raw.LabelSlotIndex, PackExternalResolved(raw.FileId, extDisplayId), edgeFlags),
                        partitionId);
                }
                else
                {
                    stage.AddWithAux(
                        new CompactEdgeRecord(raw.SourceNode, targetNode, raw.LabelId, evidence, CompactResolutionStatus.Resolved, raw.LabelSlotIndex, -1, edgeFlags | CompactEdgeFlags.HasAuxData),
                        new EdgeAuxRecord(0, extDisplayId, raw.FileId, 0, EdgeReasonCode.ExternalResolved, raw.ExpectedKind),
                        partitionId);
                }
                continue;
            }

            var candidateList = new List<int>(matchScratch.Count);
            for (int m = 0; m < matchScratch.Count; m++)
            {
                if (_nodeTable.TryGetNodeId(matchScratch[m], raw.TargetPathId, out int candNode))
                {
                    candidateList.Add(candNode);
                }
            }

            if (candidateList.Count == 0)
            {
                stage.AddWithAux(
                    new CompactEdgeRecord(raw.SourceNode, -1, raw.LabelId, evidence, CompactResolutionStatus.Missing, raw.LabelSlotIndex, -1, (edgeFlags & ~CompactEdgeFlags.IsStructuralBackLink) | CompactEdgeFlags.HasAuxData),
                    new EdgeAuxRecord(raw.TargetPathId, extDisplayId, matchScratch.Count, raw.ExactExpectedType, EdgeReasonCode.ExternalAmbiguousNoPathId, raw.ExpectedKind),
                    partitionId);
                continue;
            }

            var scopeKeys = new string[matchScratch.Count];
            for (int m = 0; m < matchScratch.Count; m++)
            {
                scopeKeys[m] = _scopeTable.GetString(matchScratch[m]);
            }
            Array.Sort(scopeKeys, ScopedAssetKey.ScopeComparer);
            int fileListId = _externalTable.GetOrAdd(string.Join(", ", scopeKeys));

            stage.AddAmbiguous(
                new CompactEdgeRecord(raw.SourceNode, -1, raw.LabelId, evidence, CompactResolutionStatus.Ambiguous, raw.LabelSlotIndex, -1, (edgeFlags & ~CompactEdgeFlags.IsStructuralBackLink) | CompactEdgeFlags.HasAmbiguousCandidates),
                candidateList.ToArray(),
                new AmbiguousEdgeMeta(extDisplayId, raw.TargetPathId, matchScratch.Count, IsAddressables: false, fileListId),
                partitionId);
        }
    }

    private void FindMatchingExternalFileIds(
        int sourceScopeId,
        string extFileName,
        string extPathName,
        string? extStandalonePath,
        List<int> results)
    {
        results.Clear();
        string sourcePath = _fileRecordsByScopeId[sourceScopeId].SourcePath;

        void AddScopedMatches(List<int> candidates)
        {
            foreach (int id in candidates)
            {
                if (UnityPlayerScope.MatchesReference(sourcePath, extPathName, _fileRecordsByScopeId[id].SourcePath)
                    && !results.Contains(id))
                    results.Add(id);
            }
        }

        if (!string.IsNullOrWhiteSpace(extStandalonePath))
        {
            string normalizedSibling = NormalizePathForComparison(extStandalonePath);
            if (_fileIdsByCanonicalOriginalPath.TryGetValue(normalizedSibling, out var siblingMatches) && siblingMatches.Count > 0)
            {
                AddScopedMatches(siblingMatches);
                return;
            }
            if (UnityPlayerScope.HasPlayer(sourcePath))
                return;
        }

        string normalizedExtPath = (extPathName ?? string.Empty).Replace('\\', '/').Trim();
        if (normalizedExtPath.Contains('/', StringComparison.Ordinal)
            && !normalizedExtPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
            && !normalizedExtPath.StartsWith("library/", StringComparison.OrdinalIgnoreCase))
        {
            string trimmedExtPath = normalizedExtPath.TrimStart('/');
            if (_fileIdsByPathSuffix.TryGetValue(trimmedExtPath, out var suffixMatches) && suffixMatches.Count > 0)
            {
                AddScopedMatches(suffixMatches);
                return;
            }
        }

        string extName = ExtractFileName(extFileName);
        if (!string.IsNullOrEmpty(extName) && _fileIdsByBasename.TryGetValue(extName, out var nameMatches))
        {
            AddScopedMatches(nameMatches);
        }

        string extPathFile = ExtractFileName(extPathName);
        if (!string.IsNullOrEmpty(extPathFile)
            && !string.Equals(extPathFile, extName, StringComparison.OrdinalIgnoreCase)
            && _fileIdsByBasename.TryGetValue(extPathFile, out var pathNameMatches))
        {
            AddScopedMatches(pathNameMatches);
        }

        if (results.Count > 1)
        {
            bool hasNonSelf = false;
            for (int i = 0; i < results.Count; i++)
            {
                if (results[i] != sourceScopeId)
                {
                    hasNonSelf = true;
                    break;
                }
            }
            if (hasNonSelf)
            {
                results.Remove(sourceScopeId);
            }
        }
    }

    private void FinalizeFromStagedEdges(EdgeStagingBuffer stage, List<int> matchScratch)
    {
        BuildAddressablesEdgesInto(stage);

        MarkCycleClosingEdges(stage);

        DetectTransformFatherCycleEdgesInto(stage, matchScratch);

        if (_options.IncludeHeuristicMatches)
        {
            BuildHeuristicEdgesInto(stage);
        }

        int edgeCount = stage.EdgeCount;
        int nodeCount = _nodeTable.Count;
        int[] order = edgeCount == 0 ? Array.Empty<int>() : new int[edgeCount];
        for (int i = 0; i < edgeCount; i++)
        {
            order[i] = i;
        }

        if (edgeCount > 1)
        {
            Array.Sort(order, (leftIdx, rightIdx) => CompareStagedEdges(stage, leftIdx, rightIdx));
        }

        var builder = new CompactDirectedGraphBuilder(edgeCount, trackPartitions: true);
        var finalAmbigMeta = stage.AmbigMeta.Count == 0 ? Array.Empty<AmbiguousEdgeMeta>() : new AmbiguousEdgeMeta[stage.AmbigMeta.Count];
        int ambigWrite = 0;

        for (int i = 0; i < edgeCount; i++)
        {
            int idx = order[i];
            var edge = stage.Edges[idx];
            int partition = stage.Partitions[idx];

            if (edge.HasAmbiguousCandidates)
            {
                var candidates = stage.AmbigCandidates[edge.AuxIndex];
                finalAmbigMeta[ambigWrite++] = stage.AmbigMeta[edge.AuxIndex];
                builder.AddAmbiguousEdge(edge, candidates, partition);
            }
            else
            {
                builder.AddEdge(in edge, partition);
            }
        }

        _compactGraph = builder.Build(nodeCount);
        _auxRecords = stage.AuxRecords.Count == 0 ? Array.Empty<EdgeAuxRecord>() : stage.AuxRecords.ToArray();
        _ambigMeta = ambigWrite == 0 ? Array.Empty<AmbiguousEdgeMeta>() : (ambigWrite == finalAmbigMeta.Length ? finalAmbigMeta : finalAmbigMeta[..ambigWrite]);

        AssignNodeGroups();

        _nodeTable.TrimExcess();
        _scopeTable.TrimExcess();
        _labelTable.TrimExcess();
        _externalTable.TrimExcess();
        _containerTable.TrimExcess();
        _groupNameTable.TrimExcess();

        Volatile.Write(ref _edgeReasonSnapshot, CreateEdgeReasonSnapshot());

        _nameIndex = null;
        _cachedStrictScc = null;
        _cachedHeuristicScc = null;
    }

    private EdgeReasonSnapshot CreateEdgeReasonSnapshot()
    {
        var previous = Volatile.Read(ref _edgeReasonSnapshot);
        int scopeCount = _scopeTable.Count;
        string?[] relPaths = scopeCount == 0 ? Array.Empty<string?>() : new string?[scopeCount];
        foreach (var kv in _fileRecordsByScopeId)
        {
            if ((uint)kv.Key < (uint)relPaths.Length)
            {
                relPaths[kv.Key] = kv.Value.RelativeFilePath;
            }
        }

        string[] externalNames = previous.ExternalNames.Length == _externalTable.Count
            ? previous.ExternalNames
            : _externalTable.CopyToArray();
        string[] groupNames = previous.GroupNames.Length == _groupNameTable.Count
            ? previous.GroupNames
            : _groupNameTable.CopyToArray();

        return new EdgeReasonSnapshot(
            _compactGraph,
            _auxRecords,
            _ambigMeta,
            _nodeTable,
            _nodeNames,
            _nodeTypes,
            relPaths,
            externalNames,
            groupNames);
    }

    private void BuildAddressablesEdgesInto(EdgeStagingBuffer stage)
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
                AddRecordToBundleLookup(filesByBundleName, bundleName, record);
            }
            string fileName = ExtractFileName(record.FileName);
            if (!string.IsNullOrWhiteSpace(fileName) && !string.Equals(fileName, bundleName, StringComparison.OrdinalIgnoreCase))
            {
                AddRecordToBundleLookup(filesByBundleName, fileName, record);
            }
        }

        static void AddRecordToBundleLookup(Dictionary<string, List<FileGraphRecord>> map, string name, FileGraphRecord rec)
        {
            if (!map.TryGetValue(name, out var list))
            {
                list = new List<FileGraphRecord>(1) { rec };
                map[name] = list;
                return;
            }
            if (!list.Contains(rec))
            {
                list.Add(rec);
            }
        }

        var candidateList = new List<int>();
        for (int i = 0; i < links.Count; i++)
        {
            var link = links[i];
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

            int labelId = _labelTable.GetOrAdd(string.IsNullOrWhiteSpace(link.RelationLabel) ? "AddressablesDependency" : link.RelationLabel);
            int dstNameId = _externalTable.GetOrAdd(dstName);
            filesByBundleName.TryGetValue(dstName, out var targetRecords);
            bool qualified = Path.IsPathFullyQualified(link.SourceBundleFileName);
            string sourceName = qualified
                ? NormalizePathForComparison(link.SourceBundleFileName)
                : link.SourceBundleFileName.Replace('\\', '/');
            bool relative = !qualified && sourceName.Contains('/');
            bool ambiguousSource = !qualified && !relative && sourceRecords.Count > 1
                && sourceRecords.Exists(r => !UnityPlayerScope.IsSamePlayer(sourceRecords[0].SourcePath, r.SourcePath));

            for (int s = 0; s < sourceRecords.Count; s++)
            {
                var source = sourceRecords[s];
                if (qualified && !string.Equals(sourceName, source.CanonicalOriginalPath, ScopedAssetKey.ScopeComparison))
                    continue;
                if (relative && !string.Equals(sourceName, source.RelativeFilePath, ScopedAssetKey.ScopeComparison))
                    continue;

                int srcAnchor = GetRepresentativeBundleNodeId(source);
                if (srcAnchor < 0)
                {
                    continue;
                }
                if (ambiguousSource)
                {
                    stage.AddWithAux(
                        new CompactEdgeRecord(srcAnchor, -1, labelId, CompactEvidenceKind.AddressablesCatalog, CompactResolutionStatus.Ambiguous, -1, -1, CompactEdgeFlags.HasAuxData),
                        new EdgeAuxRecord(0, _externalTable.GetOrAdd(srcName), -1, 0, EdgeReasonCode.AddressablesAmbiguousSource, 0),
                        PartitionAddressables);
                    continue;
                }

                candidateList.Clear();
                if (targetRecords != null)
                {
                    foreach (var target in targetRecords)
                    {
                        if (!UnityPlayerScope.MatchesReference(source.SourcePath, link.TargetBundleFileName, target.SourcePath))
                            continue;
                        int anchor = GetRepresentativeBundleNodeId(target);
                        if (anchor >= 0) candidateList.Add(anchor);
                    }
                }

                if (candidateList.Count == 0)
                {
                    stage.AddWithAux(
                        new CompactEdgeRecord(srcAnchor, -1, labelId, CompactEvidenceKind.AddressablesCatalog, CompactResolutionStatus.Missing, -1, -1, CompactEdgeFlags.HasAuxData),
                        new EdgeAuxRecord(0, dstNameId, -1, 0, EdgeReasonCode.AddressablesMissing, 0),
                        PartitionAddressables);
                }
                else if (candidateList.Count == 1)
                {
                    int dstAnchor = candidateList[0];
                    bool selfLoop = dstAnchor == srcAnchor;
                    stage.AddWithAux(
                        new CompactEdgeRecord(
                            srcAnchor,
                            dstAnchor,
                            labelId,
                            CompactEvidenceKind.AddressablesCatalog,
                            selfLoop ? CompactResolutionStatus.Circular : CompactResolutionStatus.Resolved,
                            -1,
                            -1,
                            CompactEdgeFlags.HasAuxData),
                        new EdgeAuxRecord(0, dstNameId, -1, 0, selfLoop ? EdgeReasonCode.AddressablesSelfCircular : EdgeReasonCode.AddressablesResolved, 0),
                        PartitionAddressables);
                }
                else
                {
                    stage.AddAmbiguous(
                        new CompactEdgeRecord(srcAnchor, -1, labelId, CompactEvidenceKind.AddressablesCatalog, CompactResolutionStatus.Ambiguous, -1, -1, CompactEdgeFlags.HasAmbiguousCandidates),
                        candidateList.ToArray(),
                        new AmbiguousEdgeMeta(dstNameId, 0, candidateList.Count, IsAddressables: true, FileListStringId: -1),
                        PartitionAddressables);
                }
            }
        }
    }

    private int GetRepresentativeBundleNodeId(FileGraphRecord record)
    {
        if (record.NodeCount == 0)
        {
            return -1;
        }

        int start = record.NodeStart;
        int end = start + record.NodeCount;
        int bestNode = -1;
        for (int nodeId = start; nodeId < end; nodeId++)
        {
            if ((ClassIDType)_nodeTypes[nodeId] == ClassIDType.AssetBundle)
            {
                return nodeId;
            }

            if (bestNode < 0 || CompareNodeIdsByKey(nodeId, bestNode) < 0)
            {
                bestNode = nodeId;
            }
        }

        return bestNode;
    }

    private void MarkCycleClosingEdges(EdgeStagingBuffer stage)
    {
        int nodeCount = _nodeTable.Count;
        int edgeCount = stage.EdgeCount;
        if (nodeCount == 0 || edgeCount == 0)
        {
            return;
        }

        int[]? offsets = null;
        int[]? cursor = null;
        int[]? adjEdges = null;
        byte[]? state = null;
        int[]? nodeStack = null;
        int[]? edgeCursorStack = null;
        int[]? sortedNodes = null;

        try
        {
            offsets = ArrayPool<int>.Shared.Rent(nodeCount + 1);
            Array.Clear(offsets, 0, nodeCount + 1);

            int eligibleCount = 0;
            for (int i = 0; i < edgeCount; i++)
            {
                var edge = stage.Edges[i];
                if (edge.IsStructuralBackLink
                    || edge.ResolutionStatus != CompactResolutionStatus.Resolved
                    || edge.TargetNode < 0
                    || edge.IsHeuristic)
                {
                    continue;
                }

                offsets[edge.SourceNode + 1]++;
                eligibleCount++;
            }

            if (eligibleCount == 0)
            {
                return;
            }

            for (int n = 0; n < nodeCount; n++)
            {
                offsets[n + 1] += offsets[n];
            }

            cursor = ArrayPool<int>.Shared.Rent(nodeCount);
            Array.Copy(offsets, 0, cursor, 0, nodeCount);
            adjEdges = ArrayPool<int>.Shared.Rent(eligibleCount);

            for (int i = 0; i < edgeCount; i++)
            {
                var edge = stage.Edges[i];
                if (edge.IsStructuralBackLink
                    || edge.ResolutionStatus != CompactResolutionStatus.Resolved
                    || edge.TargetNode < 0
                    || edge.IsHeuristic)
                {
                    continue;
                }

                adjEdges[cursor[edge.SourceNode]++] = i;
            }

            for (int n = 0; n < nodeCount; n++)
            {
                int start = offsets[n];
                int len = offsets[n + 1] - start;
                if (len > 1)
                {
                    Array.Sort(adjEdges, start, len, new StagedEdgeIndexComparer(this, stage));
                }
            }

            sortedNodes = GetSortedNodeIdsPooled(nodeCount);
            state = ArrayPool<byte>.Shared.Rent(nodeCount);
            Array.Clear(state, 0, nodeCount);
            nodeStack = ArrayPool<int>.Shared.Rent(Math.Min(nodeCount, 256));
            edgeCursorStack = ArrayPool<int>.Shared.Rent(Math.Min(nodeCount, 256));

            for (int s = 0; s < nodeCount; s++)
            {
                int startNode = sortedNodes[s];
                if (offsets[startNode] == offsets[startNode + 1] || state[startNode] != 0)
                {
                    continue;
                }

                state[startNode] = 1;
                int top = 0;
                nodeStack[top] = startNode;
                edgeCursorStack[top] = 0;
                top++;

                while (top > 0)
                {
                    int node = nodeStack[top - 1];
                    int edgeOffset = edgeCursorStack[top - 1];
                    int start = offsets[node];
                    int end = offsets[node + 1];
                    if (start + edgeOffset >= end)
                    {
                        state[node] = 2;
                        top--;
                        continue;
                    }

                    edgeCursorStack[top - 1] = edgeOffset + 1;
                    int edgeIdx = adjEdges[start + edgeOffset];
                    int target = stage.Edges[edgeIdx].TargetNode;
                    byte targetState = state[target];
                    if (targetState == 0)
                    {
                        state[target] = 1;
                        if (top == nodeStack.Length)
                        {
                            GrowIntStack(ref nodeStack, ref edgeCursorStack);
                        }
                        nodeStack[top] = target;
                        edgeCursorStack[top] = 0;
                        top++;
                    }
                    else if (targetState == 1)
                    {
                        MarkStagedEdgeAsMultiNodeCircular(stage, edgeIdx);
                    }
                }
            }
        }
        finally
        {
            if (offsets != null) ArrayPool<int>.Shared.Return(offsets, clearArray: false);
            if (cursor != null) ArrayPool<int>.Shared.Return(cursor, clearArray: false);
            if (adjEdges != null) ArrayPool<int>.Shared.Return(adjEdges, clearArray: false);
            if (state != null) ArrayPool<byte>.Shared.Return(state, clearArray: false);
            if (nodeStack != null) ArrayPool<int>.Shared.Return(nodeStack, clearArray: false);
            if (edgeCursorStack != null) ArrayPool<int>.Shared.Return(edgeCursorStack, clearArray: false);
            if (sortedNodes != null) ArrayPool<int>.Shared.Return(sortedNodes, clearArray: false);
        }
    }

    private static void MarkStagedEdgeAsMultiNodeCircular(EdgeStagingBuffer stage, int edgeIdx)
    {
        var orig = stage.Edges[edgeIdx];
        if (orig.ResolutionStatus != CompactResolutionStatus.Resolved)
        {
            return;
        }

        int extNameId = -1;
        int fileId = -1;
        if (orig.HasAuxData)
        {
            var prevAux = stage.AuxRecords[orig.AuxIndex];
            extNameId = prevAux.ExternalNameId;
            fileId = prevAux.SecondaryId;
        }
        else if (orig.EvidenceKind == CompactEvidenceKind.ExternalFileReference && orig.AuxIndex >= 0)
        {
            UnpackExternalResolved(orig.AuxIndex, out fileId, out extNameId);
        }

        int auxIdx = stage.AuxRecords.Count;
        stage.AuxRecords.Add(new EdgeAuxRecord(0, extNameId, fileId, 0, EdgeReasonCode.MultiNodeCircular, 0));
        stage.Edges[edgeIdx] = new CompactEdgeRecord(
            orig.SourceNode,
            orig.TargetNode,
            orig.LabelId,
            orig.EvidenceKind,
            CompactResolutionStatus.Circular,
            orig.LabelSlotIndex,
            auxIdx,
            orig.EdgeFlags | CompactEdgeFlags.HasAuxData,
            orig.ConfidenceBasisPoints);
    }

    private void DetectTransformFatherCycleEdgesInto(EdgeStagingBuffer stage, List<int> matchScratch)
    {
        int nodeCount = _nodeTable.Count;
        if (nodeCount == 0)
        {
            return;
        }

        bool hasAnyFather = false;
        foreach (var rec in _fileRecords.Values)
        {
            if (rec.TransformFatherRefs.Length > 0)
            {
                hasAnyFather = true;
                break;
            }
        }

        if (!hasAnyFather)
        {
            return;
        }

        int[]? fatherTarget = null;
        int[]? fatherExtNameId = null;
        byte[]? fatherIsExternal = null;
        int[]? sortedNodes = null;
        PooledBitSet globalVisited = default;

        try
        {
            fatherTarget = ArrayPool<int>.Shared.Rent(nodeCount);
            fatherExtNameId = ArrayPool<int>.Shared.Rent(nodeCount);
            fatherIsExternal = ArrayPool<byte>.Shared.Rent(nodeCount);
            Array.Fill(fatherTarget, -1, 0, nodeCount);
            Array.Fill(fatherExtNameId, -1, 0, nodeCount);
            Array.Clear(fatherIsExternal, 0, nodeCount);

            foreach (var rec in _fileRecords.Values)
            {
                var refs = rec.TransformFatherRefs;
                for (int i = 0; i < refs.Length; i++)
                {
                    var fr = refs[i];
                    if (fr.FileId == 0)
                    {
                        if (_nodeTable.TryGetNodeId(rec.ScopeId, fr.TargetPathId, out int tgtNode))
                        {
                            fatherTarget[fr.SourceNode] = tgtNode;
                            fatherExtNameId[fr.SourceNode] = -1;
                            fatherIsExternal[fr.SourceNode] = 0;
                        }
                    }
                    else if (fr.FileId > 0)
                    {
                        string extFile = fr.ExternalFileNameId >= 0 ? _externalTable.GetString(fr.ExternalFileNameId) : string.Empty;
                        string extPath = fr.ExternalPathNameId >= 0 ? _externalTable.GetString(fr.ExternalPathNameId) : string.Empty;
                        string? extStandalone = fr.ExternalStandalonePathId >= 0 ? _externalTable.GetString(fr.ExternalStandalonePathId) : null;
                        FindMatchingExternalFileIds(rec.ScopeId, extFile, extPath, extStandalone, matchScratch);
                        if (matchScratch.Count == 1 && _nodeTable.TryGetNodeId(matchScratch[0], fr.TargetPathId, out int extTgt))
                        {
                            fatherTarget[fr.SourceNode] = extTgt;
                            fatherExtNameId[fr.SourceNode] = fr.ExternalFileNameId >= 0 ? fr.ExternalFileNameId : fr.ExternalPathNameId;
                            fatherIsExternal[fr.SourceNode] = 1;
                        }
                    }
                }
            }

            var existingFatherPairs = new HashSet<(int Source, int Target)>();
            for (int i = 0; i < stage.EdgeCount; i++)
            {
                var e = stage.Edges[i];
                if (e.LabelId == _labelIdFather && e.TargetNode >= 0)
                {
                    existingFatherPairs.Add((e.SourceNode, e.TargetNode));
                }
            }

            sortedNodes = GetSortedNodeIdsPooled(nodeCount);
            globalVisited = new PooledBitSet(nodeCount);
            var pathVisited = new CompactEpochSet(nodeCount);

            for (int s = 0; s < nodeCount; s++)
            {
                int start = sortedNodes[s];
                if (fatherTarget[start] < 0 || globalVisited.Contains(start))
                {
                    continue;
                }

                pathVisited.Reset();
                int current = start;
                while (fatherTarget[current] >= 0)
                {
                    pathVisited.TryAdd(current);
                    globalVisited.TryAdd(current);
                    int next = fatherTarget[current];

                    if (pathVisited.Contains(next))
                    {
                        if (existingFatherPairs.Add((current, next)))
                        {
                            bool isExt = fatherIsExternal[current] != 0;
                            int srcScopeId = _nodeTable.GetScopeId(current);
                            int partition = PartitionFileBase + (srcScopeId << 1) + (isExt ? 1 : 0);
                            stage.AddWithAux(
                                new CompactEdgeRecord(
                                    current,
                                    next,
                                    _labelIdFather,
                                    isExt ? CompactEvidenceKind.ExternalFileReference : CompactEvidenceKind.SerializedPPtr,
                                    CompactResolutionStatus.Circular,
                                    -1,
                                    -1,
                                    CompactEdgeFlags.IsHierarchyFather | CompactEdgeFlags.HasAuxData),
                                new EdgeAuxRecord(0, fatherExtNameId[current], -1, 0, EdgeReasonCode.TransformFatherCircular, 0),
                                partition);
                        }
                        break;
                    }

                    if (globalVisited.Contains(next))
                    {
                        break;
                    }

                    current = next;
                }
            }
        }
        finally
        {
            globalVisited.Dispose();
            if (fatherTarget != null) ArrayPool<int>.Shared.Return(fatherTarget, clearArray: false);
            if (fatherExtNameId != null) ArrayPool<int>.Shared.Return(fatherExtNameId, clearArray: false);
            if (fatherIsExternal != null) ArrayPool<byte>.Shared.Return(fatherIsExternal, clearArray: false);
            if (sortedNodes != null) ArrayPool<int>.Shared.Return(sortedNodes, clearArray: false);
        }
    }

    private bool NodesSharePlayer(int source, int target)
    {
        int sourceScope = _nodeTable.GetScopeId(source);
        int targetScope = _nodeTable.GetScopeId(target);
        return sourceScope == targetScope
            || UnityPlayerScope.IsSamePlayer(_fileRecordsByScopeId[sourceScope].SourcePath, _fileRecordsByScopeId[targetScope].SourcePath);
    }

    private void BuildHeuristicEdgesInto(EdgeStagingBuffer stage)
    {
        int nodeCount = _nodeTable.Count;
        int initialEdgeCount = stage.EdgeCount;
        if (nodeCount == 0)
        {
            return;
        }

        var existingPairs = new HashSet<(int Source, int Target)>();
        PooledBitSet nodesWithProvenIncoming = default;
        int[]? sortedNodes = null;

        try
        {
            nodesWithProvenIncoming = new PooledBitSet(nodeCount);
            for (int i = 0; i < initialEdgeCount; i++)
            {
                var edge = stage.Edges[i];
                if (edge.TargetNode >= 0)
                {
                    existingPairs.Add((edge.SourceNode, edge.TargetNode));
                    if (edge.IsProven)
                    {
                        nodesWithProvenIncoming.TryAdd(edge.TargetNode);
                    }
                }
            }

            var nodesByPathId = new Dictionary<long, List<int>>();
            var shadersByName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            var materials = new List<int>();
            var unreferencedTexByPrefix = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

            sortedNodes = GetSortedNodeIdsPooled(nodeCount);
            for (int s = 0; s < nodeCount; s++)
            {
                int nodeId = sortedNodes[s];
                long pathId = _nodeTable.GetPathId(nodeId);
                if (!nodesByPathId.TryGetValue(pathId, out var pathList))
                {
                    pathList = new List<int>(1);
                    nodesByPathId[pathId] = pathList;
                }
                pathList.Add(nodeId);

                var type = (ClassIDType)_nodeTypes[nodeId];
                string name = _nodeNames[nodeId];
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                if (type == ClassIDType.Shader)
                {
                    if (!shadersByName.TryGetValue(name, out var shaderList))
                    {
                        shaderList = new List<int>(1);
                        shadersByName[name] = shaderList;
                    }
                    shaderList.Add(nodeId);
                }
                else if (type is ClassIDType.Material or ClassIDType.ProceduralMaterial)
                {
                    materials.Add(nodeId);
                }
                else if (type == ClassIDType.Texture2D && !nodesWithProvenIncoming.Contains(nodeId))
                {
                    for (int suf = 0; suf < HeuristicTextureNameSuffixes.Length; suf++)
                    {
                        string suffix = HeuristicTextureNameSuffixes[suf];
                        if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        {
                            string prefix = name.Substring(0, name.Length - suffix.Length);
                            if (!unreferencedTexByPrefix.TryGetValue(prefix, out var texList))
                            {
                                texList = new List<int>(1);
                                unreferencedTexByPrefix[prefix] = texList;
                            }
                            texList.Add(nodeId);
                            break;
                        }
                    }
                }
            }

            var emittedHeuristics = new HashSet<(int Source, int Target, int LabelId, int SlotIndex)>();

            for (int i = 0; i < initialEdgeCount; i++)
            {
                var edge = stage.Edges[i];
                if (edge.EvidenceKind != CompactEvidenceKind.ExternalFileReference
                    || edge.ResolutionStatus != CompactResolutionStatus.Missing
                    || !edge.HasAuxData)
                {
                    continue;
                }

                var aux = stage.AuxRecords[edge.AuxIndex];
                if (aux.ReasonCode is not ((byte)EdgeReasonCode.ExternalFileNotLoaded or (byte)EdgeReasonCode.ExternalMissingPathId or (byte)EdgeReasonCode.ExternalAmbiguousNoPathId))
                {
                    continue;
                }

                if (!nodesByPathId.TryGetValue(aux.Value, out var candidates))
                {
                    continue;
                }

                int srcScopeId = _nodeTable.GetScopeId(edge.SourceNode);
                var expectedKind = (ExpectedTargetKind)aux.ExpectedKind;
                ClassIDType? exactExpected = aux.ExactExpectedType != 0 ? (ClassIDType)aux.ExactExpectedType : null;
                for (int c = 0; c < candidates.Count; c++)
                {
                    int candidateNode = candidates[c];
                    if (_nodeTable.GetScopeId(candidateNode) == srcScopeId)
                    {
                        continue;
                    }

                    if (!IsCompatibleTargetType(expectedKind, exactExpected, (ClassIDType)_nodeTypes[candidateNode])
                        || !NodesSharePlayer(edge.SourceNode, candidateNode))
                    {
                        continue;
                    }

                    if (emittedHeuristics.Add((edge.SourceNode, candidateNode, edge.LabelId, edge.LabelSlotIndex)))
                    {
                        stage.AddWithAux(
                            new CompactEdgeRecord(
                                edge.SourceNode,
                                candidateNode,
                                edge.LabelId,
                                CompactEvidenceKind.HeuristicMatch,
                                CompactResolutionStatus.Resolved,
                                edge.LabelSlotIndex,
                                -1,
                                CompactEdgeFlags.HasAuxData),
                            new EdgeAuxRecord(0, aux.ExternalNameId, -1, 0, EdgeReasonCode.HeuristicMissingExternalPathId, aux.ExpectedKind),
                            PartitionHeuristic);
                    }
                }
            }

            foreach (var rec in _fileRecords.Values)
            {
                var fallbacks = rec.ShaderFallbackNames;
                for (int f = 0; f < fallbacks.Length; f++)
                {
                    var (shaderNodeId, fallbackNameId) = fallbacks[f];
                    string fallbackName = _groupNameTable.GetString(fallbackNameId);
                    if (!shadersByName.TryGetValue(fallbackName, out var matchedShaders))
                    {
                        continue;
                    }

                    for (int m = 0; m < matchedShaders.Count; m++)
                    {
                        int targetShader = matchedShaders[m];
                        if (targetShader == shaderNodeId || existingPairs.Contains((shaderNodeId, targetShader))
                            || !NodesSharePlayer(shaderNodeId, targetShader))
                        {
                            continue;
                        }

                        if (emittedHeuristics.Add((shaderNodeId, targetShader, _labelIdFallbackName, -1)))
                        {
                            stage.AddWithAux(
                                new CompactEdgeRecord(
                                    shaderNodeId,
                                    targetShader,
                                    _labelIdFallbackName,
                                    CompactEvidenceKind.HeuristicMatch,
                                    CompactResolutionStatus.Resolved,
                                    -1,
                                    -1,
                                    CompactEdgeFlags.HasAuxData),
                                new EdgeAuxRecord(0, -1, fallbackNameId, 0, EdgeReasonCode.HeuristicShaderFallback, 0),
                                PartitionHeuristic);
                        }
                    }
                }
            }

            for (int m = 0; m < materials.Count; m++)
            {
                int matNode = materials[m];
                if (!unreferencedTexByPrefix.TryGetValue(_nodeNames[matNode], out var matchingTexNodes))
                {
                    continue;
                }

                for (int t = 0; t < matchingTexNodes.Count; t++)
                {
                    int texNode = matchingTexNodes[t];
                    if (existingPairs.Contains((matNode, texNode)) || !NodesSharePlayer(matNode, texNode))
                    {
                        continue;
                    }

                    if (emittedHeuristics.Add((matNode, texNode, _labelIdHeuristicTextureNameMatch, -1)))
                    {
                        stage.AddWithAux(
                            new CompactEdgeRecord(
                                matNode,
                                texNode,
                                _labelIdHeuristicTextureNameMatch,
                                CompactEvidenceKind.HeuristicMatch,
                                CompactResolutionStatus.Resolved,
                                -1,
                                -1,
                                CompactEdgeFlags.HasAuxData),
                            new EdgeAuxRecord(0, -1, -1, 0, EdgeReasonCode.HeuristicMaterialTextureName, 0),
                            PartitionHeuristic);
                    }
                }
            }
        }
        finally
        {
            nodesWithProvenIncoming.Dispose();
            if (sortedNodes != null) ArrayPool<int>.Shared.Return(sortedNodes, clearArray: false);
        }
    }

    private void AssignNodeGroups()
    {
        int nodeCount = _nodeTable.Count;
        Array.Fill(_nodeSceneOrPrefabGroupIds, -1);
        Array.Fill(_nodeMaterialGroupIds, -1);
        Array.Fill(_nodeSkeletonGroupIds, -1);
        if (nodeCount == 0)
        {
            return;
        }

        int[]? parentByTransform = null;
        int[]? gameObjectByTransform = null;
        int[]? transformByGameObject = null;
        int[]? ownerGameObjectByComponent = null;
        int[]? sortedNodes = null;

        try
        {
            parentByTransform = ArrayPool<int>.Shared.Rent(nodeCount);
            gameObjectByTransform = ArrayPool<int>.Shared.Rent(nodeCount);
            transformByGameObject = ArrayPool<int>.Shared.Rent(nodeCount);
            ownerGameObjectByComponent = ArrayPool<int>.Shared.Rent(nodeCount);
            Array.Fill(parentByTransform, -1, 0, nodeCount);
            Array.Fill(gameObjectByTransform, -1, 0, nodeCount);
            Array.Fill(transformByGameObject, -1, 0, nodeCount);
            Array.Fill(ownerGameObjectByComponent, -1, 0, nodeCount);

            var edges = _compactGraph.Edges;
            for (int edgeId = 0; edgeId < edges.Length; edgeId++)
            {
                ref readonly CompactEdgeRecord edge = ref edges[edgeId];
                if (!edge.IsProven || edge.TargetNode < 0)
                {
                    continue;
                }

                if (edge.LabelId == _labelIdChildren)
                {
                    if (parentByTransform[edge.TargetNode] < 0)
                    {
                        parentByTransform[edge.TargetNode] = edge.SourceNode;
                    }
                }
                else if (edge.LabelId == _labelIdFather)
                {
                    if (parentByTransform[edge.SourceNode] < 0)
                    {
                        parentByTransform[edge.SourceNode] = edge.TargetNode;
                    }
                }
                else if (edge.LabelId == _labelIdGameObject
                    && (ClassIDType)_nodeTypes[edge.SourceNode] is ClassIDType.Transform or ClassIDType.RectTransform)
                {
                    if (gameObjectByTransform[edge.SourceNode] < 0)
                    {
                        gameObjectByTransform[edge.SourceNode] = edge.TargetNode;
                    }
                    if (transformByGameObject[edge.TargetNode] < 0)
                    {
                        transformByGameObject[edge.TargetNode] = edge.SourceNode;
                    }
                }
                else if (edge.LabelId == _labelIdComponents)
                {
                    if (ownerGameObjectByComponent[edge.TargetNode] < 0)
                    {
                        ownerGameObjectByComponent[edge.TargetNode] = edge.SourceNode;
                    }
                    if ((ClassIDType)_nodeTypes[edge.TargetNode] is ClassIDType.Transform or ClassIDType.RectTransform)
                    {
                        if (gameObjectByTransform[edge.TargetNode] < 0)
                        {
                            gameObjectByTransform[edge.TargetNode] = edge.SourceNode;
                        }
                        if (transformByGameObject[edge.SourceNode] < 0)
                        {
                            transformByGameObject[edge.SourceNode] = edge.TargetNode;
                        }
                    }
                }
            }

            var visited = new CompactEpochSet(nodeCount);
            int FindRootTransform(int transformNode)
            {
                visited.Reset();
                visited.TryAdd(transformNode);
                int current = transformNode;
                while (parentByTransform[current] >= 0)
                {
                    int parent = parentByTransform[current];
                    if (!visited.TryAdd(parent))
                    {
                        break;
                    }
                    current = parent;
                }
                return current;
            }

            sortedNodes = GetSortedNodeIdsPooled(nodeCount);

            for (int s = 0; s < nodeCount; s++)
            {
                int nodeId = sortedNodes[s];
                var nodeType = (ClassIDType)_nodeTypes[nodeId];
                int rootGoNode = -1;

                if (nodeType is ClassIDType.Transform or ClassIDType.RectTransform)
                {
                    int rootTr = FindRootTransform(nodeId);
                    rootGoNode = gameObjectByTransform[rootTr];
                }
                else if (nodeType == ClassIDType.GameObject)
                {
                    int trNode = transformByGameObject[nodeId];
                    if (trNode >= 0)
                    {
                        int rootTr = FindRootTransform(trNode);
                        rootGoNode = gameObjectByTransform[rootTr] >= 0 ? gameObjectByTransform[rootTr] : nodeId;
                    }
                    else
                    {
                        rootGoNode = nodeId;
                    }
                }
                else if (ownerGameObjectByComponent[nodeId] >= 0)
                {
                    int ownerGo = ownerGameObjectByComponent[nodeId];
                    int trNode = transformByGameObject[ownerGo];
                    if (trNode >= 0)
                    {
                        int rootTr = FindRootTransform(trNode);
                        rootGoNode = gameObjectByTransform[rootTr] >= 0 ? gameObjectByTransform[rootTr] : ownerGo;
                    }
                    else
                    {
                        rootGoNode = ownerGo;
                    }
                }

                if (rootGoNode >= 0)
                {
                    int rootContainerId = _nodeContainerIds[rootGoNode];
                    string label = rootContainerId >= 0 ? _containerTable.GetString(rootContainerId) : string.Empty;
                    if (string.IsNullOrWhiteSpace(label))
                    {
                        label = !string.IsNullOrWhiteSpace(_nodeNames[rootGoNode])
                            ? _nodeNames[rootGoNode]
                            : GetNodeKeyString(rootGoNode);
                    }
                    _nodeSceneOrPrefabGroupIds[nodeId] = _groupNameTable.GetOrAdd(label);
                }
                else
                {
                    int containerId = _nodeContainerIds[nodeId];
                    string container = containerId >= 0 ? _containerTable.GetString(containerId) : string.Empty;
                    if (!string.IsNullOrWhiteSpace(container)
                        && (container.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)
                            || container.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)))
                    {
                        _nodeSceneOrPrefabGroupIds[nodeId] = _groupNameTable.GetOrAdd(container);
                    }
                    else if (_fileRecordsByScopeId.TryGetValue(_nodeTable.GetScopeId(nodeId), out var rec) && rec.IsSceneFile)
                    {
                        _nodeSceneOrPrefabGroupIds[nodeId] = _groupNameTable.GetOrAdd(rec.RelativeFilePath);
                    }
                }
            }

            for (int s = 0; s < nodeCount; s++)
            {
                int matNode = sortedNodes[s];
                if ((ClassIDType)_nodeTypes[matNode] is not (ClassIDType.Material or ClassIDType.ProceduralMaterial))
                {
                    continue;
                }

                string groupLabel = !string.IsNullOrWhiteSpace(_nodeNames[matNode])
                    ? _nodeNames[matNode]
                    : GetNodeKeyString(matNode);
                int groupId = _groupNameTable.GetOrAdd(groupLabel);
                _nodeMaterialGroupIds[matNode] = groupId;

                var outgoing = _compactGraph.GetOutgoingEdgeIds(matNode);
                for (int i = 0; i < outgoing.Length; i++)
                {
                    ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(outgoing[i]);
                    if (edge.IsProven && edge.TargetNode >= 0 && _nodeMaterialGroupIds[edge.TargetNode] < 0)
                    {
                        _nodeMaterialGroupIds[edge.TargetNode] = groupId;
                    }
                }

                var incoming = _compactGraph.GetIncomingEdgeIds(matNode);
                for (int i = 0; i < incoming.Length; i++)
                {
                    ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(incoming[i]);
                    if (edge.IsProven
                        && RendererClassTypes.Contains((ClassIDType)_nodeTypes[edge.SourceNode])
                        && _nodeMaterialGroupIds[edge.SourceNode] < 0)
                    {
                        _nodeMaterialGroupIds[edge.SourceNode] = groupId;
                    }
                }
            }

            for (int s = 0; s < nodeCount; s++)
            {
                int smrNode = sortedNodes[s];
                if ((ClassIDType)_nodeTypes[smrNode] != ClassIDType.SkinnedMeshRenderer)
                {
                    continue;
                }

                var smrEdges = _compactGraph.GetOutgoingEdgeIds(smrNode);
                if (smrEdges.Length == 0)
                {
                    continue;
                }

                string skeletonLabel = _nodeSceneOrPrefabGroupIds[smrNode] >= 0
                    ? _groupNameTable.GetString(_nodeSceneOrPrefabGroupIds[smrNode])
                    : (!string.IsNullOrWhiteSpace(_nodeNames[smrNode]) ? _nodeNames[smrNode] : GetNodeKeyString(smrNode));

                for (int i = 0; i < smrEdges.Length; i++)
                {
                    ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(smrEdges[i]);
                    if (edge.IsProven && edge.LabelId == _labelIdRootBone && edge.TargetNode >= 0
                        && !string.IsNullOrWhiteSpace(_nodeNames[edge.TargetNode]))
                    {
                        skeletonLabel = _nodeNames[edge.TargetNode];
                        break;
                    }
                }

                int skeletonId = _groupNameTable.GetOrAdd(skeletonLabel);
                _nodeSkeletonGroupIds[smrNode] = skeletonId;
                for (int i = 0; i < smrEdges.Length; i++)
                {
                    ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(smrEdges[i]);
                    if (!edge.IsProven || edge.TargetNode < 0)
                    {
                        continue;
                    }

                    if (edge.LabelId == _labelIdRootBone || edge.LabelId == _labelIdBones || edge.LabelId == _labelIdMesh)
                    {
                        if (_nodeSkeletonGroupIds[edge.TargetNode] < 0)
                        {
                            _nodeSkeletonGroupIds[edge.TargetNode] = skeletonId;
                        }
                        int boneGo = gameObjectByTransform[edge.TargetNode];
                        if (boneGo >= 0 && _nodeSkeletonGroupIds[boneGo] < 0)
                        {
                            _nodeSkeletonGroupIds[boneGo] = skeletonId;
                        }
                    }
                }
            }

            for (int s = 0; s < nodeCount; s++)
            {
                int animNode = sortedNodes[s];
                if ((ClassIDType)_nodeTypes[animNode] != ClassIDType.Animator)
                {
                    continue;
                }

                if (_nodeSkeletonGroupIds[animNode] < 0)
                {
                    string skeletonLabel = _nodeSceneOrPrefabGroupIds[animNode] >= 0
                        ? _groupNameTable.GetString(_nodeSceneOrPrefabGroupIds[animNode])
                        : (!string.IsNullOrWhiteSpace(_nodeNames[animNode]) ? _nodeNames[animNode] : GetNodeKeyString(animNode));
                    _nodeSkeletonGroupIds[animNode] = _groupNameTable.GetOrAdd(skeletonLabel);
                }

                int animSkelId = _nodeSkeletonGroupIds[animNode];
                var animEdges = _compactGraph.GetOutgoingEdgeIds(animNode);
                for (int i = 0; i < animEdges.Length; i++)
                {
                    ref readonly CompactEdgeRecord edge = ref _compactGraph.GetEdge(animEdges[i]);
                    if (edge.IsProven && edge.TargetNode >= 0 && _nodeSkeletonGroupIds[edge.TargetNode] < 0)
                    {
                        _nodeSkeletonGroupIds[edge.TargetNode] = animSkelId;
                    }
                }
            }
        }
        finally
        {
            if (parentByTransform != null) ArrayPool<int>.Shared.Return(parentByTransform, clearArray: false);
            if (gameObjectByTransform != null) ArrayPool<int>.Shared.Return(gameObjectByTransform, clearArray: false);
            if (transformByGameObject != null) ArrayPool<int>.Shared.Return(transformByGameObject, clearArray: false);
            if (ownerGameObjectByComponent != null) ArrayPool<int>.Shared.Return(ownerGameObjectByComponent, clearArray: false);
            if (sortedNodes != null) ArrayPool<int>.Shared.Return(sortedNodes, clearArray: false);
        }
    }

    private bool TryGetSceneGroupName(int nodeId, out string sceneName)
    {
        int containerId = _nodeContainerIds[nodeId];
        if (containerId >= 0)
        {
            string container = _containerTable.GetString(containerId);
            if (!string.IsNullOrWhiteSpace(container) && container.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                sceneName = container;
                return true;
            }
        }

        int groupId = _nodeSceneOrPrefabGroupIds[nodeId];
        if (groupId >= 0)
        {
            string group = _groupNameTable.GetString(groupId);
            if (!string.IsNullOrWhiteSpace(group) && group.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                sceneName = group;
                return true;
            }
        }

        if (_fileRecordsByScopeId.TryGetValue(_nodeTable.GetScopeId(nodeId), out var rec) && rec.IsSceneFile)
        {
            sceneName = rec.RelativeFilePath;
            return true;
        }

        sceneName = string.Empty;
        return false;
    }

    private bool TryGetPrefabGroupName(int nodeId, out string prefabName)
    {
        int groupId = _nodeSceneOrPrefabGroupIds[nodeId];
        if (groupId >= 0)
        {
            string group = _groupNameTable.GetString(groupId);
            if (!string.IsNullOrWhiteSpace(group) && group.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                prefabName = group;
                return true;
            }
        }

        int containerId = _nodeContainerIds[nodeId];
        if (containerId >= 0)
        {
            string container = _containerTable.GetString(containerId);
            if (!string.IsNullOrWhiteSpace(container) && container.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                prefabName = container;
                return true;
            }
        }

        prefabName = string.Empty;
        return false;
    }

    private int[] GetSortedNodeIdsPooled(int nodeCount)
    {
        int[] sorted = ArrayPool<int>.Shared.Rent(nodeCount);
        for (int i = 0; i < nodeCount; i++)
        {
            sorted[i] = i;
        }

        if (!_nodesSortedByKey && nodeCount > 1)
        {
            Array.Sort(sorted, 0, nodeCount, Comparer<int>.Create(CompareNodeIdsByKey));
        }

        return sorted;
    }

    private static void GrowIntStack(ref int[] nodeStack, ref int[] edgeCursorStack)
    {
        int newSize = (int)Math.Min((long)nodeStack.Length * 2, Array.MaxLength);
        int[] newNodes = ArrayPool<int>.Shared.Rent(newSize);
        int[] newCursors = ArrayPool<int>.Shared.Rent(newSize);
        Array.Copy(nodeStack, 0, newNodes, 0, nodeStack.Length);
        Array.Copy(edgeCursorStack, 0, newCursors, 0, edgeCursorStack.Length);
        ArrayPool<int>.Shared.Return(nodeStack, clearArray: false);
        ArrayPool<int>.Shared.Return(edgeCursorStack, clearArray: false);
        nodeStack = newNodes;
        edgeCursorStack = newCursors;
    }

    private int CompareStagedEdges(EdgeStagingBuffer stage, int leftIdx, int rightIdx)
    {
        var left = stage.Edges[leftIdx];
        var right = stage.Edges[rightIdx];
        int leftExtId = GetStagedEdgeExternalNameId(stage, in left);
        int rightExtId = GetStagedEdgeExternalNameId(stage, in right);
        return CompareCompactEdges(in left, leftExtId, in right, rightExtId);
    }

    private static int GetStagedEdgeExternalNameId(EdgeStagingBuffer stage, in CompactEdgeRecord edge)
    {
        if (edge.HasAmbiguousCandidates)
        {
            return stage.AmbigMeta[edge.AuxIndex].ExternalNameId;
        }
        if (edge.HasAuxData)
        {
            return stage.AuxRecords[edge.AuxIndex].ExternalNameId;
        }
        if (edge.EvidenceKind == CompactEvidenceKind.ExternalFileReference
            && edge.ResolutionStatus == CompactResolutionStatus.Resolved
            && edge.AuxIndex >= 0)
        {
            UnpackExternalResolved(edge.AuxIndex, out _, out int extNameId);
            return extNameId;
        }
        return -1;
    }

    private int CompareCompactEdges(
        in CompactEdgeRecord left,
        int leftExtNameId,
        in CompactEdgeRecord right,
        int rightExtNameId)
    {
        int cmp = CompareNodeIdsByKey(left.SourceNode, right.SourceNode);
        if (cmp != 0) return cmp;

        if (left.LabelId != right.LabelId)
        {
            string leftLabel = left.LabelSlotIndex >= 0
                ? FormatRelationLabel(left.LabelId, left.LabelSlotIndex)
                : _labelTable.GetString(left.LabelId);
            string rightLabel = right.LabelSlotIndex >= 0
                ? FormatRelationLabel(right.LabelId, right.LabelSlotIndex)
                : _labelTable.GetString(right.LabelId);
            cmp = string.Compare(leftLabel, rightLabel, StringComparison.Ordinal);
            if (cmp != 0) return cmp;
        }
        else if (left.LabelSlotIndex != right.LabelSlotIndex)
        {
            cmp = string.Compare(
                FormatRelationLabel(left.LabelId, left.LabelSlotIndex),
                FormatRelationLabel(right.LabelId, right.LabelSlotIndex),
                StringComparison.Ordinal);
            if (cmp != 0) return cmp;
        }

        cmp = ((int)left.EvidenceKind).CompareTo((int)right.EvidenceKind);
        if (cmp != 0) return cmp;

        cmp = ((int)left.ResolutionStatus).CompareTo((int)right.ResolutionStatus);
        if (cmp != 0) return cmp;

        bool leftHasTarget = left.TargetNode >= 0;
        bool rightHasTarget = right.TargetNode >= 0;
        if (leftHasTarget && rightHasTarget)
        {
            cmp = CompareNodeIdsByKey(left.TargetNode, right.TargetNode);
            if (cmp != 0) return cmp;
        }
        else if (leftHasTarget != rightHasTarget)
        {
            return leftHasTarget ? -1 : 1;
        }

        if (leftExtNameId == rightExtNameId)
        {
            return 0;
        }

        string leftExt = leftExtNameId >= 0 ? _externalTable.GetString(leftExtNameId) : string.Empty;
        string rightExt = rightExtNameId >= 0 ? _externalTable.GetString(rightExtNameId) : string.Empty;
        return string.Compare(leftExt, rightExt, StringComparison.OrdinalIgnoreCase);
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
        if (TryGetNodeId(key, out int nodeId))
        {
            string name = _nodeNames[nodeId];
            if (string.IsNullOrWhiteSpace(name))
            {
                name = key.FormattedKey;
            }
            return $"{name} ({(ClassIDType)_nodeTypes[nodeId]})";
        }

        return key.FormattedKey;
    }

    private static bool TryReadObjectSummary(
        SerializedFile file,
        long pathId,
        out string name,
        out ClassIDType type,
        out long byteSize)
    {
        if (file.TryGetObject(pathId, out var obj) && obj != null)
        {
            name = obj switch
            {
                GameObject go => go.m_Name ?? string.Empty,
                Shader sh when sh.m_ParsedForm is { m_Name: { } parsedName } && !string.IsNullOrWhiteSpace(parsedName) => parsedName,
                NamedObject named when !string.IsNullOrWhiteSpace(named.m_Name) => named.m_Name,
                _ => obj.type.ToString()
            };
            type = obj.type;
            byteSize = obj.byteSize;
            return true;
        }

        if (file.ObjectInfoDic != null && file.ObjectInfoDic.TryGetValue(pathId, out var info))
        {
            type = Enum.IsDefined(typeof(ClassIDType), info.classID)
                ? (ClassIDType)info.classID
                : ClassIDType.UnknownType;
            name = type.ToString();
            byteSize = info.byteSize;
            return true;
        }

        name = string.Empty;
        type = ClassIDType.UnknownType;
        byteSize = 0;
        return false;
    }

    private static string ResolveSingleObjectDisplayName(Object obj, SerializedFile file)
    {
        switch (obj)
        {
            case GameObject go:
                return go.m_Name ?? string.Empty;

            case Shader shader:
                if (shader.m_ParsedForm is { m_Name: { } parsedShaderName } && !string.IsNullOrWhiteSpace(parsedShaderName))
                {
                    return parsedShaderName;
                }
                return shader.m_Name ?? string.Empty;

            case MonoBehaviour mb:
                if (!string.IsNullOrWhiteSpace(mb.m_Name))
                {
                    return mb.m_Name;
                }
                if (mb.m_Script is { IsNull: false, m_FileID: 0 }
                    && file.TryGetObject(mb.m_Script.m_PathID, out var scriptObj)
                    && scriptObj is MonoScript ms
                    && !string.IsNullOrWhiteSpace(ms.m_ClassName))
                {
                    return ms.m_ClassName;
                }
                if (mb.m_GameObject is { IsNull: false, m_FileID: 0 }
                    && file.TryGetObject(mb.m_GameObject.m_PathID, out var mbGoObj)
                    && mbGoObj is GameObject mbGo
                    && !string.IsNullOrWhiteSpace(mbGo.m_Name))
                {
                    return mbGo.m_Name;
                }
                return ClassIDType.MonoBehaviour.ToString();

            case NamedObject named:
                return !string.IsNullOrWhiteSpace(named.m_Name) ? named.m_Name : obj.type.ToString();

            case Component comp:
                if (comp.m_GameObject is { IsNull: false, m_FileID: 0 }
                    && file.TryGetObject(comp.m_GameObject.m_PathID, out var goObj)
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

    private static string ResolveObjectDisplayName(Object obj, Dictionary<long, Object> sameFileObjects)
    {
        switch (obj)
        {
            case GameObject go:
                return go.m_Name ?? string.Empty;

            case Shader shader:
                if (shader.m_ParsedForm is { m_Name: { } parsedShaderName } && !string.IsNullOrWhiteSpace(parsedShaderName))
                {
                    return parsedShaderName;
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

    private static int[] CreateFilledArray(int length, int value)
    {
        var arr = new int[length];
        Array.Fill(arr, value);
        return arr;
    }

    private static bool CanPackExternalResolved(int fileId, int externalNameId) =>
        (uint)fileId < 32768u && (uint)externalNameId < 65536u;

    private static int PackExternalResolved(int fileId, int externalNameId) =>
        (fileId << 16) | (externalNameId & 0xFFFF);

    private static void UnpackExternalResolved(int packed, out int fileId, out int externalNameId)
    {
        fileId = packed >> 16;
        externalNameId = packed & 0xFFFF;
    }

    private static CompactEdgeFlags ToCompactEdgeFlags(byte rawFlags)
    {
        CompactEdgeFlags flags = CompactEdgeFlags.None;
        if ((rawFlags & RawFlagStructuralBackLink) != 0)
        {
            flags |= CompactEdgeFlags.IsStructuralBackLink;
        }
        if ((rawFlags & RawFlagHierarchyFather) != 0)
        {
            flags |= CompactEdgeFlags.IsHierarchyFather;
        }
        return flags;
    }

    private static DependencyEvidenceKind ToPublicEvidenceKind(CompactEvidenceKind kind) => kind switch
    {
        CompactEvidenceKind.SerializedPPtr => DependencyEvidenceKind.SerializedPPtr,
        CompactEvidenceKind.ExternalFileReference => DependencyEvidenceKind.ExternalFileReference,
        CompactEvidenceKind.AddressablesCatalog => DependencyEvidenceKind.AddressablesCatalog,
        CompactEvidenceKind.TypeTreeReference => DependencyEvidenceKind.TypeTreeReference,
        CompactEvidenceKind.HeuristicMatch => DependencyEvidenceKind.HeuristicMatch,
        _ => DependencyEvidenceKind.SerializedPPtr
    };

    private static DependencyResolutionStatus ToPublicResolutionStatus(CompactResolutionStatus status) => status switch
    {
        CompactResolutionStatus.Resolved => DependencyResolutionStatus.Resolved,
        CompactResolutionStatus.Missing => DependencyResolutionStatus.Missing,
        CompactResolutionStatus.Ambiguous => DependencyResolutionStatus.Ambiguous,
        CompactResolutionStatus.Incompatible => DependencyResolutionStatus.Incompatible,
        CompactResolutionStatus.Circular => DependencyResolutionStatus.Circular,
        _ => DependencyResolutionStatus.Resolved
    };

    private enum ExpectedTargetKind : byte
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

    internal enum EdgeReasonCode : byte
    {
        IntraResolved = 0,
        ExternalResolved = 1,
        IntraMissingPathId = 2,
        ExternalFileIdOutOfRange = 3,
        ExternalFileNotLoaded = 4,
        ExternalMissingPathId = 5,
        ExternalAmbiguousNoPathId = 6,
        IntraSelfCircular = 7,
        ExternalSelfCircular = 8,
        MultiNodeCircular = 9,
        TransformFatherCircular = 10,
        IntraIncompatible = 11,
        ExternalIncompatible = 12,
        AddressablesMissing = 13,
        AddressablesResolved = 14,
        AddressablesSelfCircular = 15,
        HeuristicMissingExternalPathId = 16,
        HeuristicShaderFallback = 17,
        HeuristicMaterialTextureName = 18,
        AddressablesAmbiguousSource = 19
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct EdgeAuxRecord
    {
        public readonly long Value;
        public readonly int ExternalNameId;
        public readonly int SecondaryId;
        public readonly int ExactExpectedType;
        public readonly byte ReasonCode;
        public readonly byte ExpectedKind;
        public readonly ushort Reserved;

        public EdgeAuxRecord(
            long value,
            int externalNameId,
            int secondaryId,
            int exactExpectedType,
            EdgeReasonCode reasonCode,
            byte expectedKind)
        {
            Value = value;
            ExternalNameId = externalNameId;
            SecondaryId = secondaryId;
            ExactExpectedType = exactExpectedType;
            ReasonCode = (byte)reasonCode;
            ExpectedKind = expectedKind;
            Reserved = 0;
        }
    }

    internal readonly record struct AmbiguousEdgeMeta(
        int ExternalNameId,
        long TargetPathId,
        int MatchedFileCount,
        bool IsAddressables,
        int FileListStringId);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct CompactRawCrossFileRef
    {
        public readonly long TargetPathId;
        public readonly int SourceNode;
        public readonly int FileId;
        public readonly int LabelId;
        public readonly int LabelSlotIndex;
        public readonly int ExternalFileNameId;
        public readonly int ExternalPathNameId;
        public readonly int ExternalStandalonePathId;
        public readonly int ExactExpectedType;
        public readonly byte ExpectedKind;
        public readonly byte Flags;
        public readonly ushort Reserved;

        public CompactRawCrossFileRef(
            long targetPathId,
            int sourceNode,
            int fileId,
            int labelId,
            int labelSlotIndex,
            int externalFileNameId,
            int externalPathNameId,
            int externalStandalonePathId,
            int exactExpectedType,
            byte expectedKind,
            byte flags)
        {
            TargetPathId = targetPathId;
            SourceNode = sourceNode;
            FileId = fileId;
            LabelId = labelId;
            LabelSlotIndex = labelSlotIndex;
            ExternalFileNameId = externalFileNameId;
            ExternalPathNameId = externalPathNameId;
            ExternalStandalonePathId = externalStandalonePathId;
            ExactExpectedType = exactExpectedType;
            ExpectedKind = expectedKind;
            Flags = flags;
            Reserved = 0;
        }

        public CompactRawCrossFileRef WithSourceNode(int newSourceNode) => new(
            TargetPathId,
            newSourceNode,
            FileId,
            LabelId,
            LabelSlotIndex,
            ExternalFileNameId,
            ExternalPathNameId,
            ExternalStandalonePathId,
            ExactExpectedType,
            ExpectedKind,
            Flags);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct CompactTransformFatherRef
    {
        public readonly int SourceNode;
        public readonly int FileId;
        public readonly long TargetPathId;
        public readonly int ExternalFileNameId;
        public readonly int ExternalPathNameId;
        public readonly int ExternalStandalonePathId;

        public CompactTransformFatherRef(
            int sourceNode,
            int fileId,
            long targetPathId,
            int externalFileNameId,
            int externalPathNameId,
            int externalStandalonePathId)
        {
            SourceNode = sourceNode;
            FileId = fileId;
            TargetPathId = targetPathId;
            ExternalFileNameId = externalFileNameId;
            ExternalPathNameId = externalPathNameId;
            ExternalStandalonePathId = externalStandalonePathId;
        }

        public CompactTransformFatherRef WithSourceNode(int newSourceNode) => new(
            newSourceNode,
            FileId,
            TargetPathId,
            ExternalFileNameId,
            ExternalPathNameId,
            ExternalStandalonePathId);
    }

    private readonly struct StagedNodeInfo
    {
        public readonly long PathId;
        public readonly string Name;
        public readonly int ContainerId;
        public readonly int ClassType;
        public readonly long ByteSize;

        public StagedNodeInfo(long pathId, string name, int containerId, int classType, long byteSize)
        {
            PathId = pathId;
            Name = name;
            ContainerId = containerId;
            ClassType = classType;
            ByteSize = byteSize;
        }
    }

    private readonly struct StagedIntraFileRef
    {
        public readonly int SourceLocalIndex;
        public readonly long TargetPathId;
        public readonly int LabelId;
        public readonly int LabelSlotIndex;
        public readonly byte ExpectedKind;
        public readonly int ExactExpectedType;
        public readonly byte EvidenceKind;
        public readonly byte Flags;

        public StagedIntraFileRef(
            int sourceLocalIndex,
            long targetPathId,
            int labelId,
            int labelSlotIndex,
            byte expectedKind,
            int exactExpectedType,
            byte evidenceKind,
            byte flags)
        {
            SourceLocalIndex = sourceLocalIndex;
            TargetPathId = targetPathId;
            LabelId = labelId;
            LabelSlotIndex = labelSlotIndex;
            ExpectedKind = expectedKind;
            ExactExpectedType = exactExpectedType;
            EvidenceKind = evidenceKind;
            Flags = flags;
        }
    }

    private readonly struct StagedCrossFileRef
    {
        public readonly int SourceLocalIndex;
        public readonly int FileId;
        public readonly long TargetPathId;
        public readonly int LabelId;
        public readonly int LabelSlotIndex;
        public readonly int ExternalFileNameId;
        public readonly int ExternalPathNameId;
        public readonly int ExternalStandalonePathId;
        public readonly byte ExpectedKind;
        public readonly int ExactExpectedType;
        public readonly byte Flags;

        public StagedCrossFileRef(
            int sourceLocalIndex,
            int fileId,
            long targetPathId,
            int labelId,
            int labelSlotIndex,
            int externalFileNameId,
            int externalPathNameId,
            int externalStandalonePathId,
            byte expectedKind,
            int exactExpectedType,
            byte flags)
        {
            SourceLocalIndex = sourceLocalIndex;
            FileId = fileId;
            TargetPathId = targetPathId;
            LabelId = labelId;
            LabelSlotIndex = labelSlotIndex;
            ExternalFileNameId = externalFileNameId;
            ExternalPathNameId = externalPathNameId;
            ExternalStandalonePathId = externalStandalonePathId;
            ExpectedKind = expectedKind;
            ExactExpectedType = exactExpectedType;
            Flags = flags;
        }
    }

    private readonly struct StagedTransformFatherRef
    {
        public readonly int SourceLocalIndex;
        public readonly int FileId;
        public readonly long TargetPathId;
        public readonly int ExternalFileNameId;
        public readonly int ExternalPathNameId;
        public readonly int ExternalStandalonePathId;

        public StagedTransformFatherRef(
            int sourceLocalIndex,
            int fileId,
            long targetPathId,
            int externalFileNameId,
            int externalPathNameId,
            int externalStandalonePathId)
        {
            SourceLocalIndex = sourceLocalIndex;
            FileId = fileId;
            TargetPathId = targetPathId;
            ExternalFileNameId = externalFileNameId;
            ExternalPathNameId = externalPathNameId;
            ExternalStandalonePathId = externalStandalonePathId;
        }
    }

    private sealed class StagedFileExtraction
    {
        public FileGraphRecord Record { get; }
        public List<StagedNodeInfo> Nodes { get; } = new();
        public List<StagedIntraFileRef> RawIntraFileRefs { get; } = new();
        public List<StagedCrossFileRef> RawCrossFileRefs { get; } = new();
        public List<StagedTransformFatherRef>? TransformFatherRefs { get; set; }
        public List<(int LocalNodeIndex, int FallbackNameId)>? ShaderFallbacks { get; set; }
        public int[]? LocalIndexToNodeId { get; set; }

        public StagedFileExtraction(FileGraphRecord record)
        {
            Record = record;
        }
    }

    private sealed class EdgeStagingBuffer
    {
        public List<CompactEdgeRecord> Edges { get; } = new();
        public List<int> Partitions { get; } = new();
        public List<EdgeAuxRecord> AuxRecords { get; } = new();
        public List<int[]> AmbigCandidates { get; } = new();
        public List<AmbiguousEdgeMeta> AmbigMeta { get; } = new();

        public int EdgeCount => Edges.Count;

        public void Add(in CompactEdgeRecord edge, int partitionId)
        {
            Edges.Add(edge);
            Partitions.Add(partitionId);
        }

        public void AddWithAux(in CompactEdgeRecord edge, in EdgeAuxRecord aux, int partitionId)
        {
            int auxIdx = AuxRecords.Count;
            AuxRecords.Add(aux);
            Edges.Add(edge.WithAuxAndFlags(auxIdx, edge.EdgeFlags | CompactEdgeFlags.HasAuxData));
            Partitions.Add(partitionId);
        }

        public void AddAmbiguous(in CompactEdgeRecord edge, int[] candidateNodeIds, in AmbiguousEdgeMeta meta, int partitionId)
        {
            int groupIdx = AmbigCandidates.Count;
            AmbigCandidates.Add(candidateNodeIds);
            AmbigMeta.Add(meta);
            Edges.Add(edge.WithAuxAndFlags(groupIdx, edge.EdgeFlags | CompactEdgeFlags.HasAmbiguousCandidates));
            Partitions.Add(partitionId);
        }
    }

    private sealed class StagedEdgeIndexComparer : IComparer<int>
    {
        private readonly AssetDependencyGraph _owner;
        private readonly EdgeStagingBuffer _stage;

        public StagedEdgeIndexComparer(AssetDependencyGraph owner, EdgeStagingBuffer stage)
        {
            _owner = owner;
            _stage = stage;
        }

        public int Compare(int x, int y) => _owner.CompareStagedEdges(_stage, x, y);
    }

    private sealed class AssetGraphNodeKeyComparer : IComparer<AssetGraphNode>
    {
        public static readonly AssetGraphNodeKeyComparer Instance = new();

        public int Compare(AssetGraphNode? x, AssetGraphNode? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            return x.Key.CompareTo(y.Key);
        }
    }

    private sealed class MaterializedNodeCollectionView : IReadOnlyCollection<AssetGraphNode>
    {
        private readonly AssetDependencyGraph _owner;

        public MaterializedNodeCollectionView(AssetDependencyGraph owner)
        {
            _owner = owner;
        }

        public int Count => _owner._nodeTable.Count;

        public IEnumerator<AssetGraphNode> GetEnumerator()
        {
            int count = _owner._nodeTable.Count;
            for (int i = 0; i < count; i++)
            {
                yield return _owner.MaterializeNode(i);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class MaterializedEdgeListView : IReadOnlyList<AssetDependencyEdge>
    {
        private readonly AssetDependencyGraph _owner;

        public MaterializedEdgeListView(AssetDependencyGraph owner)
        {
            _owner = owner;
        }

        public int Count => _owner._compactGraph.EdgeCount;

        public AssetDependencyEdge this[int index] => _owner.MaterializeEdge(index);

        public IEnumerator<AssetDependencyEdge> GetEnumerator()
        {
            int count = _owner._compactGraph.EdgeCount;
            for (int i = 0; i < count; i++)
            {
                yield return _owner.MaterializeEdge(i);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class MaterializedEdgeSliceView : IReadOnlyList<AssetDependencyEdge>
    {
        private readonly AssetDependencyGraph _owner;
        private readonly int[] _edgeIds;
        private readonly int _offset;
        private readonly int _count;

        public MaterializedEdgeSliceView(AssetDependencyGraph owner, int[] edgeIds, int offset, int count)
        {
            _owner = owner;
            _edgeIds = edgeIds;
            _offset = offset;
            _count = count;
        }

        public int Count => _count;

        public AssetDependencyEdge this[int index]
        {
            get
            {
                if ((uint)index >= (uint)_count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }

                return _owner.MaterializeEdge(_edgeIds[_offset + index]);
            }
        }

        public IEnumerator<AssetDependencyEdge> GetEnumerator()
        {
            for (int i = 0; i < _count; i++)
            {
                yield return _owner.MaterializeEdge(_edgeIds[_offset + i]);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private enum SchemaAttachKind : byte
    {
        ChildrenRange = 0,
        MapKey = 1,
        MapValue = 2,
        ArrayElement = 3
    }

    private readonly struct TypeTreeBuildFrame
    {
        public readonly int StartIndex;
        public readonly int EndIndex;
        public readonly TypeTreeSchemaNode Owner;
        public readonly SchemaAttachKind AttachKind;

        public TypeTreeBuildFrame(int startIndex, int endIndex, TypeTreeSchemaNode owner, SchemaAttachKind attachKind)
        {
            StartIndex = startIndex;
            EndIndex = endIndex;
            Owner = owner;
            AttachKind = attachKind;
        }
    }

    private readonly struct TypeTreeWalkFrame
    {
        public readonly object? Value;
        public readonly TypeTreeSchemaNode? Schema;
        public readonly string Path;
        public readonly int Depth;

        public TypeTreeWalkFrame(object? value, TypeTreeSchemaNode? schema, string path, int depth)
        {
            Value = value;
            Schema = schema;
            Path = path;
            Depth = depth;
        }
    }

    private sealed class TypeTreeSchemaNode
    {
        public string? PPtrTargetTypeName { get; set; }
        public bool MayContainPPtr { get; set; }
        public Dictionary<string, TypeTreeSchemaNode> Children { get; } = new(StringComparer.Ordinal);
        public TypeTreeSchemaNode? ArrayElementSchema { get; set; }
        public TypeTreeSchemaNode? MapKeySchema { get; set; }
        public TypeTreeSchemaNode? MapValueSchema { get; set; }
    }

    private sealed class FileGraphRecord
    {
        public int ScopeId { get; init; }
        public string FileScopeKey { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;
        public string RelativeFilePath { get; init; } = string.Empty;
        public string OriginalPath { get; init; } = string.Empty;
        public string SourcePath { get; init; } = string.Empty;
        public string FullName { get; init; } = string.Empty;
        public string CanonicalOriginalPath { get; init; } = string.Empty;
        public bool IsSceneFile { get; set; }
        public int NodeStart { get; set; }
        public int NodeCount { get; set; }
        public CompactRawCrossFileRef[] RawCrossFileRefs { get; set; } = Array.Empty<CompactRawCrossFileRef>();
        public CompactTransformFatherRef[] TransformFatherRefs { get; set; } = Array.Empty<CompactTransformFatherRef>();
        public int[] ReferencedExternalNameIds { get; set; } = Array.Empty<int>();
        public (int NodeId, int FallbackNameId)[] ShaderFallbackNames { get; set; } = Array.Empty<(int, int)>();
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
        public IReadOnlyList<AssetDependencyEdge> Edges { get; init; } = Array.Empty<AssetDependencyEdge>();
    }
}
