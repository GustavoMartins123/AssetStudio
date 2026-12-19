using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio;

public enum ScriptRecoveryKind
{
    RecoveredSource = 0,
    ApproximateDecompiled = 1,
    StructuralStub = 2,
    Unavailable = 3
}

public enum ScriptSourceOrigin
{
    Unknown = 0,
    MonoAssembly = 1,
    Il2CppDummyDll = 2,
    TypeTree = 3,
    DumpedFields = 4,
    OfficialUnityPackage = 5
}

public enum UnityProjectScriptRecoveryMode
{
    None = 0,
    RecoveredOnly = 1,
    StubsForMissing = 2,
    StubsOnly = 3
}

public sealed class UnityProjectScriptExportSummary
{
    public int ExportedScriptFiles { get; init; }
    public int ExportedAssemblies { get; init; }
    public string OutputDirectory { get; init; } = string.Empty;
    public int RecoveredSourceCount { get; init; }
    public int ApproximateDecompiledCount { get; init; }
    public int StructuralStubCount { get; init; }
    public int UnavailableCount { get; init; }
    public List<string> Warnings { get; init; } = new();
}

public sealed class UnityProjectScriptRecoverySummary
{
    public string Mode { get; init; } = "None";
    public int TotalScriptsReferenced { get; init; }
    public int OfficialUnityPackageCount { get; init; }
    public int RecoveredSourceCount { get; init; }
    public int ApproximateDecompiledCount { get; init; }
    public int StructuralStubCount { get; init; }
    public int UnavailableCount { get; init; }
    public int GeneratedStubFilesCount { get; init; }
}

public sealed class UnityProjectExportOptions
{
    public required string OutputDirectory { get; init; }
    public string SceneName { get; init; } = "Scene";
    public string ScenePath { get; init; } = string.Empty;
    public string? UnityVersion { get; init; }

    /// <summary>
    /// Unlike .glb exports, Unity projects natively preserve GameObject.m_IsActive: 0 cleanly,
    /// so inactive GameObjects are included by default.
    /// </summary>
    public bool IncludeInactive { get; init; } = true;

    public bool ExportMeshes { get; init; } = true;
    public bool ExportTextures { get; init; } = true;
    public bool ExportMaterials { get; init; } = true;
    public bool ExportComputeShaders { get; init; } = true;
    public bool IncludeComputeShaderDisassembly { get; init; } = false;
    public UnityProjectRenderPipelineMode TargetRenderPipeline { get; init; } = UnityProjectRenderPipelineMode.BuiltIn;
    public bool ExportMonoBehaviours { get; init; } = true;
    public bool ExportTerrains { get; init; } = true;
    public UnityTerrainExportMode TerrainExportMode { get; init; } = UnityTerrainExportMode.ConvertedMesh;
    public bool ExportColliders { get; init; } = true;
    public bool ExportColliderAuxiliaryMeshes { get; init; } = false;
    public bool ExportUiComponents { get; init; } = true;
    public bool ExportParticleSystems { get; init; } = true;
    /// <summary>
    /// Opt-in export for physics components (<c>Rigidbody</c> and Unity Joint components).
    /// Defaults to <c>false</c> to preserve lazy local-component filtering and byte-pinned roundtrip fixtures.
    /// </summary>
    public bool ExportPhysicsComponents { get; init; } = false;
    public bool ExportNavigationComponents { get; init; } = true;
    public bool ExportVfxGraphComponents { get; init; } = true;
    public bool ExportUiToolkitComponents { get; init; } = true;
    public bool ExportPlayableDirectors { get; init; } = true;
    public IReadOnlyList<UnityTimelineDescriptor>? Timelines { get; init; }
    public bool ExportPrefabInstances { get; init; } = true;
    public IReadOnlyList<UnityPrefabInstanceDescriptor>? PrefabInstances { get; init; }
    public UnityPrefabVariantSource? PrefabVariantSource { get; init; }
    public IReadOnlyList<AssetStudio.Object>? NavMeshDataObjects { get; init; }
    public int? TargetLodLevel { get; init; } = null;
    public bool AlsoBuildUnityPackage { get; init; } = false;
    public string? UnityPackageOutputPath { get; init; } = null;
    public bool WriteManifest { get; init; } = true;
    public bool RelativeManifestPaths { get; init; }
    public IReadOnlyList<Material> SelectedMaterials { get; init; } = [];
    public IReadOnlyList<Texture2D> SelectedTextures { get; init; } = [];
    public IReadOnlyList<ComputeShader> SelectedComputeShaders { get; init; } = [];

    public int MaxTerrainGridResolution { get; init; } = TerrainMeshConverter.DefaultMaxGridResolution;
    public int MaxTerrainBakedTextureSize { get; init; } = TerrainMeshConverter.DefaultMaxBakedTextureSize;

    /// <summary>
    /// Optional hook called with the target Assets/Scripts directory so managed scripts can be exported
    /// using the exact same deterministic MonoScript GUIDs referenced by the generated .unity scene.
    /// </summary>
    public Func<string, CancellationToken, UnityProjectScriptExportSummary?>? IncludeScriptsCallback { get; init; }

    /// <summary>
    /// Controls how custom MonoBehaviour scripts are recovered or stubbed into Assets/Scripts.
    /// Defaults to <see cref="UnityProjectScriptRecoveryMode.None"/> to preserve existing project output when scripts are not requested.
    /// </summary>
    public UnityProjectScriptRecoveryMode ScriptRecoveryMode { get; init; } = UnityProjectScriptRecoveryMode.None;

    /// <summary>
    /// Opt-in shorthand enabling structural MonoBehaviour stub generation for missing custom scripts
    /// when <see cref="ScriptRecoveryMode"/> is <see cref="UnityProjectScriptRecoveryMode.None"/>.
    /// </summary>
    public bool GenerateMonoBehaviourStubs { get; init; } = false;

    /// <summary>
    /// Optional IL2CPP DummyDll directory inspected metadata-only (never executed) for structural MonoBehaviour stub fields.
    /// </summary>
    public string? Il2CppDummyDllDirectory { get; init; }

    /// <summary>
    /// Optional Mono Managed assemblies directory inspected metadata-only (never executed) when generating structural stubs.
    /// </summary>
    public string? ManagedAssembliesDirectory { get; init; }

    /// <summary>
    /// When true, runs multi-resolution Canvas/CanvasScaler/RectTransform/TextMeshPro layout validation
    /// and emits <see cref="UnityProjectExportManifest.UiValidationReport"/>.
    /// </summary>
    public bool ValidateMultiResolutionUi { get; init; } = false;

    /// <summary>
    /// Optional custom viewport resolutions for multi-resolution UI validation (unbounded).
    /// When null or empty, <see cref="UiMultiResolutionValidator.StandardResolutions"/> is used.
    /// </summary>
    public IReadOnlyList<UiViewportResolution>? UiValidationResolutions { get; init; }

    public Func<Renderer, Mesh?>? MeshResolver { get; init; }
    public Func<Renderer, Mesh, int, Material?>? MaterialResolver { get; init; }
    public Func<Material, string, PPtr<Texture>?, Texture2D?>? TextureResolver { get; init; }
    public AssemblyLoader? AssemblyLoader { get; init; }
    public Func<MonoBehaviour, OrderedDictionary?>? MonoBehaviourFieldProvider { get; init; }
    public Func<AssetStudio.Object, OrderedDictionary?>? ColliderFieldProvider { get; init; }
    public Func<AssetStudio.Object, OrderedDictionary?>? NativeObjectFieldProvider { get; init; }
    public Func<SerializedFile, int, long, AssetStudio.Object?>? ObjectResolver { get; init; }

    public IReadOnlyList<string>? AdditionalSceneNames { get; init; }
    public IReadOnlyList<string>? ResolvedDependencies { get; init; }
    public IReadOnlyList<string>? MissingDependencies { get; init; }
    public IReadOnlyList<SceneScriptSpawnAttachment>? ScriptSpawnAttachments { get; init; }
    public int MaxScriptSpawnInstances { get; init; } = 512;

    /// <summary>
    /// Maximum nesting depth when serializing MonoBehaviour YAML fields (protects against pathological/corrupted graphs).
    /// Any field reaching this limit is explicitly recorded in <see cref="UnityProjectExportResult.TruncationDiagnostics"/>.
    /// </summary>
    public int MaxYamlSerializationDepth { get; init; } = 64;

    /// <summary>
    /// Optional cap on elements per collection/dictionary in MonoBehaviour YAML export.
    /// 0 (default) streams all elements with zero truncation. Positive values cap output and record explicit truncation diagnostics.
    /// </summary>
    public int MaxYamlCollectionElements { get; init; } = 0;

    /// <summary>
    /// Optional cap on bytes written for byte[] fields in MonoBehaviour YAML export.
    /// 0 (default) streams the entire byte array in chunks with zero truncation. Positive values cap output and record explicit truncation diagnostics.
    /// </summary>
    public int MaxYamlByteArrayLength { get; init; } = 0;

    /// <summary>
    /// Optional concurrency limit for streaming texture decode/encode during Unity project export.
    /// When null or &lt;= 0, uses the default conservative limit (<see cref="UnityProjectExporterService.TextureExportMaxLiveBitmaps"/>).
    /// Live decoded RGBA payload memory remains strictly bounded regardless of worker count.
    /// </summary>
    public int? MaxTextureExportParallelism { get; init; }

    /// <summary>
    /// When true, rethrows <see cref="OperationCanceledException"/> on cancellation instead of returning
    /// a <see cref="UnityProjectExportResult"/> with <see cref="ExportOutcomeStatus.Cancelled"/>.
    /// </summary>
    public bool ThrowOnCancellation { get; init; } = false;
}

public sealed class UnityProjectTruncationDiagnostic
{
    public string AssetName { get; init; } = string.Empty;
    public string AssetType { get; init; } = "MonoBehaviour";
    public string SourceFile { get; init; } = string.Empty;
    public long PathId { get; init; }
    public string FieldPath { get; init; } = string.Empty;
    public string LimitKind { get; init; } = string.Empty;
    public int LimitValue { get; init; }
    public int TotalCount { get; init; }
    public int OmittedCount { get; init; }
}

public sealed class UnityProjectShaderReference
{
    public string ShaderName { get; init; } = string.Empty;
    public int UsageCount { get; init; }
    public bool IsCustom { get; init; }
    public string ShaderFamily { get; init; } = string.Empty;
    public string MappedTargetShader { get; init; } = string.Empty;
    public bool PreservedNativeShader { get; init; }
}

public sealed class UnityProjectScriptReference
{
    public string Assembly { get; init; } = string.Empty;
    public string Namespace { get; init; } = string.Empty;
    public string ClassName { get; init; } = string.Empty;
    public string DeterministicGuid { get; init; } = string.Empty;
    public int InstanceCount { get; init; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ScriptRecoveryKind RecoveryKind { get; init; } = ScriptRecoveryKind.Unavailable;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ScriptSourceOrigin SourceOrigin { get; init; } = ScriptSourceOrigin.Unknown;

    public string? RelativeAssetPath { get; init; }
    public int FieldCount { get; init; }
}

public sealed class UnityProjectExportStatistics
{
    public int GameObjects { get; init; }
    public int ActiveGameObjects { get; init; }
    public int InactiveGameObjects { get; init; }
    public int Transforms { get; init; }
    public int MeshFilters { get; init; }
    public int MeshRenderers { get; init; }
    public int SkinnedMeshRenderers { get; init; }
    public int ShadowsOnlyRenderers { get; init; }
    public int Cameras { get; init; }
    public int Lights { get; init; }
    public int LODGroups { get; init; }
    public int Colliders { get; init; }
    public int Terrains { get; init; }
    public int NativeTerrains { get; init; }
    public int TerrainLayers { get; init; }
    public int PrefabInstances { get; init; }
    public int PrefabVariants { get; init; }
    public int Rigidbodies { get; init; }
    public int Joints { get; init; }
    public int NavMeshDataAssets { get; init; }
    public int NavMeshComponents { get; init; }
    public int VisualEffects { get; init; }
    public int VisualEffectAssets { get; init; }
    public int UiDocuments { get; init; }
    public int UiToolkitAssets { get; init; }
    public int TmpAssets { get; init; }
    public int MonoBehaviours { get; init; }
    public int Canvases { get; init; }
    public int CanvasGroups { get; init; }
    public int CanvasRenderers { get; init; }
    public int ParticleSystems { get; init; }
    public int ParticleSystemRenderers { get; init; }
    public int PlayableDirectors { get; init; }
    public int TimelineAssets { get; init; }
    public int TimelineTracks { get; init; }
    public int TimelineClips { get; init; }
    public int UniqueMeshes { get; init; }
    public int UniqueMaterials { get; init; }
    public int UniqueTextures { get; init; }
    public int UniqueSprites { get; init; }
    public int UniqueFonts { get; init; }
    public int UniqueAnimationClips { get; init; }
    public int UniqueAudioClips { get; init; }
    public int UniqueComputeShaders { get; init; }
    public int ColliderMeshesExported { get; init; }
    public int LodGroupsFiltered { get; init; }
    public int RenderersSkippedByLodFilter { get; init; }
}

public sealed class UnityProjectExportManifest
{
    public ExportOutcomeStatus Status { get; init; } = ExportOutcomeStatus.Completed;
    public string ExporterVersion { get; init; } = string.Empty;
    public string CommitHash { get; init; } = string.Empty;
    public string BuildChannel { get; init; } = string.Empty;
    public string SceneName { get; init; } = string.Empty;
    public string ScenePath { get; init; } = string.Empty;
    public string UnityVersion { get; init; } = string.Empty;
    public string ExportTimestampUtc { get; init; } = string.Empty;
    public long ElapsedMs { get; init; }
    public string OutputDirectory { get; init; } = string.Empty;
    public string SceneFilePath { get; init; } = string.Empty;
    public string? PrefabFilePath { get; init; }
    public string? UnityPackagePath { get; init; }
    public SortedDictionary<string, string> Options { get; init; } = new(StringComparer.Ordinal);
    public List<string> AdditionalScenes { get; init; } = new();
    public List<UnityAdditiveSceneManifestEntry> AdditiveScenes { get; init; } = new();
    public SortedDictionary<string, List<string>> SharedCrossSceneDependencies { get; init; } = new(StringComparer.Ordinal);
    public List<UnityProjectTerrainExportEntry> TerrainExports { get; init; } = new();
    public List<UnityProjectTimelineExportEntry> TimelineExports { get; init; } = new();
    public List<string> PrefabLineageNotes { get; init; } = new();
    public UnityProjectExportStatistics Statistics { get; init; } = new();
    public SortedDictionary<int, string> LayersUsed { get; init; } = new();
    public string DetectedRenderPipeline { get; init; } = "BuiltIn";
    public string EffectiveRenderPipeline { get; init; } = "BuiltIn";
    public UnityProjectMaterialPipelineSummary MaterialPipelineSummary { get; init; } = new();
    public List<UnityProjectShaderReference> ShadersReferenced { get; init; } = new();
    public List<UnityProjectComputeShaderEntry> ComputeShaders { get; init; } = new();
    public List<UnityProjectScriptReference> ScriptsReferenced { get; init; } = new();
    public List<string> ResolvedDependencies { get; init; } = new();
    public List<string> MissingDependencies { get; init; } = new();
    public List<SceneExportMissingAsset> MissingAssets { get; init; } = new();
    public bool IsPartial { get; init; }
    public List<UnityProjectTruncationDiagnostic> TruncationDiagnostics { get; init; } = new();
    public List<ExportDiagnostic> Diagnostics { get; init; } = new();
    public UnityProjectScriptExportSummary? ScriptExportSummary { get; init; }
    public UnityProjectScriptRecoverySummary ScriptRecoverySummary { get; init; } = new();
    public UiMultiResolutionValidationReport? UiValidationReport { get; init; }
}

public sealed class UnityProjectExportResult
{
    public bool Success { get; init; }
    public ExportOutcomeStatus Status { get; init; } = ExportOutcomeStatus.Completed;
    public bool IsPartial { get; init; }
    public string OutputDirectory { get; init; } = string.Empty;
    public string SceneFilePath { get; init; } = string.Empty;
    public string? PrefabFilePath { get; init; }
    public string? UnityPackagePath { get; init; }
    public string? ManifestPath { get; init; }
    public UnityProjectExportManifest? Manifest { get; init; }
    public ExportReport? Report { get; init; }
    public List<UnityProjectTruncationDiagnostic> TruncationDiagnostics { get; init; } = new();
    public string SceneName { get; init; } = string.Empty;
    public string SummaryMessage { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Exports a Unity scene graph directly into an openable Unity project directory containing valid
/// Unity YAML 1.1 scene (.unity), materials (.mat), meshes (.fbx), textures (.png), .meta files with
/// deterministic GUIDs, ProjectSettings (ProjectVersion.txt &amp; TagManager.asset), and ExportManifest.json.
/// </summary>
public sealed partial class UnityProjectExporterService
{
    private const int FileStreamBufferSize = 65_536;
    private const int SceneStreamWriterCharBufferSize = 16_384;
    private const int SmallFileStreamBufferSize = 8_192;
    private const int SmallStreamWriterCharBufferSize = 4_096;
    private const int MaxLiveTextureBatchCount = 4;
    private const long MaxLiveTextureBatchBytes = 64L * 1024 * 1024;
    private const int MeshExportBatchSize = 4;
    private const long MeshReleaseGcThresholdBytes = 128L * 1024 * 1024;
    private const int MaxSanitizedFileNameLength = 96;
    private const string DefaultFallbackUnityVersion = "2022.3.0f1";

    internal const int TextureExportMaxLiveBitmaps = MaxLiveTextureBatchCount;
    internal const int MeshExportMaxBatchSize = MeshExportBatchSize;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> MonoBehaviourHeaderFields = new(StringComparer.Ordinal)
    {
        "m_ObjectHideFlags",
        "m_CorrespondingSourceObject",
        "m_PrefabInstance",
        "m_PrefabAsset",
        "m_GameObject",
        "m_Enabled",
        "m_EditorHideFlags",
        "m_Script",
        "m_Name",
        "m_EditorClassIdentifier"
    };

    private static readonly Dictionary<string, int> BuiltInUnityShaderFileIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Standard"] = 46,
        ["Standard (Specular setup)"] = 45,
        ["Unlit/Color"] = 10750,
        ["Unlit/Texture"] = 10751,
        ["Unlit/Transparent"] = 10752,
        ["Sprites/Default"] = 10753,
        ["UI/Default"] = 10770,
        ["Particles/Standard Unlit"] = 10753,
        ["Particles/Standard Surface"] = 46,
        ["Universal Render Pipeline/Particles/Unlit"] = 10753,
        ["Universal Render Pipeline/Particles/Lit"] = 46,
        ["Legacy Shaders/Particles/Additive"] = 10753,
        ["Legacy Shaders/Particles/Alpha Blended"] = 10753,
        ["Particles/Additive"] = 10753,
        ["Particles/Alpha Blended"] = 10753,
        ["Mobile/Particles/Additive"] = 10753,
        ["Mobile/Particles/Alpha Blended"] = 10753,
        ["Legacy Shaders/Diffuse"] = 7,
        ["Diffuse"] = 7
    };

    private static readonly string[] UnityBuiltInLayers =
    {
        "Default",
        "TransparentFX",
        "Ignore Raycast",
        "",
        "Water",
        "UI",
        "",
        ""
    };

    // Shared Deterministic GUID Contract (delegated to UnityProjectGuidUtility)

    public static string ComputeMonoScriptGuid(string? assemblyName, string? ns, string? className)
        => UnityProjectGuidUtility.ComputeScriptGuid(assemblyName, ns, className);

    public static string ComputeUnityAssetGuid(string assetKind, string? serializedFileName, long pathId, string? fallbackKey = null)
        => UnityProjectGuidUtility.ComputeAssetGuid(assetKind, serializedFileName, pathId, fallbackKey);

    public static string SanitizeFileName(string? rawName, string fallback = "Asset")
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return fallback;
        }

        var trimmed = rawName.Trim();
        // Strip any path segments so traversal sequences like "../../evil" never survive.
        var lastSep = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        if (lastSep >= 0)
        {
            trimmed = trimmed[(lastSep + 1)..];
        }

        var sb = new StringBuilder(trimmed.Length);
        var invalidChars = InvalidFileNameChars;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c < 0x20 || c == '/' || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|' || Array.IndexOf(invalidChars, c) >= 0)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(c);
            }
        }

        var cleaned = sb.ToString().Replace("..", "_", StringComparison.Ordinal).Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return fallback;
        }

        if (cleaned.Length > MaxSanitizedFileNameLength)
        {
            cleaned = cleaned[..MaxSanitizedFileNameLength].TrimEnd('.', ' ');
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                return fallback;
            }
        }

        var stemBeforeDot = cleaned.Contains('.') ? cleaned[..cleaned.IndexOf('.')] : cleaned;
        if (WindowsReservedNames.Contains(cleaned) || WindowsReservedNames.Contains(stemBeforeDot))
        {
            cleaned = "_" + cleaned;
        }

        return cleaned;
    }

    // Main Export Entrypoints (Scene & Standalone Prefab)

    public UnityProjectExportResult ExportSceneToUnityProject(
        IReadOnlyList<GameObject> rootGameObjects,
        UnityProjectExportOptions options,
        Action<int, int, string>? progressCallback = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.OutputDirectory))
        {
            return BuildFailureResult(
                isPrefabExport: false,
                options,
                outputDir: string.Empty,
                sceneName: options.SceneName,
                errorMessage: "Output directory must not be empty.",
                elapsedMs: 0);
        }

        if (rootGameObjects == null || rootGameObjects.Count == 0)
        {
            return BuildFailureResult(
                isPrefabExport: false,
                options,
                outputDir: options.OutputDirectory,
                sceneName: options.SceneName,
                errorMessage: "No GameObjects were found in the selected scene.",
                elapsedMs: 0);
        }

        var safeSceneName = SanitizeFileName(options.SceneName, "Scene");
        return ExportUnityProjectCore(
            rootGameObjects,
            options,
            isPrefabExport: false,
            safePrimaryName: safeSceneName,
            prefabRoot: null,
            progressCallback,
            cancellationToken);
    }

    public UnityProjectExportResult ExportPrefabToUnityProject(
        GameObject prefabRoot,
        UnityProjectExportOptions options,
        Action<int, int, string>? progressCallback = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var rawPrefabName = (!string.IsNullOrWhiteSpace(options.SceneName)
            && !string.Equals(options.SceneName, "Scene", StringComparison.Ordinal))
            ? options.SceneName
            : (!string.IsNullOrWhiteSpace(prefabRoot?.m_Name) ? prefabRoot.m_Name : "Prefab");
        var safePrefabName = SanitizeFileName(rawPrefabName, "Prefab");

        if (string.IsNullOrWhiteSpace(options.OutputDirectory))
        {
            return BuildFailureResult(
                isPrefabExport: true,
                options,
                outputDir: string.Empty,
                sceneName: safePrefabName,
                errorMessage: "Output directory must not be empty.",
                elapsedMs: 0);
        }

        if (prefabRoot == null)
        {
            return BuildFailureResult(
                isPrefabExport: true,
                options,
                outputDir: options.OutputDirectory,
                sceneName: safePrefabName,
                errorMessage: "Prefab root GameObject must not be null.",
                elapsedMs: 0);
        }

        return ExportUnityProjectCore(
            new[] { prefabRoot },
            options,
            isPrefabExport: true,
            safePrimaryName: safePrefabName,
            prefabRoot: prefabRoot,
            progressCallback,
            cancellationToken);
    }

    private UnityProjectExportResult ExportUnityProjectCore(
        IReadOnlyList<GameObject> rootGameObjects,
        UnityProjectExportOptions options,
        bool isPrefabExport,
        string safePrimaryName,
        GameObject? prefabRoot,
        Action<int, int, string>? progressCallback,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var rootDirFull = Path.GetFullPath(options.OutputDirectory);
        var rootDirWithSep = rootDirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        ExportState? state = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(rootDirFull);

            var projectSettingsDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(rootDirFull, "ProjectSettings"));
            var assetsDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(rootDirFull, "Assets"));
            var primaryContainerFolderName = isPrefabExport ? "Prefabs" : "Scenes";
            var primaryContainerDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, primaryContainerFolderName));
            var materialsDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Materials"));
            var meshesDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Meshes"));
            var texturesDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Textures"));

            state = new ExportState(
                rootDirWithSep,
                options,
                prefabRoot,
                trackScriptSpawnAnchors: !isPrefabExport && options.ScriptSpawnAttachments is { Count: > 0 });
            var unityVersion = DetectUnityVersion(rootGameObjects, options.UnityVersion);

            // Pass 0: Shared LODGroup filtering pre-pass (reuses ModelConverter.ComputeLodGroupExclusions).
            if (options.TargetLodLevel.HasValue)
            {
                progressCallback?.Invoke(3, 100, $"Inspecting LODGroups for LOD{Math.Max(0, options.TargetLodLevel.Value)} filtering...");
                var lodExclusions = ModelConverter.ComputeLodGroupExclusions(
                    rootGameObjects,
                    targetLodLevel: Math.Max(0, options.TargetLodLevel.Value),
                    includeInactive: options.IncludeInactive,
                    cancellationToken: cancellationToken);
                state.LodExclusions = lodExclusions;
                state.LodGroupsFiltered = lodExclusions.FilteredLodGroupCount;
            }

            // Pass 1: Traverse hierarchy iteratively, assign deterministic positive fileIDs, and index all unique assets.
            progressCallback?.Invoke(8, 100, $"Indexing {(isPrefabExport ? "prefab" : "scene")} '{safePrimaryName}' hierarchy...");
            CollectSceneGraph(rootGameObjects, state, cancellationToken);
            DiscoverSceneLevelExtendedAssets(rootGameObjects, state, cancellationToken);
            RegisterExplicitTimelineDescriptors(state);
            AttachOnDemandTimelineBindingComponents(state);
            if ((!options.ExportMaterials && options.SelectedMaterials.Count > 0)
                || (!options.ExportTextures && options.SelectedTextures.Count > 0)
                || (!options.ExportComputeShaders && options.SelectedComputeShaders.Count > 0))
                throw new InvalidDataException("Selected materials, textures, or compute shaders cannot be included with their export disabled.");
            foreach (var material in options.SelectedMaterials)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RegisterMaterialAsset(material, state);
            }
            foreach (var texture in options.SelectedTextures)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RegisterTextureAsset(texture, false, state);
            }
            foreach (var computeShader in options.SelectedComputeShaders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RegisterComputeShaderAsset(computeShader, state);
            }
            DiscoverSceneLevelComputeShaders(rootGameObjects, state, cancellationToken);
            if (!isPrefabExport && options.ScriptSpawnAttachments is { Count: > 0 })
            {
                AttachScriptSpawnedSubtrees(options.ScriptSpawnAttachments, state, cancellationToken);
            }

            if (state.SceneNodes.Count == 0)
            {
                sw.Stop();
                return BuildFailureResult(
                    isPrefabExport,
                    options,
                    rootDirFull,
                    safePrimaryName,
                    $"No GameObjects remained after filtering '{safePrimaryName}'.",
                    sw.ElapsedMilliseconds,
                    state);
            }

            if (options.ExportPrefabInstances && state.PrefabInstanceCount == 0 && state.PrefabVariantCount == 0)
            {
                state.RecordDiagnostic(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Info,
                    Outcome = ExportItemOutcome.Exported,
                    Code = "StrippedPrefabLineage",
                    AssetName = safePrimaryName,
                    AssetType = isPrefabExport ? "Prefab" : "Scene",
                    Message = "Source serialized data contained no PrefabInstance (ClassID 1001) lineage; compiled player builds discard editor prefab links, so objects were reconstructed as standalone hierarchy nodes."
                });
            }

            // Pass 1b: Resolve target render pipeline (BuiltIn / Auto / URP / HDRP) from collected materials & terrains.
            state.UnityVersion = unityVersion;
            ResolveRenderPipelineForState(state);

            // Pass 2a: Write ProjectSettings, Packages/manifest.json (when UI/Particles/SRP used) & folder .meta files.
            progressCallback?.Invoke(15, 100, "Writing ProjectSettings and folder metadata...");
            WriteProjectVersionTxt(rootDirWithSep, Path.Combine(projectSettingsDir, "ProjectVersion.txt"), unityVersion);
            WriteTagManagerAsset(rootDirWithSep, Path.Combine(projectSettingsDir, "TagManager.asset"), state);
            if (RequiresPackagesManifest(state))
            {
                var packagesDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(rootDirFull, "Packages"));
                WritePackagesManifestJson(rootDirWithSep, packagesDir, state);
                WriteExtendedPackagesManifestEntries(rootDirWithSep, packagesDir, state);
            }
            WriteFolderMeta(rootDirWithSep, Path.Combine(assetsDir, primaryContainerFolderName + ".meta"), primaryContainerFolderName);
            WriteFolderMeta(rootDirWithSep, Path.Combine(assetsDir, "Materials.meta"), "Materials");
            WriteFolderMeta(rootDirWithSep, Path.Combine(assetsDir, "Meshes.meta"), "Meshes");
            WriteFolderMeta(rootDirWithSep, Path.Combine(assetsDir, "Textures.meta"), "Textures");

            // Pass 2b: Export unique Textures (.png + .png.meta), Sprites (.png + Sprite .meta), and Fonts (.ttf/.otf).
            if (options.ExportTextures && (state.TexturesToExport.Count > 0 || state.TerrainAssets.Count > 0 || state.NativeTerrainAssets.Count > 0))
            {
                progressCallback?.Invoke(25, 100, $"Exporting {state.TexturesToExport.Count:N0} texture(s)...");
                ExportTextures(state, texturesDir, cancellationToken);
                foreach (var texture in options.SelectedTextures)
                    if (!state.TexturesByRef[texture].Exported)
                        throw new InvalidDataException($"Cannot write selected texture '{texture.m_Name}' ({texture.m_PathID}).");
            }
            if (options.ExportTextures && state.SpritesToExport.Count > 0)
            {
                progressCallback?.Invoke(35, 100, $"Exporting {state.SpritesToExport.Count:N0} sprite(s)...");
                ExportSprites(state, assetsDir, cancellationToken);
                SkiaSharp.SKGraphics.PurgeAllCaches();
            }
            if (options.ExportUiComponents && state.FontsToExport.Count > 0)
            {
                progressCallback?.Invoke(40, 100, $"Exporting {state.FontsToExport.Count:N0} font(s)...");
                ExportFonts(state, assetsDir, cancellationToken);
            }

            // Pass 2c: Export unique Meshes (.obj + .obj.meta).
            if (options.ExportMeshes && state.MeshesToExport.Count > 0)
            {
                progressCallback?.Invoke(45, 100, $"Exporting {state.MeshesToExport.Count:N0} mesh(es)...");
                ExportMeshes(state, meshesDir, cancellationToken);
            }

            // Pass 2d: Export unique Terrains (converted mesh .fbx + baked splatmap .png + .mat, and/or streaming native TerrainData .asset + .terrainlayer).
            if (options.ExportTerrains && state.TerrainAssets.Count > 0)
            {
                progressCallback?.Invoke(58, 100, $"Exporting {state.TerrainAssets.Count:N0} terrain(s)...");
                ExportTerrains(state, meshesDir, texturesDir, materialsDir, cancellationToken);
                SkiaSharp.SKGraphics.PurgeAllCaches();
            }
            if (options.ExportTerrains && (state.NativeTerrainAssets.Count > 0 || state.TerrainLayersToExport.Count > 0))
            {
                progressCallback?.Invoke(62, 100, $"Streaming {state.NativeTerrainAssets.Count:N0} native TerrainData asset(s)...");
                ExportNativeTerrains(state, assetsDir, texturesDir, cancellationToken);
            }

            // Pass 2e: Export unique Materials (.mat + .mat.meta).
            if (options.ExportMaterials && state.MaterialsToExport.Count > 0)
            {
                progressCallback?.Invoke(68, 100, $"Exporting {state.MaterialsToExport.Count:N0} material(s)...");
                ExportMaterials(state, materialsDir, cancellationToken);
            }

            // Pass 2e1: Export extended assets (nested base Prefabs, NavMeshData, VFX Graph .vfx, UI Toolkit .asset/.uxml/.uss).
            ExportExtendedUnityAssets(state, assetsDir, texturesDir, meshesDir, materialsDir, cancellationToken);
            ExportTimelineAndMediaAssets(state, assetsDir, cancellationToken);

            // Pass 2e1b: Export ComputeShaders (.compute + .compute.meta + optional .disasm.txt).
            if (options.ExportComputeShaders && state.ComputeShadersToExport.Count > 0)
            {
                progressCallback?.Invoke(73, 100, $"Exporting {state.ComputeShadersToExport.Count:N0} compute shader(s)...");
                ExportComputeShaders(state, assetsDir, cancellationToken);
                foreach (var computeShader in options.SelectedComputeShaders)
                    if (!state.ComputeShadersByRef[computeShader].Exported)
                        throw new InvalidDataException($"Cannot write selected compute shader '{computeShader.m_Name}' ({computeShader.m_PathID}).");
            }

            // Pass 2e2: Optional Collider Auxiliary Meshes (Assets/Colliders/*.obj + .obj.meta).
            if (options.ExportColliders && options.ExportColliderAuxiliaryMeshes && state.ColliderAuxiliaryTargets.Count > 0)
            {
                progressCallback?.Invoke(75, 100, $"Exporting {state.ColliderAuxiliaryTargets.Count:N0} auxiliary collider mesh(es)...");
                ExportColliderAuxiliaryMeshes(state, assetsDir, cancellationToken);
            }

            // Pass 2f: Stream Unity YAML 1.1 Scene (.unity) or Standalone Prefab (.prefab) + .meta.
            string sceneFilePath = string.Empty;
            string? prefabFilePath = null;
            if (isPrefabExport)
            {
                progressCallback?.Invoke(82, 100, $"Streaming {safePrimaryName}.prefab...");
                prefabFilePath = EnsureConfinedPath(rootDirWithSep, Path.Combine(primaryContainerDir, safePrimaryName + ".prefab"));
                WriteUnityPrefabFile(prefabFilePath, state, cancellationToken);
                WritePrefabMetaFile(
                    EnsureConfinedPath(rootDirWithSep, prefabFilePath + ".meta"),
                    ComputeUnityAssetGuid("prefab", prefabRoot?.assetsFile?.fileName, prefabRoot?.m_PathID ?? 0, safePrimaryName));
            }
            else
            {
                progressCallback?.Invoke(82, 100, $"Streaming {safePrimaryName}.unity...");
                sceneFilePath = EnsureConfinedPath(rootDirWithSep, Path.Combine(primaryContainerDir, safePrimaryName + ".unity"));
                WriteUnitySceneFile(sceneFilePath, state, cancellationToken);
                WriteSceneMetaFile(
                    EnsureConfinedPath(rootDirWithSep, sceneFilePath + ".meta"),
                    ComputeUnityAssetGuid("scene", options.ScenePath, 0, safePrimaryName));
            }

            // Pass 2g: Optional managed C# scripts callback & structural MonoBehaviour stub generation.
            UnityProjectScriptExportSummary? scriptSummary = RunScriptRecoveryAndStubGeneration(
                rootDirFull,
                rootDirWithSep,
                assetsDir,
                options,
                state,
                progressCallback,
                cancellationToken);

            // Pass 2g2: Optional multi-resolution Canvas & TextMeshPro layout validation.
            if (options.ValidateMultiResolutionUi)
            {
                progressCallback?.Invoke(91, 100, "Validating multi-resolution Canvas & TextMeshPro layouts...");
                state.UiValidationReport = UiMultiResolutionValidator.ValidateSceneHierarchy(
                    rootGameObjects,
                    options.UiValidationResolutions,
                    options.MonoBehaviourFieldProvider,
                    options.NativeObjectFieldProvider,
                    options.ObjectResolver);
            }

            // Pass 2h: Optional unified .unitypackage packing (SCENE-13).
            string? unityPackagePath = null;
            if (options.AlsoBuildUnityPackage)
            {
                progressCallback?.Invoke(93, 100, "Packing .unitypackage archive...");
                var targetPackagePath = !string.IsNullOrWhiteSpace(options.UnityPackageOutputPath)
                    ? Path.GetFullPath(options.UnityPackageOutputPath)
                    : rootDirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".unitypackage";

                var packageExporter = new UnityPackageExporterService();
                var pkgResult = packageExporter.ExportFromUnityProjectDirectory(
                    new UnityPackageExportOptions
                    {
                        SourceProjectOrAssetsDirectory = rootDirFull,
                        OutputPackagePath = targetPackagePath,
                        IncludeScripts = true,
                        OverwriteExisting = true,
                        ThrowOnCancellation = options.ThrowOnCancellation
                    },
                    ct: cancellationToken);

                if (pkgResult.Status == ExportOutcomeStatus.Cancelled)
                {
                    sw.Stop();
                    if (options.ThrowOnCancellation)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    return BuildCancelledResult(
                        isPrefabExport,
                        options,
                        rootDirFull,
                        safePrimaryName,
                        sw.ElapsedMilliseconds,
                        state,
                        sceneFilePath,
                        prefabFilePath);
                }

                if (pkgResult.Report?.Diagnostics != null)
                {
                    foreach (var pkgDiag in pkgResult.Report.Diagnostics)
                    {
                        state.RecordDiagnostic(pkgDiag);
                    }
                }

                if (!pkgResult.Success)
                {
                    sw.Stop();
                    return BuildFailureResult(
                        isPrefabExport,
                        options,
                        rootDirFull,
                        safePrimaryName,
                        $"Unity project exported, but .unitypackage packing failed: {pkgResult.ErrorMessage}",
                        sw.ElapsedMilliseconds,
                        state,
                        sceneFilePath,
                        prefabFilePath);
                }

                unityPackagePath = pkgResult.OutputPackagePath;
            }

            sw.Stop();

            // Pass 2i: Write ExportManifest.json (SCENE-11 report).
            UnityProjectExportManifest? manifest = null;
            string? manifestPath = null;
            if (options.WriteManifest)
            {
                progressCallback?.Invoke(97, 100, "Writing ExportManifest.json...");
                manifest = BuildManifest(
                    options,
                    safePrimaryName,
                    unityVersion,
                    sw.ElapsedMilliseconds,
                    rootDirFull,
                    sceneFilePath,
                    prefabFilePath,
                    unityPackagePath,
                    state,
                    scriptSummary);
                manifestPath = EnsureConfinedPath(rootDirWithSep, Path.Combine(rootDirFull, "ExportManifest.json"));
                using (var manifestFs = new FileStream(manifestPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize))
                {
                    JsonSerializer.Serialize(manifestFs, manifest, ManifestJsonOptions);
                }
            }

            progressCallback?.Invoke(100, 100, isPrefabExport ? "Unity prefab export complete." : "Unity project export complete.");
            var stats = manifest?.Statistics ?? BuildStatistics(state);
            var unifiedDiagnostics = manifest?.Diagnostics ?? BuildUnifiedDiagnostics(state, options);
            var (skippedCount, partialCount, failedCount) = ComputeDiagnosticOutcomeCounts(state, stats, unifiedDiagnostics);
            var exportKindLabel = isPrefabExport ? "Unity prefab" : "Unity project";
            var destinationLabel = !string.IsNullOrEmpty(unityPackagePath)
                ? $"{rootDirFull} (package: {unityPackagePath})"
                : rootDirFull;
            var outcomeStatus = ExportReport.ComputeOutcomeStatus(
                exportedCount: Math.Max(1, stats.GameObjects),
                skippedCount: skippedCount,
                partialCount: partialCount,
                failedCount: failedCount);
            var isPartial = state.TruncationDiagnostics.Count > 0 || outcomeStatus == ExportOutcomeStatus.Partial;
            var truncationNote = state.TruncationDiagnostics.Count > 0
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $" [PARTIAL: {state.TruncationDiagnostics.Count:N0} truncated field(s), {state.TruncationDiagnostics.Sum(static t => t.OmittedCount):N0} omitted item(s)]")
                : (isPartial
                    ? string.Create(
                        CultureInfo.InvariantCulture,
                        $" [PARTIAL: {partialCount:N0} partial, {failedCount:N0} failed diagnostic(s)]")
                    : string.Empty);
            var summary = string.Create(
                CultureInfo.InvariantCulture,
                $"Exported {exportKindLabel} '{safePrimaryName}' ({sw.ElapsedMilliseconds:N0} ms): {stats.GameObjects:N0} GameObjects ({stats.InactiveGameObjects:N0} inactive), {stats.UniqueMeshes:N0} meshes, {stats.UniqueMaterials:N0} materials, {stats.UniqueTextures:N0} textures, {stats.Terrains:N0} terrains, {stats.MonoBehaviours:N0} scripts{truncationNote} -> {destinationLabel}");

            var buildIdentity = ExportBuildIdentity.Resolve(typeof(UnityProjectExporterService).Assembly);
            var report = new ExportReport
            {
                Operation = isPrefabExport ? "UnityPrefabExport" : "UnityProjectExport",
                Status = outcomeStatus,
                ExporterVersion = buildIdentity.DisplayVersion,
                CommitHash = buildIdentity.CommitHash,
                BuildChannel = buildIdentity.BuildChannel,
                ElapsedMs = sw.ElapsedMilliseconds,
                InputPath = options.ScenePath ?? string.Empty,
                OutputDirectory = rootDirFull,
                Options = BuildExportOptionsDictionary(options),
                ExportedCount = stats.UniqueMeshes + stats.UniqueMaterials + stats.UniqueTextures + stats.UniqueSprites + stats.UniqueFonts + stats.UniqueAnimationClips + stats.UniqueAudioClips + stats.TimelineAssets + stats.UniqueComputeShaders + stats.Terrains + stats.ColliderMeshesExported + 1,
                SkippedCount = skippedCount,
                PartialCount = partialCount,
                FailedCount = failedCount,
                CancelledCount = 0,
                MissingDependencies = manifest?.MissingDependencies ?? (options.MissingDependencies != null
                    ? options.MissingDependencies.Where(static d => !string.IsNullOrWhiteSpace(d)).OrderBy(static d => d, StringComparer.Ordinal).ToList()
                    : new List<string>()),
                Diagnostics = unifiedDiagnostics
            };

            return new UnityProjectExportResult
            {
                Success = true,
                Status = outcomeStatus,
                IsPartial = isPartial,
                OutputDirectory = rootDirFull,
                SceneFilePath = sceneFilePath,
                PrefabFilePath = prefabFilePath,
                UnityPackagePath = unityPackagePath,
                ManifestPath = manifestPath,
                Manifest = manifest,
                Report = report,
                TruncationDiagnostics = new List<UnityProjectTruncationDiagnostic>(state.TruncationDiagnostics),
                SceneName = safePrimaryName,
                SummaryMessage = summary
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            if (options.ThrowOnCancellation)
            {
                throw;
            }

            return BuildCancelledResult(
                isPrefabExport,
                options,
                rootDirFull,
                safePrimaryName,
                sw.ElapsedMilliseconds,
                state);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return BuildFailureResult(
                isPrefabExport,
                options,
                rootDirFull,
                safePrimaryName,
                ex.Message,
                sw.ElapsedMilliseconds,
                state);
        }
    }

    private static UnityProjectExportResult BuildFailureResult(
        bool isPrefabExport,
        UnityProjectExportOptions options,
        string outputDir,
        string sceneName,
        string errorMessage,
        long elapsedMs,
        ExportState? state = null,
        string sceneFilePath = "",
        string? prefabFilePath = null)
    {
        var diagnostics = state != null ? BuildUnifiedDiagnostics(state, options) : new List<ExportDiagnostic>();
        diagnostics.Add(new ExportDiagnostic
        {
            Severity = ExportDiagnosticSeverity.Error,
            Outcome = ExportItemOutcome.Failed,
            Code = "ExportError",
            AssetName = sceneName ?? string.Empty,
            AssetType = isPrefabExport ? "Prefab" : "Scene",
            Message = errorMessage ?? "Unity project export failed."
        });

        var stats = state != null ? BuildStatistics(state) : new UnityProjectExportStatistics();
        var (skippedCount, partialCount, failedCount) = ComputeDiagnosticOutcomeCounts(state, stats, diagnostics);
        var identity = ExportBuildIdentity.Resolve(typeof(UnityProjectExporterService).Assembly);
        var report = new ExportReport
        {
            Operation = isPrefabExport ? "UnityPrefabExport" : "UnityProjectExport",
            Status = ExportOutcomeStatus.Failed,
            ExporterVersion = identity.DisplayVersion,
            CommitHash = identity.CommitHash,
            BuildChannel = identity.BuildChannel,
            ElapsedMs = elapsedMs,
            InputPath = options.ScenePath ?? string.Empty,
            OutputDirectory = outputDir ?? string.Empty,
            Options = BuildExportOptionsDictionary(options),
            ExportedCount = 0,
            SkippedCount = skippedCount,
            PartialCount = partialCount,
            FailedCount = Math.Max(1, failedCount),
            CancelledCount = 0,
            MissingDependencies = options.MissingDependencies != null
                ? options.MissingDependencies.Where(static d => !string.IsNullOrWhiteSpace(d)).OrderBy(static d => d, StringComparer.Ordinal).ToList()
                : new List<string>(),
            Diagnostics = diagnostics
        };

        return new UnityProjectExportResult
        {
            Success = false,
            Status = ExportOutcomeStatus.Failed,
            IsPartial = false,
            OutputDirectory = outputDir ?? string.Empty,
            SceneFilePath = sceneFilePath,
            PrefabFilePath = prefabFilePath,
            SceneName = sceneName ?? string.Empty,
            Report = report,
            TruncationDiagnostics = state != null ? new List<UnityProjectTruncationDiagnostic>(state.TruncationDiagnostics) : new List<UnityProjectTruncationDiagnostic>(),
            SummaryMessage = report.FormatSummaryLine(),
            ErrorMessage = errorMessage
        };
    }

    private static UnityProjectExportResult BuildCancelledResult(
        bool isPrefabExport,
        UnityProjectExportOptions options,
        string outputDir,
        string sceneName,
        long elapsedMs,
        ExportState? state = null,
        string sceneFilePath = "",
        string? prefabFilePath = null)
    {
        var diagnostics = state != null ? BuildUnifiedDiagnostics(state, options) : new List<ExportDiagnostic>();
        var cancelMsg = isPrefabExport ? "Unity prefab export cancelled." : "Unity project export cancelled.";
        diagnostics.Add(new ExportDiagnostic
        {
            Severity = ExportDiagnosticSeverity.Warning,
            Outcome = ExportItemOutcome.Cancelled,
            Code = "ExportCancelled",
            AssetName = sceneName ?? string.Empty,
            AssetType = isPrefabExport ? "Prefab" : "Scene",
            Message = cancelMsg
        });

        var stats = state != null ? BuildStatistics(state) : new UnityProjectExportStatistics();
        var (skippedCount, partialCount, failedCount) = ComputeDiagnosticOutcomeCounts(state, stats, diagnostics);
        var identity = ExportBuildIdentity.Resolve(typeof(UnityProjectExporterService).Assembly);
        var exportedCount = stats.UniqueMeshes + stats.UniqueMaterials + stats.UniqueTextures + stats.UniqueSprites + stats.UniqueFonts + stats.UniqueAnimationClips + stats.UniqueAudioClips + stats.TimelineAssets + stats.UniqueComputeShaders + stats.Terrains + stats.ColliderMeshesExported;
        var report = new ExportReport
        {
            Operation = isPrefabExport ? "UnityPrefabExport" : "UnityProjectExport",
            Status = ExportOutcomeStatus.Cancelled,
            ExporterVersion = identity.DisplayVersion,
            CommitHash = identity.CommitHash,
            BuildChannel = identity.BuildChannel,
            ElapsedMs = elapsedMs,
            InputPath = options.ScenePath ?? string.Empty,
            OutputDirectory = outputDir ?? string.Empty,
            Options = BuildExportOptionsDictionary(options),
            ExportedCount = exportedCount,
            SkippedCount = skippedCount,
            PartialCount = partialCount,
            FailedCount = failedCount,
            CancelledCount = 1,
            MissingDependencies = options.MissingDependencies != null
                ? options.MissingDependencies.Where(static d => !string.IsNullOrWhiteSpace(d)).OrderBy(static d => d, StringComparer.Ordinal).ToList()
                : new List<string>(),
            Diagnostics = diagnostics
        };

        return new UnityProjectExportResult
        {
            Success = false,
            Status = ExportOutcomeStatus.Cancelled,
            IsPartial = false,
            OutputDirectory = outputDir ?? string.Empty,
            SceneFilePath = sceneFilePath,
            PrefabFilePath = prefabFilePath,
            SceneName = sceneName ?? string.Empty,
            Report = report,
            TruncationDiagnostics = state != null ? new List<UnityProjectTruncationDiagnostic>(state.TruncationDiagnostics) : new List<UnityProjectTruncationDiagnostic>(),
            SummaryMessage = report.FormatSummaryLine(),
            ErrorMessage = cancelMsg
        };
    }

    private static (int SkippedCount, int PartialCount, int FailedCount) ComputeDiagnosticOutcomeCounts(
        ExportState? state,
        UnityProjectExportStatistics stats,
        IReadOnlyList<ExportDiagnostic> diagnostics)
    {
        int diagSkipped = 0;
        int diagPartial = 0;
        int diagFailed = 0;
        for (int i = 0; i < diagnostics.Count; i++)
        {
            switch (diagnostics[i].Outcome)
            {
                case ExportItemOutcome.Skipped:
                    diagSkipped++;
                    break;
                case ExportItemOutcome.Partial:
                    diagPartial++;
                    break;
                case ExportItemOutcome.Failed:
                    diagFailed++;
                    break;
            }
        }

        int skippedCount = stats.RenderersSkippedByLodFilter + diagSkipped;
        int partialCount = state != null
            ? Math.Max(diagPartial, state.TruncationDiagnostics.Count + state.MissingAssets.Count)
            : diagPartial;
        return (skippedCount, partialCount, diagFailed);
    }

    // Internal State & Asset Tracking Models

    private sealed class SceneNodeRecord
    {
        public required GameObject GameObject { get; init; }
        public required long GameObjectFileId { get; init; }
        public Transform? Transform { get; init; }
        public long TransformFileId { get; init; }
        public int RootOrder { get; set; }
        public long? OverrideFatherFileId { get; init; }
        public Vector3? OverrideLocalPosition { get; init; }
        public Quaternion? OverrideLocalRotation { get; init; }
        public Vector3? OverrideLocalScale { get; init; }
        public List<long>? ExtraChildTransformFileIds { get; set; }
        public long? PrefabInstanceFileId { get; set; }
        public string? PrefabAssetGuid { get; set; }
        public string? CorrespondingSourceGuid { get; set; }
        public long CorrespondingSourceFileId { get; set; }
        public List<ExportedComponentRecord> Components { get; } = new();
    }

    private enum ExportedComponentKind
    {
        Transform,
        RectTransform,
        MeshFilter,
        MeshRenderer,
        SkinnedMeshRenderer,
        Camera,
        Light,
        LODGroup,
        BoxCollider,
        SphereCollider,
        CapsuleCollider,
        MeshCollider,
        TerrainCollider,
        MonoBehaviour,
        TerrainMeshFilter,
        TerrainMeshRenderer,
        TerrainNative,
        Canvas,
        CanvasGroup,
        CanvasRenderer,
        ParticleSystem,
        ParticleSystemRenderer,
        Rigidbody,
        Rigidbody2D,
        FixedJoint,
        HingeJoint,
        SpringJoint,
        CharacterJoint,
        ConfigurableJoint,
        NavMeshAgent,
        NavMeshObstacle,
        OffMeshLink,
        VisualEffect,
        PlayableDirector,
        Animator,
        AudioSource
    }

    private sealed class ExportedComponentRecord
    {
        public required ExportedComponentKind Kind { get; init; }
        public required long FileId { get; init; }
        public required long OwnerGameObjectFileId { get; init; }
        public string OwnerGameObjectName { get; init; } = string.Empty;
        public SceneNodeRecord? OwnerNode { get; init; }
        public AssetStudio.Object? SourceObject { get; init; }
        public ExportedMeshAsset? ResolvedMesh { get; init; }
        public ExportedMeshAsset?[]? ExtraResolvedMeshes { get; init; }
        public List<ExportedMaterialAsset?>? ResolvedMaterials { get; init; }
        public ExportedTerrainAsset? ResolvedTerrain { get; init; }
        public ExportedNativeTerrainAsset? ResolvedNativeTerrain { get; set; }
        public ExportedVfxAsset? ResolvedVfxAsset { get; init; }
        public ExportedPlayableDirectorData? PlayableDirectorData { get; init; }
        public AnimatorLinks? AnimatorLinks { get; init; }
        public string? MonoScriptGuid { get; init; }
        public bool IsBuiltInUiDocument { get; init; }
    }

    private sealed class ExportedMeshAsset
    {
        public required Mesh Mesh { get; init; }
        public required string Guid { get; init; }
        public required string SafeName { get; init; }
        public bool RequiresSkinning { get; set; }
        public int MaxSkinBoneCount { get; set; }
        public bool[]? CachedActiveSkinBoneMask { get; set; }
        public bool Exported { get; set; }
    }

    private sealed class ExportedTextureAsset
    {
        public required Texture2D Texture { get; init; }
        public required string Guid { get; init; }
        public required string SafeName { get; init; }
        public bool IsNormalMap { get; set; }
        public bool IsLinear { get; set; }
        public bool Exported { get; set; }
    }

    private sealed class ExportedMaterialAsset
    {
        public required Material Material { get; init; }
        public required string Guid { get; init; }
        public required string SafeName { get; init; }
        public string OriginalShaderName { get; set; } = string.Empty;
        public UnityProjectRenderPipelineMode SourcePipeline { get; set; } = UnityProjectRenderPipelineMode.BuiltIn;
        public string MappedTargetShader { get; set; } = "Standard";
        public bool PreservedNativeShader { get; set; }
        public bool FallbackToStandard { get; set; }
        public bool HadKeywords { get; set; }
        public bool HadNativeTextureSlots { get; set; }
        public bool Exported { get; set; }
        public List<(string PropName, ExportedTextureAsset? Texture, Vector2 Scale, Vector2 Offset)> ResolvedTexEnvs { get; } = new();
    }

    private sealed class ExportedTerrainAsset
    {
        public required Terrain Terrain { get; init; }
        public required TerrainData TerrainData { get; init; }
        public required string SafeName { get; init; }
        public required string MeshGuid { get; init; }
        public required string MaterialGuid { get; init; }
        public required string TextureGuid { get; init; }
        public required string NormalTextureGuid { get; init; }
        public required string MaskTextureGuid { get; init; }
        public bool HasExportedMesh { get; set; }
        public bool HasBakedTexture { get; set; }
        public bool HasBakedNormalTexture { get; set; }
        public bool HasBakedMaskTexture { get; set; }
        public bool IsFallbackFromNative { get; set; }
        public string? FallbackReason { get; set; }
    }

    private sealed class ScriptUsageCounter
    {
        public required string Assembly { get; init; }
        public required string Namespace { get; init; }
        public required string ClassName { get; init; }
        public required string Guid { get; init; }
        public bool IsOfficialUnityPackage { get; init; }
        public MonoBehaviour? SampleBehaviour { get; set; }
        public MonoScript? SampleScript { get; set; }
        public ScriptRecoveryKind RecoveryKind { get; set; } = ScriptRecoveryKind.Unavailable;
        public ScriptSourceOrigin SourceOrigin { get; set; } = ScriptSourceOrigin.Unknown;
        public string? RelativeAssetPath { get; set; }
        public int FieldCount { get; set; }
        public int Count { get; set; }
    }

    private sealed class ColliderAuxiliaryTarget
    {
        public required string OwnerGameObjectName { get; init; }
        public required AssetStudio.Object ColliderObject { get; init; }
        public Mesh? ResolvedMesh { get; init; }
    }

    private sealed class ExportState
    {
        private long _nextFileId = 1000;

        public string RootDirWithSep { get; }
        public UnityProjectExportOptions Options { get; }
        public GameObject? PrefabRootObject { get; }
        public bool TrackScriptSpawnAnchors { get; }
        public List<long> ScratchFileIds { get; } = new();
        public StringBuilder YamlFieldPathScratch { get; } = new(128);

        public List<SceneNodeRecord> SceneNodes { get; } = new();
        public Dictionary<AssetStudio.Object, long> LocalFileIdByObject { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<(string FileName, long PathId), long> LocalFileIdByKey { get; } = new();
        public Dictionary<GameObject, SceneNodeRecord> SceneNodeByGameObject { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<Transform, SceneNodeRecord> SceneNodeByTransform { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<long, SceneNodeRecord> SceneNodeByGameObjectPathId { get; } = new();
        public Dictionary<long, SceneNodeRecord> SceneNodeByTransformPathId { get; } = new();

        public LodGroupExclusionResult? LodExclusions { get; set; }

        public Dictionary<(string FileName, long PathId), ExportedMeshAsset> MeshesByKey { get; } = new();
        public Dictionary<Mesh, ExportedMeshAsset> MeshesByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedMeshAsset> MeshesToExport { get; } = new();

        public Dictionary<(string FileName, long PathId), ExportedTextureAsset> TexturesByKey { get; } = new();
        public Dictionary<Texture2D, ExportedTextureAsset> TexturesByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedTextureAsset> TexturesToExport { get; } = new();

        public Dictionary<(string FileName, long PathId), ExportedSpriteAsset> SpritesByKey { get; } = new();
        public Dictionary<Sprite, ExportedSpriteAsset> SpritesByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedSpriteAsset> SpritesToExport { get; } = new();

        public Dictionary<(string FileName, long PathId), ExportedFontAsset> FontsByKey { get; } = new();
        public Dictionary<Font, ExportedFontAsset> FontsByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedFontAsset> FontsToExport { get; } = new();

        public Dictionary<(string FileName, long PathId), ExportedMaterialAsset> MaterialsByKey { get; } = new();
        public Dictionary<Material, ExportedMaterialAsset> MaterialsByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedMaterialAsset> MaterialsToExport { get; } = new();

        public Dictionary<(string FileName, long PathId), ExportedTerrainAsset> TerrainsByKey { get; } = new();
        public Dictionary<TerrainData, ExportedTerrainAsset> TerrainsByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedTerrainAsset> TerrainAssets { get; } = new();

        public Dictionary<(string FileName, long PathId), ExportedNativeTerrainAsset> NativeTerrainsByKey { get; } = new();
        public Dictionary<TerrainData, ExportedNativeTerrainAsset> NativeTerrainsByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedNativeTerrainAsset> NativeTerrainAssets { get; } = new();

        public Dictionary<(string FileName, long PathId), ExportedTerrainLayerAsset> TerrainLayersByKey { get; } = new();
        public Dictionary<TerrainLayer, ExportedTerrainLayerAsset> TerrainLayersByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedTerrainLayerAsset> TerrainLayersToExport { get; } = new();

        public List<ExportedPrefabInstanceRecord> PrefabInstances { get; } = new();
        public Dictionary<(string FileName, long PathId), string> PrefabAssetGuidsByKey { get; } = new();
        public List<(GameObject Root, string Guid, string SafeName, UnityPrefabVariantSource? VariantSource)> NestedBasePrefabsToExport { get; } = new();
        public List<(string SafeName, string Guid)> SynthesizedTreePrefabsToExport { get; } = new();
        public Dictionary<string, Dictionary<AssetStudio.Object, long>> BasePrefabObjectFileIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<UnityPrefabPropertyModification, AssetStudio.Object> ModificationTargetObjects { get; } = new(ReferenceEqualityComparer.Instance);

        public Dictionary<(string FileName, long PathId), ExportedAnimationClipAsset> AnimationClipsByKey { get; } = new();
        public Dictionary<AnimationClip, ExportedAnimationClipAsset> AnimationClipsByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedAnimationClipAsset> AnimationClipsToExport { get; } = new();
        public Dictionary<NamedObject, RegisteredAnimatorAsset> AnimatorAssets { get; } = new(ReferenceEqualityComparer.Instance);
        public HashSet<string> AnimatorFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<uint, string> AnimatorBones { get; } = new();
        public Dictionary<uint, string> AnimatorMorphs { get; } = new();
        public HashSet<SerializedFile> AnimatorBindingSources { get; } = new(ReferenceEqualityComparer.Instance);

        public Dictionary<(string FileName, long PathId), ExportedAudioClipAsset> AudioClipsByKey { get; } = new();
        public Dictionary<AudioClip, ExportedAudioClipAsset> AudioClipsByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedAudioClipAsset> AudioClipsToExport { get; } = new();

        public Dictionary<(string FileName, long PathId), ExportedTimelineAsset> TimelinesByKey { get; } = new();
        public Dictionary<AssetStudio.Object, ExportedTimelineAsset> TimelinesByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<UnityTimelineDescriptor, ExportedTimelineAsset> TimelinesByDescriptor { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedTimelineAsset> TimelinesToExport { get; } = new();
        public List<ExportedComponentRecord> PlayableDirectorRecords { get; } = new();

        public Dictionary<(string FileName, long PathId), ExportedNavMeshDataAsset> NavMeshDataByKey { get; } = new();
        public Dictionary<AssetStudio.Object, ExportedNavMeshDataAsset> NavMeshDataByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedNavMeshDataAsset> NavMeshDataToExport { get; } = new();
        public ExportedNavMeshDataAsset? PrimaryNavMeshData { get; set; }

        public Dictionary<(string FileName, long PathId), ExportedVfxAsset> VfxAssetsByKey { get; } = new();
        public Dictionary<AssetStudio.Object, ExportedVfxAsset> VfxAssetsByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedVfxAsset> VfxAssetsToExport { get; } = new();

        public Dictionary<(string FileName, long PathId), ExportedUiToolkitAsset> UiToolkitAssetsByKey { get; } = new();
        public Dictionary<AssetStudio.Object, ExportedUiToolkitAsset> UiToolkitAssetsByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedUiToolkitAsset> UiToolkitAssetsToExport { get; } = new();

        public Dictionary<(string FileName, long PathId), ExportedComputeShaderAsset> ComputeShadersByKey { get; } = new();
        public Dictionary<AssetStudio.Object, ExportedComputeShaderAsset> ComputeShadersByRef { get; } = new(ReferenceEqualityComparer.Instance);
        public List<ExportedComputeShaderAsset> ComputeShadersToExport { get; } = new();

        public List<UnityAdditiveSceneManifestEntry> AdditiveSceneEntries { get; } = new();
        public SortedDictionary<string, List<string>> SharedCrossSceneDependencies { get; } = new(StringComparer.Ordinal);
        public int? TotalAdditiveGameObjectsOverride { get; set; }

        public List<ColliderAuxiliaryTarget> ColliderAuxiliaryTargets { get; } = new();

        public HashSet<string> UsedMeshFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedMaterialFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedTextureFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedSpriteFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedFontFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedColliderFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedTerrainDataFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedTerrainLayerFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedNavMeshFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedVfxFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedUiToolkitFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedComputeShaderFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedSynthesizedPrefabFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedAnimationClipFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedAudioClipFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedTimelineFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public SortedSet<int> UsedLayers { get; } = new();
        public SortedSet<string> UsedCustomTags { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (int Count, bool IsCustom)> ShaderUsage { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ScriptUsageCounter> ScriptUsage { get; } = new(StringComparer.Ordinal);
        private readonly object _diagnosticsLock = new();
        private readonly HashSet<(string Code, string SourceFile, long PathId, string FieldOrResource)> _recordedDiagnosticKeys = new();

        public HashSet<(string Type, long PathId, string SourceFile)> MissingAssetKeys { get; } = new();
        public List<SceneExportMissingAsset> MissingAssets { get; } = new();
        public List<UnityProjectTruncationDiagnostic> TruncationDiagnostics { get; } = new();
        public List<ExportDiagnostic> Diagnostics { get; } = new();

        public int ActiveGameObjects;
        public int InactiveGameObjects;
        public int TransformCount;
        public int MeshFilterCount;
        public int MeshRendererCount;
        public int SkinnedMeshRendererCount;
        public int ShadowsOnlyRendererCount;
        public int CameraCount;
        public int LightCount;
        public int LodGroupCount;
        public int ColliderCount;
        public int TerrainCount;
        public int NativeTerrainCount;
        public int TerrainHolesMasksExported;
        public int PrefabInstanceCount;
        public int PrefabVariantCount;
        public int RigidbodyCount;
        public int JointCount;
        public int NavMeshComponentCount;
        public int VisualEffectCount;
        public int UiDocumentCount;
        public int MonoBehaviourCount;
        public int CanvasCount;
        public int CanvasGroupCount;
        public int CanvasRendererCount;
        public int ParticleSystemCount;
        public int ParticleSystemRendererCount;
        public int PlayableDirectorCount;
        public bool RequiresUguiPackage;
        public bool RequiresTextMeshProPackage;
        public bool RequiresParticleSystemModule;
        public bool RequiresUrpPackage;
        public bool RequiresHdrpPackage;
        public bool RequiresVfxGraphPackage;
        public bool RequiresUiToolkitPackage;
        public bool RequiresAiNavigationPackage;
        public bool RequiresTimelinePackage;
        public UnityProjectRenderPipelineMode DetectedRenderPipeline = UnityProjectRenderPipelineMode.BuiltIn;
        public UnityProjectRenderPipelineMode EffectiveRenderPipeline = UnityProjectRenderPipelineMode.BuiltIn;
        public string UnityVersion = DefaultFallbackUnityVersion;
        public int ColliderMeshesExported;
        public int LodGroupsFiltered;
        public int RenderersSkippedByLodFilter;
        public int GeneratedStubFilesCount;
        public UiMultiResolutionValidationReport? UiValidationReport;

        private AssetsManager? _cachedAssetsManager;
        private int _cachedAssetsFileCount = -1;
        private SerializedFile[] _cachedAssetsFilesSnapshot = Array.Empty<SerializedFile>();

        public SerializedFile[] GetAssetsFilesSnapshot(AssetsManager? manager)
        {
            if (manager == null)
            {
                return Array.Empty<SerializedFile>();
            }

            lock (manager.loadLock)
            {
                int count = manager.assetsFileList.Count;
                if (ReferenceEquals(_cachedAssetsManager, manager) && _cachedAssetsFileCount == count)
                {
                    return _cachedAssetsFilesSnapshot;
                }

                var snapshot = manager.assetsFileList.ToArray();
                _cachedAssetsManager = manager;
                _cachedAssetsFileCount = count;
                _cachedAssetsFilesSnapshot = snapshot;
                return snapshot;
            }
        }

        public ExportState(
            string rootDirWithSep,
            UnityProjectExportOptions options,
            GameObject? prefabRootObject = null,
            bool trackScriptSpawnAnchors = false)
        {
            RootDirWithSep = rootDirWithSep;
            Options = options;
            PrefabRootObject = prefabRootObject;
            TrackScriptSpawnAnchors = trackScriptSpawnAnchors;
        }

        public long AllocateFileId() => _nextFileId++;

        public void ResetForNextAdditiveScene()
        {
            _nextFileId = 1000;
            SceneNodes.Clear();
            LocalFileIdByObject.Clear();
            LocalFileIdByKey.Clear();
            SceneNodeByGameObject.Clear();
            SceneNodeByTransform.Clear();
            SceneNodeByGameObjectPathId.Clear();
            SceneNodeByTransformPathId.Clear();
            PrefabInstances.Clear();
            PlayableDirectorRecords.Clear();
            PrimaryNavMeshData = null;
        }

        public void ResetPerSceneAccumulatorsAfterAdditivePrepass()
        {
            ActiveGameObjects = 0;
            InactiveGameObjects = 0;
            TransformCount = 0;
            MeshFilterCount = 0;
            MeshRendererCount = 0;
            SkinnedMeshRendererCount = 0;
            ShadowsOnlyRendererCount = 0;
            CameraCount = 0;
            LightCount = 0;
            LodGroupCount = 0;
            ColliderCount = 0;
            TerrainCount = 0;
            NativeTerrainCount = 0;
            PrefabInstanceCount = 0;
            PrefabVariantCount = 0;
            RigidbodyCount = 0;
            JointCount = 0;
            NavMeshComponentCount = 0;
            VisualEffectCount = 0;
            UiDocumentCount = 0;
            MonoBehaviourCount = 0;
            CanvasCount = 0;
            CanvasGroupCount = 0;
            CanvasRendererCount = 0;
            ParticleSystemCount = 0;
            ParticleSystemRendererCount = 0;
            PlayableDirectorCount = 0;
            RenderersSkippedByLodFilter = 0;
            ScriptUsage.Clear();
            MissingAssetKeys.Clear();
            MissingAssets.Clear();
            TruncationDiagnostics.Clear();
            lock (_diagnosticsLock)
            {
                Diagnostics.Clear();
                _recordedDiagnosticKeys.Clear();
            }
        }

        public void RegisterLocalObject(AssetStudio.Object? obj, long fileId)
        {
            if (obj == null)
            {
                return;
            }

            LocalFileIdByObject[obj] = fileId;
            if (obj.m_PathID != 0)
            {
                LocalFileIdByKey[(obj.assetsFile?.fileName ?? string.Empty, obj.m_PathID)] = fileId;
            }
        }

        public void RecordMissingAsset(string assetType, long pathId, string sourceFile, string ownerName)
        {
            var key = (assetType, pathId, sourceFile ?? string.Empty);
            lock (_diagnosticsLock)
            {
                if (MissingAssetKeys.Add(key))
                {
                    MissingAssets.Add(new SceneExportMissingAsset
                    {
                        AssetType = assetType,
                        PathId = pathId,
                        SourceFile = sourceFile ?? string.Empty,
                        OwnerGameObject = ownerName ?? string.Empty
                    });
                }
            }
        }

        public void RecordDiagnostic(ExportDiagnostic diagnostic)
        {
            if (diagnostic == null)
            {
                return;
            }

            var key = (
                diagnostic.Code ?? string.Empty,
                diagnostic.SourceFile ?? string.Empty,
                diagnostic.PathId,
                diagnostic.FieldOrResource ?? string.Empty);

            lock (_diagnosticsLock)
            {
                if (_recordedDiagnosticKeys.Add(key))
                {
                    Diagnostics.Add(diagnostic);
                }
            }
        }

        public void RecordAssetFailure(
            string assetType,
            string? assetName,
            string? sourceFile,
            long pathId,
            string code,
            string? fieldOrResource,
            string message)
        {
            RecordDiagnostic(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Error,
                Outcome = ExportItemOutcome.Failed,
                Code = code,
                AssetName = assetName ?? string.Empty,
                AssetType = assetType ?? string.Empty,
                SourceFile = sourceFile ?? string.Empty,
                PathId = pathId,
                FieldOrResource = fieldOrResource ?? string.Empty,
                Message = message ?? string.Empty
            });
        }

        public void RecordAssetPartial(
            string assetType,
            string? assetName,
            string? sourceFile,
            long pathId,
            string code,
            string? fieldOrResource,
            string message)
        {
            RecordDiagnostic(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Warning,
                Outcome = ExportItemOutcome.Partial,
                Code = code,
                AssetName = assetName ?? string.Empty,
                AssetType = assetType ?? string.Empty,
                SourceFile = sourceFile ?? string.Empty,
                PathId = pathId,
                FieldOrResource = fieldOrResource ?? string.Empty,
                Message = message ?? string.Empty
            });
        }

        public void RecordAssetSkipped(
            string assetType,
            string? assetName,
            string? sourceFile,
            long pathId,
            string code,
            string? fieldOrResource,
            string message)
        {
            RecordDiagnostic(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Warning,
                Outcome = ExportItemOutcome.Skipped,
                Code = code,
                AssetName = assetName ?? string.Empty,
                AssetType = assetType ?? string.Empty,
                SourceFile = sourceFile ?? string.Empty,
                PathId = pathId,
                FieldOrResource = fieldOrResource ?? string.Empty,
                Message = message ?? string.Empty
            });
        }

        public List<ExportDiagnostic> SnapshotDiagnostics()
        {
            lock (_diagnosticsLock)
            {
                return new List<ExportDiagnostic>(Diagnostics);
            }
        }

        public string AllocateUniqueAssetName(HashSet<string> usedSet, string? rawName, string fallbackPrefix, long pathId)
        {
            var baseName = SanitizeFileName(rawName, $"{fallbackPrefix}_{Math.Abs(pathId)}");
            if (usedSet.Add(baseName))
            {
                return baseName;
            }

            var withPathId = SanitizeFileName($"{baseName}_{Math.Abs(pathId)}", $"{fallbackPrefix}_{Math.Abs(pathId)}");
            if (usedSet.Add(withPathId))
            {
                return withPathId;
            }

            int suffix = 2;
            while (true)
            {
                var candidate = $"{baseName}_{suffix}";
                if (usedSet.Add(candidate))
                {
                    return candidate;
                }
                suffix++;
            }
        }
    }

    private static bool IsRendererExcludedByLodFilter(Renderer renderer, ExportState state)
        => state.LodExclusions != null && state.LodExclusions.IsExcluded(renderer);

    private static void AttachScriptSpawnedSubtrees(
        IReadOnlyList<SceneScriptSpawnAttachment> attachments,
        ExportState state,
        CancellationToken cancellationToken)
    {
        int maxInstances = Math.Max(1, state.Options.MaxScriptSpawnInstances);
        int attachedCount = 0;

        for (int a = 0; a < attachments.Count && attachedCount < maxInstances; a++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var att = attachments[a];
            if (att?.PrefabRoot == null)
            {
                continue;
            }

            SceneNodeRecord? anchorNode = null;
            if (att.AnchorTransform != null && state.SceneNodeByTransform.TryGetValue(att.AnchorTransform, out var byTr))
            {
                anchorNode = byTr;
            }
            else if (att.OwnerGameObject != null && state.SceneNodeByGameObject.TryGetValue(att.OwnerGameObject, out var byGo))
            {
                anchorNode = byGo;
            }
            else if (att.AnchorTransformPathId != 0 && state.SceneNodeByTransformPathId.TryGetValue(att.AnchorTransformPathId, out var byTrId))
            {
                anchorNode = byTrId;
            }
            else if (att.OwnerPathId != 0 && state.SceneNodeByGameObjectPathId.TryGetValue(att.OwnerPathId, out var byGoId))
            {
                anchorNode = byGoId;
            }

            long parentTransformFileId = anchorNode?.TransformFileId ?? 0;
            int siblingOrder = anchorNode?.ExtraChildTransformFileIds?.Count ?? 0;

            var localVisited = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<(GameObject Go, long FatherTransformId, int SiblingOrder, bool IsSpawnRoot, SceneNodeRecord? ParentRecord)>();
            stack.Push((att.PrefabRoot, parentTransformFileId, siblingOrder, true, anchorNode));

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (go, fatherTrId, order, isSpawnRoot, parentRecord) = stack.Pop();
                if (go == null || !localVisited.Add(go))
                {
                    continue;
                }

                if (!state.Options.IncludeInactive && !go.m_IsActive)
                {
                    continue;
                }

                SceneGlbExporter.EnsureGameObjectComponentsLinked(go);

                if (go.m_IsActive) state.ActiveGameObjects++;
                else state.InactiveGameObjects++;

                if (go.m_Layer >= 0 && go.m_Layer < 32) state.UsedLayers.Add(go.m_Layer);
                var tagString = ResolveUnityTagString(go.m_Tag);
                if (go.m_Tag >= 20000) state.UsedCustomTags.Add(tagString);

                var goFileId = state.AllocateFileId();
                var tr = go.m_Transform;
                long trFileId = 0;
                if (tr != null)
                {
                    trFileId = state.AllocateFileId();
                    state.TransformCount++;
                }

                Vector3? posOverride = null;
                Quaternion? rotOverride = null;
                Vector3? scaleOverride = null;
                if (isSpawnRoot && tr != null)
                {
                    posOverride = tr.m_LocalPosition + att.LocalPositionOffset;
                    rotOverride = MultiplyQuaternions(tr.m_LocalRotation, att.LocalRotationOffset);
                    scaleOverride = new Vector3(
                        tr.m_LocalScale.X * att.LocalScaleMultiplier.X,
                        tr.m_LocalScale.Y * att.LocalScaleMultiplier.Y,
                        tr.m_LocalScale.Z * att.LocalScaleMultiplier.Z);
                }

                var nodeRecord = new SceneNodeRecord
                {
                    GameObject = go,
                    GameObjectFileId = goFileId,
                    Transform = tr,
                    TransformFileId = trFileId,
                    RootOrder = order,
                    OverrideFatherFileId = fatherTrId,
                    OverrideLocalPosition = posOverride,
                    OverrideLocalRotation = rotOverride,
                    OverrideLocalScale = scaleOverride
                };

                if (tr != null)
                {
                    nodeRecord.Components.Add(new ExportedComponentRecord
                    {
                        Kind = tr is RectTransform ? ExportedComponentKind.RectTransform : ExportedComponentKind.Transform,
                        FileId = trFileId,
                        OwnerGameObjectFileId = goFileId,
                        SourceObject = tr
                    });

                    if (parentRecord != null)
                    {
                        parentRecord.ExtraChildTransformFileIds ??= new List<long>();
                        parentRecord.ExtraChildTransformFileIds.Add(trFileId);
                    }
                }

                if (go.m_Components != null)
                {
                    for (int c = 0; c < go.m_Components.Length; c++)
                    {
                        var compPtr = go.m_Components[c];
                        if (compPtr == null || compPtr.IsNull) continue;
                        var compObj = ResolveComponentObject(go, compPtr, state);
                        if (compObj == null || ReferenceEquals(compObj, tr)) continue;
                        RegisterComponentForNode(go, nodeRecord, compObj, state);
                    }
                }

                state.SceneNodes.Add(nodeRecord);

                if (tr?.m_Children != null && tr.m_Children.Length > 0)
                {
                    for (int i = tr.m_Children.Length - 1; i >= 0; i--)
                    {
                        var childPtr = tr.m_Children[i];
                        if (childPtr == null || childPtr.IsNull) continue;
                        var childTr = ResolveTransform(tr, childPtr);
                        if (childTr?.m_GameObject != null && !childTr.m_GameObject.IsNull)
                        {
                            var childGo = ResolveGameObject(childTr, childTr.m_GameObject);
                            if (childGo != null)
                            {
                                stack.Push((childGo, trFileId, i, false, nodeRecord));
                            }
                        }
                    }
                }
            }

            attachedCount++;
        }
    }

    private static Quaternion MultiplyQuaternions(Quaternion a, Quaternion b)
    {
        return new Quaternion(
            a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
            a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
            a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
            a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);
    }

    // Pass 1: Scene Graph Collection & Asset Indexing

    private static void CollectSceneGraph(
        IReadOnlyList<GameObject> rootGameObjects,
        ExportState state,
        CancellationToken cancellationToken)
    {
        var visitedGameObjects = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<(GameObject Go, int SiblingOrder)>();

        for (int i = rootGameObjects.Count - 1; i >= 0; i--)
        {
            var root = rootGameObjects[i];
            if (root != null)
            {
                stack.Push((root, i));
            }
        }

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (go, siblingOrder) = stack.Pop();
            if (go == null || !visitedGameObjects.Add(go))
            {
                continue;
            }

            if (!state.Options.IncludeInactive && !go.m_IsActive)
            {
                continue;
            }

            SceneGlbExporter.EnsureGameObjectComponentsLinked(go);

            if (go.m_IsActive) state.ActiveGameObjects++;
            else state.InactiveGameObjects++;

            if (go.m_Layer >= 0 && go.m_Layer < 32)
            {
                state.UsedLayers.Add(go.m_Layer);
            }

            var tagString = ResolveUnityTagString(go.m_Tag);
            if (go.m_Tag >= 20000)
            {
                state.UsedCustomTags.Add(tagString);
            }

            var goFileId = state.AllocateFileId();
            state.RegisterLocalObject(go, goFileId);

            Transform? tr = go.m_Transform;
            long trFileId = 0;
            if (tr != null)
            {
                trFileId = state.AllocateFileId();
                state.RegisterLocalObject(tr, trFileId);
                state.TransformCount++;
            }

            var nodeRecord = new SceneNodeRecord
            {
                GameObject = go,
                GameObjectFileId = goFileId,
                Transform = tr,
                TransformFileId = trFileId,
                RootOrder = siblingOrder
            };

            if (tr != null)
            {
                nodeRecord.Components.Add(new ExportedComponentRecord
                {
                    Kind = tr is RectTransform ? ExportedComponentKind.RectTransform : ExportedComponentKind.Transform,
                    FileId = trFileId,
                    OwnerGameObjectFileId = goFileId,
                    SourceObject = tr
                });
            }

            // Index remaining components on this GameObject.
            if (go.m_Components != null)
            {
                for (int c = 0; c < go.m_Components.Length; c++)
                {
                    var compPtr = go.m_Components[c];
                    if (compPtr == null || compPtr.IsNull)
                    {
                        continue;
                    }

                    var compObj = ResolveComponentObject(go, compPtr, state);
                    if (compObj == null || ReferenceEquals(compObj, tr))
                    {
                        continue;
                    }

                    RegisterComponentForNode(go, nodeRecord, compObj, state);
                }
            }
            if (go.m_Animator != null && !state.LocalFileIdByObject.ContainsKey(go.m_Animator))
            {
                RegisterAnimator(nodeRecord, go.m_Animator, state);
            }

            state.SceneNodes.Add(nodeRecord);
            if (state.TrackScriptSpawnAnchors)
            {
                state.SceneNodeByGameObject.TryAdd(go, nodeRecord);
                if (go.m_PathID != 0) state.SceneNodeByGameObjectPathId.TryAdd(go.m_PathID, nodeRecord);
                if (tr != null)
                {
                    state.SceneNodeByTransform.TryAdd(tr, nodeRecord);
                    if (tr.m_PathID != 0) state.SceneNodeByTransformPathId.TryAdd(tr.m_PathID, nodeRecord);
                }
            }

            // Push Transform children in reverse so they pop in exact Unity sibling order.
            if (tr?.m_Children != null && tr.m_Children.Length > 0)
            {
                for (int i = tr.m_Children.Length - 1; i >= 0; i--)
                {
                    var childPtr = tr.m_Children[i];
                    if (childPtr == null || childPtr.IsNull)
                    {
                        continue;
                    }

                    var childTr = ResolveTransform(tr, childPtr);
                    if (childTr?.m_GameObject != null && !childTr.m_GameObject.IsNull)
                    {
                        var childGo = ResolveGameObject(childTr, childTr.m_GameObject);
                        if (childGo != null)
                        {
                            stack.Push((childGo, i));
                        }
                    }
                }
            }
        }
    }

    private static void RegisterComponentForNode(
        GameObject go,
        SceneNodeRecord node,
        AssetStudio.Object compObj,
        ExportState state)
    {
        switch (compObj)
        {
            case Transform:
                return;

            case Animator animator:
                RegisterAnimator(node, animator, state);
                break;

            case MeshFilter mf:
            {
                if (state.Options.TargetLodLevel.HasValue
                    && go.m_MeshRenderer != null
                    && IsRendererExcludedByLodFilter(go.m_MeshRenderer, state))
                {
                    break;
                }

                var compId = state.AllocateFileId();
                state.RegisterLocalObject(mf, compId);
                state.MeshFilterCount++;

                ExportedMeshAsset? exportedMesh = null;
                if (state.Options.ExportMeshes)
                {
                    var mesh = ResolveMeshFromMeshFilter(go, mf, state);
                    if (mesh != null)
                    {
                        exportedMesh = RegisterMeshAsset(mesh, state);
                    }
                    else if (mf.m_Mesh != null && !mf.m_Mesh.IsNull)
                    {
                        state.RecordMissingAsset("Mesh", mf.m_Mesh.m_PathID, ResolvePPtrFileName(mf.assetsFile, mf.m_Mesh.m_FileID), go.m_Name ?? string.Empty);
                    }
                }

                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.MeshFilter,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerNode = node,
                    SourceObject = mf,
                    ResolvedMesh = exportedMesh
                });
                break;
            }

            case MeshRenderer mr:
            {
                if (state.Options.TargetLodLevel.HasValue && IsRendererExcludedByLodFilter(mr, state))
                {
                    state.RenderersSkippedByLodFilter++;
                    break;
                }

                var compId = state.AllocateFileId();
                state.RegisterLocalObject(mr, compId);
                state.MeshRendererCount++;
                if (mr.m_CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                {
                    state.ShadowsOnlyRendererCount++;
                }

                var mesh = ResolveMeshForRenderer(go, mr, state);
                var mats = ResolveRendererMaterials(mr, mesh, go.m_Name ?? string.Empty, state);

                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.MeshRenderer,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerNode = node,
                    SourceObject = mr,
                    ResolvedMaterials = mats
                });
                break;
            }

            case SkinnedMeshRenderer smr:
            {
                if (state.Options.TargetLodLevel.HasValue && IsRendererExcludedByLodFilter(smr, state))
                {
                    state.RenderersSkippedByLodFilter++;
                    break;
                }

                var compId = state.AllocateFileId();
                state.RegisterLocalObject(smr, compId);
                state.SkinnedMeshRendererCount++;
                if (smr.m_CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                {
                    state.ShadowsOnlyRendererCount++;
                }

                var mesh = ResolveMeshForRenderer(go, smr, state);
                ExportedMeshAsset? exportedMesh = state.Options.ExportMeshes && mesh != null
                    ? RegisterMeshAsset(mesh, state, requiresSkinning: true)
                    : null;
                if (exportedMesh != null && smr.m_Bones is { Length: > 0 } && smr.m_Bones.Length > exportedMesh.MaxSkinBoneCount)
                {
                    exportedMesh.MaxSkinBoneCount = smr.m_Bones.Length;
                }
                if (mesh == null && smr.m_Mesh != null && !smr.m_Mesh.IsNull)
                {
                    state.RecordMissingAsset("Mesh", smr.m_Mesh.m_PathID, ResolvePPtrFileName(smr.assetsFile, smr.m_Mesh.m_FileID), go.m_Name ?? string.Empty);
                }

                var mats = ResolveRendererMaterials(smr, mesh, go.m_Name ?? string.Empty, state);

                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.SkinnedMeshRenderer,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerNode = node,
                    SourceObject = smr,
                    ResolvedMesh = exportedMesh,
                    ResolvedMaterials = mats
                });
                break;
            }

            case Camera cam:
            {
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(cam, compId);
                state.CameraCount++;
                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.Camera,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerNode = node,
                    SourceObject = cam
                });
                break;
            }

            case Light light:
            {
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(light, compId);
                state.LightCount++;
                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.Light,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerNode = node,
                    SourceObject = light
                });
                break;
            }

            case LODGroup lod:
            {
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(lod, compId);
                state.LodGroupCount++;
                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.LODGroup,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerNode = node,
                    SourceObject = lod
                });
                break;
            }

            case Terrain terrain when state.Options.ExportTerrains:
            {
                var terrainData = ResolveTerrainData(terrain);
                if (state.Options.TerrainExportMode == UnityTerrainExportMode.NativeTerrainData)
                {
                    if (terrainData != null && terrainData.HasValidHeightmap)
                    {
                        var nativeTerrain = RegisterNativeTerrainAsset(terrain, terrainData, go.m_Name, state);
                        state.TerrainCount++;
                        state.NativeTerrainCount++;

                        var terrainCompId = state.AllocateFileId();
                        state.RegisterLocalObject(terrain, terrainCompId);
                        node.Components.Add(new ExportedComponentRecord
                        {
                            Kind = ExportedComponentKind.TerrainNative,
                            FileId = terrainCompId,
                            OwnerGameObjectFileId = node.GameObjectFileId,
                            OwnerGameObjectName = go.m_Name ?? string.Empty,
                            OwnerNode = node,
                            SourceObject = terrain,
                            ResolvedNativeTerrain = nativeTerrain
                        });

                        // Back-link any TerrainCollider already registered on this GameObject.
                        for (int ci = 0; ci < node.Components.Count; ci++)
                        {
                            if (node.Components[ci].Kind == ExportedComponentKind.TerrainCollider
                                && node.Components[ci].ResolvedNativeTerrain == null)
                            {
                                node.Components[ci].ResolvedNativeTerrain = nativeTerrain;
                            }
                        }
                        break;
                    }

                    // Explicit fallback to converted mesh + baked splatmap when TerrainData heightmap is missing or corrupt!
                    string fallbackReason = terrainData == null ? "MissingTerrainData" : "HeightmapMissingOrCorrupt";
                    if (terrainData == null)
                    {
                        if (terrain.m_TerrainData != null && !terrain.m_TerrainData.IsNull)
                        {
                            state.RecordMissingAsset("TerrainData", terrain.m_TerrainData.m_PathID, ResolvePPtrFileName(terrain.assetsFile, terrain.m_TerrainData.m_FileID), go.m_Name ?? string.Empty);
                        }
                        break;
                    }

                    var fallbackTd = BuildSafeFallbackTerrainDataForCorruptHeightmap(terrainData);
                    var fallbackAsset = RegisterTerrainAsset(terrain, fallbackTd, go.m_Name, state);
                    fallbackAsset.IsFallbackFromNative = true;
                    fallbackAsset.FallbackReason = fallbackReason;
                    state.RecordAssetPartial(
                        "TerrainData",
                        terrainData.m_Name ?? fallbackAsset.SafeName,
                        terrainData.assetsFile?.fileName,
                        terrainData.m_PathID,
                        "NativeTerrainFallbackToMesh",
                        "m_Heightmap",
                        $"TerrainData '{fallbackAsset.SafeName}' had missing or corrupt heightmap; fell back explicitly to converted mesh .fbx + baked splatmap.");
                    state.TerrainCount++;

                    var fmfId = state.AllocateFileId();
                    var fmrId = state.AllocateFileId();
                    state.RegisterLocalObject(terrain, fmrId);
                    state.MeshFilterCount++;
                    state.MeshRendererCount++;

                    node.Components.Add(new ExportedComponentRecord
                    {
                        Kind = ExportedComponentKind.TerrainMeshFilter,
                        FileId = fmfId,
                        OwnerGameObjectFileId = node.GameObjectFileId,
                        OwnerNode = node,
                        SourceObject = terrain,
                        ResolvedTerrain = fallbackAsset
                    });
                    node.Components.Add(new ExportedComponentRecord
                    {
                        Kind = ExportedComponentKind.TerrainMeshRenderer,
                        FileId = fmrId,
                        OwnerGameObjectFileId = node.GameObjectFileId,
                        OwnerNode = node,
                        SourceObject = terrain,
                        ResolvedTerrain = fallbackAsset
                    });
                    break;
                }

                if (terrainData == null || !terrainData.HasValidHeightmap)
                {
                    if (terrain.m_TerrainData != null && !terrain.m_TerrainData.IsNull)
                    {
                        state.RecordMissingAsset("TerrainData", terrain.m_TerrainData.m_PathID, ResolvePPtrFileName(terrain.assetsFile, terrain.m_TerrainData.m_FileID), go.m_Name ?? string.Empty);
                    }
                    break;
                }

                var terrainAsset = RegisterTerrainAsset(terrain, terrainData, go.m_Name, state);
                state.TerrainCount++;

                // Emit MeshFilter + MeshRenderer bound to the exported terrain mesh/material so Unity renders it immediately.
                var mfId = state.AllocateFileId();
                var mrId = state.AllocateFileId();
                state.RegisterLocalObject(terrain, mrId);
                state.MeshFilterCount++;
                state.MeshRendererCount++;

                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.TerrainMeshFilter,
                    FileId = mfId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    SourceObject = terrain,
                    ResolvedTerrain = terrainAsset
                });
                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.TerrainMeshRenderer,
                    FileId = mrId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    SourceObject = terrain,
                    ResolvedTerrain = terrainAsset
                });
                break;
            }

            case MonoBehaviour mb when state.Options.ExportMonoBehaviours:
            {
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(mb, compId);
                state.MonoBehaviourCount++;

                string? scriptGuid = null;
                bool isBuiltInUiDocument = false;
                bool isOfficialUiPackageScript = false;
                var monoScript = ResolveMonoScript(mb, state);
                if (monoScript != null)
                {
                    if (TryIndexUiToolkitMonoBehaviour(mb, monoScript, state, out isBuiltInUiDocument))
                    {
                        scriptGuid = null;
                    }
                    else if (TryResolveOfficialUnityPackageScriptGuid(monoScript, out var officialGuid, out var isTmp))
                    {
                        scriptGuid = officialGuid;
                        isOfficialUiPackageScript = true;
                        state.RequiresUguiPackage = true;
                        if (isTmp)
                        {
                            state.RequiresTextMeshProPackage = true;
                        }
                    }
                    else
                    {
                        scriptGuid = ComputeMonoScriptGuid(monoScript.m_AssemblyName, monoScript.m_Namespace, monoScript.m_ClassName);
                    }

                    if (!string.IsNullOrEmpty(scriptGuid))
                    {
                        if (!state.ScriptUsage.TryGetValue(scriptGuid, out var counter))
                        {
                            counter = new ScriptUsageCounter
                            {
                                Assembly = monoScript.m_AssemblyName ?? string.Empty,
                                Namespace = monoScript.m_Namespace ?? string.Empty,
                                ClassName = monoScript.m_ClassName ?? string.Empty,
                                Guid = scriptGuid,
                                IsOfficialUnityPackage = isOfficialUiPackageScript,
                                SampleBehaviour = mb,
                                SampleScript = monoScript,
                                RecoveryKind = isOfficialUiPackageScript ? ScriptRecoveryKind.RecoveredSource : ScriptRecoveryKind.Unavailable,
                                SourceOrigin = isOfficialUiPackageScript ? ScriptSourceOrigin.OfficialUnityPackage : ScriptSourceOrigin.Unknown
                            };
                            state.ScriptUsage[scriptGuid] = counter;
                        }
                        else if (counter.SampleBehaviour == null)
                        {
                            counter.SampleBehaviour = mb;
                            counter.SampleScript ??= monoScript;
                        }
                        counter.Count++;
                    }
                }
                else if (mb.m_Script != null && !mb.m_Script.IsNull)
                {
                    state.RecordMissingAsset("MonoScript", mb.m_Script.m_PathID, ResolvePPtrFileName(mb.assetsFile, mb.m_Script.m_FileID), go.m_Name ?? string.Empty);
                }

                IndexMonoBehaviourReferencedAssets(mb, state);

                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.MonoBehaviour,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerGameObjectName = go.m_Name ?? string.Empty,
                    OwnerNode = node,
                    SourceObject = mb,
                    MonoScriptGuid = scriptGuid,
                    IsBuiltInUiDocument = isBuiltInUiDocument
                });
                break;
            }

            default:
            {
                if (TryRegisterUiOrParticleComponent(go, node, compObj, state))
                {
                    return;
                }

                if (TryRegisterExtendedUnityComponent(go, node, compObj, state))
                {
                    return;
                }

                if (!state.Options.ExportColliders)
                {
                    return;
                }

                ExportedComponentKind? colliderKind = compObj.type switch
                {
                    ClassIDType.BoxCollider => ExportedComponentKind.BoxCollider,
                    ClassIDType.SphereCollider => ExportedComponentKind.SphereCollider,
                    ClassIDType.CapsuleCollider => ExportedComponentKind.CapsuleCollider,
                    ClassIDType.MeshCollider => ExportedComponentKind.MeshCollider,
                    _ => null
                };

                if (colliderKind.HasValue)
                {
                    var compId = state.AllocateFileId();
                    state.RegisterLocalObject(compObj, compId);
                    state.ColliderCount++;

                    ExportedMeshAsset? colliderMesh = null;
                    if (colliderKind.Value == ExportedComponentKind.MeshCollider && state.Options.ExportMeshes)
                    {
                        if (ColliderMeshConverter.TryExtractColliderProperties(compObj, obj => ReadColliderFields(obj, state), out var colProps)
                            && colProps.MeshPathId != 0)
                        {
                            var meshPtr = new PPtr<Mesh>(colProps.MeshFileId, colProps.MeshPathId, compObj.assetsFile);
                            if (meshPtr.TryGet(out var resolvedColMesh) && resolvedColMesh != null)
                            {
                                colliderMesh = RegisterMeshAsset(resolvedColMesh, state);
                            }
                            else
                            {
                                foreach (var sf in state.GetAssetsFilesSnapshot(compObj.assetsFile?.assetsManager))
                                {
                                    if (sf.TryGetObject(colProps.MeshPathId, out var foundObj) && foundObj is Mesh foundColMesh)
                                    {
                                        colliderMesh = RegisterMeshAsset(foundColMesh, state);
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    node.Components.Add(new ExportedComponentRecord
                    {
                        Kind = colliderKind.Value,
                        FileId = compId,
                        OwnerGameObjectFileId = node.GameObjectFileId,
                        OwnerGameObjectName = go.m_Name ?? string.Empty,
                        SourceObject = compObj,
                        ResolvedMesh = colliderMesh
                    });

                    if (state.Options.ExportColliderAuxiliaryMeshes)
                    {
                        state.ColliderAuxiliaryTargets.Add(new ColliderAuxiliaryTarget
                        {
                            OwnerGameObjectName = string.IsNullOrWhiteSpace(go.m_Name) ? $"GameObject_{go.m_PathID}" : go.m_Name,
                            ColliderObject = compObj,
                            ResolvedMesh = colliderMesh?.Mesh
                        });
                    }
                }
                break;
            }
        }
    }

    private static ExportedMeshAsset RegisterMeshAsset(Mesh mesh, ExportState state, bool requiresSkinning = false)
    {
        if (state.MeshesByRef.TryGetValue(mesh, out var byRef))
        {
            if (requiresSkinning) byRef.RequiresSkinning = true;
            return byRef;
        }

        var sfName = mesh.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, mesh.m_PathID);
        if (mesh.m_PathID != 0 && state.MeshesByKey.TryGetValue(key, out var existing))
        {
            if (requiresSkinning) existing.RequiresSkinning = true;
            state.MeshesByRef[mesh] = existing;
            return existing;
        }

        var safeName = state.AllocateUniqueAssetName(state.UsedMeshFileNames, mesh.m_Name, "Mesh", mesh.m_PathID);
        var guid = ComputeUnityAssetGuid("mesh", sfName, mesh.m_PathID, safeName);
        var asset = new ExportedMeshAsset
        {
            Mesh = mesh,
            Guid = guid,
            SafeName = safeName,
            RequiresSkinning = requiresSkinning
        };

        state.MeshesByRef[mesh] = asset;
        if (mesh.m_PathID != 0)
        {
            state.MeshesByKey[key] = asset;
        }
        state.MeshesToExport.Add(asset);
        return asset;
    }

    private static ExportedTextureAsset RegisterTextureAsset(Texture2D tex, bool isNormalMap, ExportState state, bool isLinear = false)
    {
        if (state.TexturesByRef.TryGetValue(tex, out var byRef))
        {
            if (isNormalMap) byRef.IsNormalMap = true;
            if (isLinear) byRef.IsLinear = true;
            return byRef;
        }

        var sfName = tex.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, tex.m_PathID);
        if (tex.m_PathID != 0 && state.TexturesByKey.TryGetValue(key, out var existing))
        {
            if (isNormalMap) existing.IsNormalMap = true;
            if (isLinear) existing.IsLinear = true;
            state.TexturesByRef[tex] = existing;
            return existing;
        }

        var safeName = state.AllocateUniqueAssetName(state.UsedTextureFileNames, tex.m_Name, "Texture", tex.m_PathID);
        var guid = ComputeUnityAssetGuid("texture2d", sfName, tex.m_PathID, safeName);
        var asset = new ExportedTextureAsset
        {
            Texture = tex,
            Guid = guid,
            SafeName = safeName,
            IsNormalMap = isNormalMap || ModelConverter.IsLikelyNormalMapTextureAssetName(tex.m_Name),
            IsLinear = isLinear
        };

        state.TexturesByRef[tex] = asset;
        if (tex.m_PathID != 0)
        {
            state.TexturesByKey[key] = asset;
        }
        state.TexturesToExport.Add(asset);
        return asset;
    }

    private static ExportedMaterialAsset RegisterMaterialAsset(Material mat, ExportState state)
    {
        if (state.MaterialsByRef.TryGetValue(mat, out var byRef))
        {
            return byRef;
        }

        var sfName = mat.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, mat.m_PathID);
        if (mat.m_PathID != 0 && state.MaterialsByKey.TryGetValue(key, out var existing))
        {
            state.MaterialsByRef[mat] = existing;
            return existing;
        }

        var safeName = state.AllocateUniqueAssetName(state.UsedMaterialFileNames, mat.m_Name, "Material", mat.m_PathID);
        var guid = ComputeUnityAssetGuid("material", sfName, mat.m_PathID, safeName);
        var shaderName = ResolveShaderName(mat);
        bool isCustomShader = !string.IsNullOrEmpty(shaderName) && !BuiltInUnityShaderFileIds.ContainsKey(shaderName);

        if (!string.IsNullOrEmpty(shaderName))
        {
            if (state.ShaderUsage.TryGetValue(shaderName, out var prev))
            {
                state.ShaderUsage[shaderName] = (prev.Count + 1, prev.IsCustom);
            }
            else
            {
                state.ShaderUsage[shaderName] = (1, isCustomShader);
            }
        }

        var asset = new ExportedMaterialAsset
        {
            Material = mat,
            Guid = guid,
            SafeName = safeName,
            OriginalShaderName = shaderName
        };

        if (mat.m_SavedProperties?.m_TexEnvs != null)
        {
            for (int i = 0; i < mat.m_SavedProperties.m_TexEnvs.Length; i++)
            {
                var kv = mat.m_SavedProperties.m_TexEnvs[i];
                var propName = kv.Key ?? string.Empty;
                var texEnv = kv.Value;
                if (texEnv == null)
                {
                    continue;
                }

                ExportedTextureAsset? texAsset = null;
                if (state.Options.ExportTextures)
                {
                    var tex2d = ResolveMaterialTexture(mat, propName, texEnv.m_Texture, state);
                    if (tex2d != null)
                    {
                        bool isNormalProp = ModelConverter.GetTextureDestination(propName) == 1;
                        bool isLinearProp = !isNormalProp && IsLinearMaterialTextureProperty(propName);
                        texAsset = RegisterTextureAsset(tex2d, isNormalProp, state, isLinearProp);
                    }
                    else if (texEnv.m_Texture != null && !texEnv.m_Texture.IsNull)
                    {
                        state.RecordMissingAsset("Texture2D", texEnv.m_Texture.m_PathID, ResolvePPtrFileName(mat.assetsFile, texEnv.m_Texture.m_FileID), mat.m_Name ?? string.Empty);
                    }
                }

                asset.ResolvedTexEnvs.Add((propName, texAsset, texEnv.m_Scale, texEnv.m_Offset));
            }
        }

        state.MaterialsByRef[mat] = asset;
        if (mat.m_PathID != 0)
        {
            state.MaterialsByKey[key] = asset;
        }
        state.MaterialsToExport.Add(asset);
        return asset;
    }

    private static ExportedTerrainAsset RegisterTerrainAsset(
        Terrain terrain,
        TerrainData terrainData,
        string? ownerGoName,
        ExportState state)
    {
        if (state.TerrainsByRef.TryGetValue(terrainData, out var byRef))
        {
            return byRef;
        }

        var sfName = terrainData.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, terrainData.m_PathID);
        if (terrainData.m_PathID != 0 && state.TerrainsByKey.TryGetValue(key, out var existing))
        {
            state.TerrainsByRef[terrainData] = existing;
            return existing;
        }

        var rawName = !string.IsNullOrWhiteSpace(ownerGoName)
            ? ownerGoName
            : (!string.IsNullOrWhiteSpace(terrainData.m_Name) ? terrainData.m_Name : $"Terrain_{terrainData.m_PathID}");
        var safeName = state.AllocateUniqueAssetName(state.UsedMeshFileNames, $"{rawName}_Terrain", "Terrain", terrainData.m_PathID);
        state.UsedMaterialFileNames.Add(safeName + "_Mat");
        state.UsedTextureFileNames.Add(safeName + "_Albedo");

        var meshGuid = ComputeUnityAssetGuid("terrain-mesh", sfName, terrainData.m_PathID, safeName);
        var matGuid = ComputeUnityAssetGuid("terrain-material", sfName, terrainData.m_PathID, safeName + "_Mat");
        var texGuid = ComputeUnityAssetGuid("terrain-texture", sfName, terrainData.m_PathID, safeName + "_Albedo");
        var normGuid = ComputeUnityAssetGuid("terrain-normal", sfName, terrainData.m_PathID, safeName + "_Normal");
        var maskGuid = ComputeUnityAssetGuid("terrain-mask", sfName, terrainData.m_PathID, safeName + "_MaskMap");

        var asset = new ExportedTerrainAsset
        {
            Terrain = terrain,
            TerrainData = terrainData,
            SafeName = safeName,
            MeshGuid = meshGuid,
            MaterialGuid = matGuid,
            TextureGuid = texGuid,
            NormalTextureGuid = normGuid,
            MaskTextureGuid = maskGuid
        };

        state.TerrainsByRef[terrainData] = asset;
        if (terrainData.m_PathID != 0)
        {
            state.TerrainsByKey[key] = asset;
        }
        state.TerrainAssets.Add(asset);
        return asset;
    }

    // Pass 2: Streaming Writers (ProjectSettings, Textures, Meshes, Materials, Terrains, .unity)

    private static void WriteProjectVersionTxt(string rootDirWithSep, string filePath, string unityVersion)
    {
        var confined = EnsureConfinedPath(rootDirWithSep, filePath);
        using var fs = new FileStream(confined, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };
        sw.Write("m_EditorVersion: ");
        sw.WriteLine(unityVersion);
        sw.Write("m_EditorVersionWithRevision: ");
        sw.Write(unityVersion);
        sw.WriteLine(" (000000000000)");
    }

    private static void WriteTagManagerAsset(string rootDirWithSep, string filePath, ExportState state)
    {
        var confined = EnsureConfinedPath(rootDirWithSep, filePath);
        using var fs = new FileStream(confined, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.WriteLine("--- !u!78 &1");
        sw.WriteLine("TagManager:");
        sw.WriteLine("  serializedVersion: 2");

        if (state.UsedCustomTags.Count == 0)
        {
            sw.WriteLine("  tags: []");
        }
        else
        {
            sw.WriteLine("  tags:");
            foreach (var tag in state.UsedCustomTags)
            {
                sw.Write("  - ");
                WriteYamlScalarString(sw, tag);
                sw.WriteLine();
            }
        }

        sw.WriteLine("  layers:");
        for (int i = 0; i < 32; i++)
        {
            string layerName = GetLayerDisplayName(i, state.UsedLayers);
            sw.Write("  - ");
            if (!string.IsNullOrEmpty(layerName))
            {
                WriteYamlScalarString(sw, layerName);
            }
            sw.WriteLine();
        }

        sw.WriteLine("  m_SortingLayers:");
        sw.WriteLine("  - name: Default");
        sw.WriteLine("    uniqueID: 0");
        sw.WriteLine("    locked: 0");
    }

    private static void WriteFolderMeta(string rootDirWithSep, string metaPath, string folderKey)
    {
        var confined = EnsureConfinedPath(rootDirWithSep, metaPath);
        var guid = ComputeUnityAssetGuid("folder", string.Empty, 0, folderKey);
        using var fs = new FileStream(confined, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(guid);
        sw.WriteLine("folderAsset: yes");
        sw.WriteLine("DefaultImporter:");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    private static void WriteSceneMetaFile(string metaPath, string guid)
    {
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(guid);
        sw.WriteLine("DefaultImporter:");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    private static void WritePrefabMetaFile(string metaPath, string guid)
    {
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(guid);
        sw.WriteLine("PrefabImporter:");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    private sealed class DecodedTextureByteBudget
    {
        private readonly long _maxBytes;
        private readonly object _gate = new();
        private long _inUseBytes;

        public DecodedTextureByteBudget(long maxBytes)
        {
            _maxBytes = Math.Max(4096L, maxBytes);
        }

        public long Acquire(long requestedBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Clamp any single oversized texture (e.g., 8K+ RGBA) to _maxBytes so it runs solo
            // without deadlocking or imposing any artificial texture dimension cap.
            long permit = Math.Clamp(requestedBytes, 4096L, _maxBytes);

            lock (_gate)
            {
                if (_inUseBytes == 0 || _inUseBytes + permit <= _maxBytes)
                {
                    _inUseBytes += permit;
                    return permit;
                }
            }

            using var reg = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(static state =>
                {
                    var g = (object)state!;
                    lock (g)
                    {
                        Monitor.PulseAll(g);
                    }
                }, _gate)
                : default;

            lock (_gate)
            {
                while (_inUseBytes > 0 && _inUseBytes + permit > _maxBytes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Monitor.Wait(_gate);
                }

                cancellationToken.ThrowIfCancellationRequested();
                _inUseBytes += permit;
                return permit;
            }
        }

        public void Release(long permit)
        {
            if (permit <= 0)
            {
                return;
            }

            lock (_gate)
            {
                _inUseBytes = Math.Max(0L, _inUseBytes - permit);
                Monitor.PulseAll(_gate);
            }
        }
    }

    private static void ExportTextures(ExportState state, string texturesDir, CancellationToken cancellationToken)
    {
        int total = state.TexturesToExport.Count;
        if (total == 0)
        {
            return;
        }

        int maxWorkers = state.Options.MaxTextureExportParallelism is > 0
            ? Math.Clamp(state.Options.MaxTextureExportParallelism.Value, 1, Math.Max(1, Environment.ProcessorCount))
            : Math.Clamp(Environment.ProcessorCount, 1, MaxLiveTextureBatchCount);
        int effectiveWorkers = Math.Min(maxWorkers, total);

        if (effectiveWorkers <= 1 || total == 1)
        {
            try
            {
                for (int i = 0; i < total; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var asset = state.TexturesToExport[i];
                    var pngPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(texturesDir, asset.SafeName + ".png"));
                    var metaPath = EnsureConfinedPath(state.RootDirWithSep, pngPath + ".meta");
                    var failure = ExportSingleTextureStreaming(asset, pngPath, metaPath);
                    failure?.Invoke(state);
                    if ((i & 31) == 31)
                    {
                        SkiaSharp.SKGraphics.PurgeAllCaches();
                    }
                }
            }
            finally
            {
                SkiaSharp.SKGraphics.PurgeAllCaches();
            }
            return;
        }

        // Schedule largest textures first (LPT order) to prevent tail stragglers while keeping
        // state.TexturesToExport and any recorded failure diagnostics strictly deterministic.
        var scheduledIndices = new int[total];
        var estimatedBytesByIndex = new long[total];
        for (int i = 0; i < total; i++)
        {
            scheduledIndices[i] = i;
            var tex = state.TexturesToExport[i].Texture;
            estimatedBytesByIndex[i] = Math.Max(0L, (long)tex.m_Width * tex.m_Height * 4L);
        }

        Array.Sort(scheduledIndices, (a, b) =>
        {
            int cmp = estimatedBytesByIndex[b].CompareTo(estimatedBytesByIndex[a]);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        var byteBudget = new DecodedTextureByteBudget(MaxLiveTextureBatchBytes);
        var deferredFailures = new Action<ExportState>?[total];
        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = effectiveWorkers,
            CancellationToken = cancellationToken
        };
        int completedCount = 0;

        try
        {
            Parallel.ForEach(scheduledIndices, parallelOpts, index =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var asset = state.TexturesToExport[index];
                var pngPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(texturesDir, asset.SafeName + ".png"));
                var metaPath = EnsureConfinedPath(state.RootDirWithSep, pngPath + ".meta");

                long permit = byteBudget.Acquire(estimatedBytesByIndex[index], cancellationToken);
                try
                {
                    deferredFailures[index] = ExportSingleTextureStreaming(asset, pngPath, metaPath);
                }
                finally
                {
                    byteBudget.Release(permit);
                }

                if ((Interlocked.Increment(ref completedCount) & 31) == 0)
                {
                    SkiaSharp.SKGraphics.PurgeAllCaches();
                }
            });
        }
        finally
        {
            SkiaSharp.SKGraphics.PurgeAllCaches();
        }

        for (int i = 0; i < total; i++)
        {
            deferredFailures[i]?.Invoke(state);
        }
    }

    private static Action<ExportState>? ExportSingleTextureStreaming(
        ExportedTextureAsset asset,
        string pngPath,
        string metaPath)
    {
        SkiaSharp.SKBitmap? bmp;
        try
        {
            bmp = asset.Texture.ConvertToImage(flip: true, unpackNormalMap: true, forceNormalMapUnpack: asset.IsNormalMap);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warning($"UnityProjectExporter: failed to decode texture '{asset.SafeName}': {ex.Message}");
            string msg = ex.Message;
            return s => s.RecordAssetFailure(
                "Texture2D",
                asset.Texture.m_Name ?? asset.SafeName,
                asset.Texture.assetsFile?.fileName,
                asset.Texture.m_PathID,
                "TextureDecodeError",
                asset.SafeName + ".png",
                $"Failed to decode texture '{asset.SafeName}': {msg}");
        }

        if (bmp == null)
        {
            return s => s.RecordAssetFailure(
                "Texture2D",
                asset.Texture.m_Name ?? asset.SafeName,
                asset.Texture.assetsFile?.fileName,
                asset.Texture.m_PathID,
                "TextureDecodeFailed",
                asset.SafeName + ".png",
                $"Texture '{asset.SafeName}' could not be decoded to an image.");
        }

        using (bmp)
        {
            try
            {
                using (var fs = new FileStream(pngPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize))
                {
                    bmp.WriteToStream(fs, ImageFormat.Png);
                }

                WriteTextureMetaFile(metaPath, asset.Guid, asset.IsNormalMap, asset.IsLinear);
                asset.Exported = true;
                return null;
            }
            catch (OperationCanceledException)
            {
                AssetExportHelper.TryDeletePartialExport(pngPath);
                throw;
            }
            catch (Exception ex)
            {
                AssetExportHelper.TryDeletePartialExport(pngPath);
                Logger.Warning($"UnityProjectExporter: failed to write texture '{asset.SafeName}': {ex.Message}");
                string msg = ex.Message;
                return s => s.RecordAssetFailure(
                    "Texture2D",
                    asset.Texture.m_Name ?? asset.SafeName,
                    asset.Texture.assetsFile?.fileName,
                    asset.Texture.m_PathID,
                    "TextureWriteError",
                    asset.SafeName + ".png",
                    $"Failed to write texture '{asset.SafeName}': {msg}");
            }
        }
    }

    private static void WriteTextureMetaFile(string metaPath, string guid, bool isNormalMap, bool isLinear = false)
    {
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        bool linearSpace = isNormalMap || isLinear;

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(guid);
        sw.WriteLine("TextureImporter:");
        sw.WriteLine("  internalIDToNameTable: []");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  serializedVersion: 12");
        sw.WriteLine("  mipmaps:");
        sw.WriteLine("    mipMapMode: 0");
        sw.WriteLine("    enableMipMap: 1");
        sw.Write("    sRGBTexture: ");
        sw.WriteLine(linearSpace ? "0" : "1");
        sw.Write("    linearTexture: ");
        sw.WriteLine(linearSpace ? "1" : "0");
        sw.WriteLine("    fadeOut: 0");
        sw.WriteLine("    borderMipMap: 0");
        sw.WriteLine("    mipMapsPreserveCoverage: 0");
        sw.WriteLine("    alphaTestReferenceValue: 0.5");
        sw.WriteLine("    mipMapFadeDistanceStart: 1");
        sw.WriteLine("    mipMapFadeDistanceEnd: 3");
        sw.WriteLine("  bumpmap:");
        sw.WriteLine("    convertToNormalMap: 0");
        sw.WriteLine("    externalNormalMap: 0");
        sw.WriteLine("    heightScale: 0.25");
        sw.WriteLine("    normalMapFilter: 0");
        sw.WriteLine("  isReadable: 0");
        sw.WriteLine("  streamingMipmaps: 0");
        sw.WriteLine("  streamingMipmapsPriority: 0");
        sw.WriteLine("  vTOnly: 0");
        sw.WriteLine("  ignoreMasterTextureLimit: 0");
        sw.WriteLine("  grayScaleToAlpha: 0");
        sw.WriteLine("  generateCubemap: 6");
        sw.WriteLine("  cubemapConvolution: 0");
        sw.WriteLine("  seamlessCubemap: 0");
        sw.WriteLine("  textureFormat: 1");
        sw.WriteLine("  maxTextureSize: 2048");
        sw.WriteLine("  textureSettings:");
        sw.WriteLine("    serializedVersion: 2");
        sw.WriteLine("    filterMode: 1");
        sw.WriteLine("    aniso: 1");
        sw.WriteLine("    mipBias: 0");
        sw.WriteLine("    wrapU: 0");
        sw.WriteLine("    wrapV: 0");
        sw.WriteLine("    wrapW: 0");
        sw.WriteLine("  nPOTScale: 1");
        sw.WriteLine("  lightmap: 0");
        sw.WriteLine("  compressionQuality: 50");
        sw.WriteLine("  spriteMode: 0");
        sw.WriteLine("  spriteExtrude: 1");
        sw.WriteLine("  spriteMeshType: 1");
        sw.WriteLine("  alignment: 0");
        sw.WriteLine("  spritePivot: {x: 0.5, y: 0.5}");
        sw.WriteLine("  spritePixelsToUnits: 100");
        sw.WriteLine("  spriteBorder: {x: 0, y: 0, z: 0, w: 0}");
        sw.WriteLine("  spriteGenerateFallbackPhysicsShape: 1");
        sw.WriteLine("  alphaUsage: 1");
        sw.Write("  alphaIsTransparency: ");
        sw.WriteLine(isNormalMap ? "0" : "1");
        sw.WriteLine("  spriteTessellationDetail: -1");
        sw.Write("  textureType: ");
        sw.WriteLine(isNormalMap ? "1" : "0");
        sw.WriteLine("  textureShape: 1");
        sw.WriteLine("  singleChannelComponent: 0");
        sw.WriteLine("  flipbookRows: 1");
        sw.WriteLine("  flipbookColumns: 1");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    private static void ExportMeshes(ExportState state, string meshesDir, CancellationToken cancellationToken)
    {
        int total = state.MeshesToExport.Count;
        if (total == 0)
        {
            return;
        }

        // Process meshes in small bounded batches: read raw vertex/index buffers sequentially
        // (sharing SerializedFile/.resS readers safely), export FBX files in parallel within each
        // batch, and immediately call Mesh.ReleaseProcessedData() on every mesh processed solely
        // for export so hundreds of exported meshes never pin large LOH arrays across the scene.
        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, MeshExportBatchSize),
            CancellationToken = cancellationToken
        };

        var batch = new List<(ExportedMeshAsset Asset, string FbxPath, string MetaPath, string MeshNodeName, bool WasProcessed)>(MeshExportBatchSize);
        long releasedBytesSinceGc = 0;

        void WriteSingleMeshFbx((ExportedMeshAsset Asset, string FbxPath, string MetaPath, string MeshNodeName, bool WasProcessed) item)
        {
            try
            {
                bool includeSkin = item.Asset.RequiresSkinning
                    && item.Asset.Mesh.m_BindPose is { Length: > 0 }
                    && item.Asset.Mesh.m_Skin is { Length: > 0 };
                using var converted = ModelConverter.CreateForUnityMeshAsset(item.Asset.Mesh, item.MeshNodeName, includeBindPoses: includeSkin);
                if (converted.MeshList.Count == 0)
                {
                    state.RecordAssetSkipped(
                        "Mesh",
                        item.Asset.Mesh.m_Name ?? item.Asset.SafeName,
                        item.Asset.Mesh.assetsFile?.fileName,
                        item.Asset.Mesh.m_PathID,
                        "EmptyMeshGeometry",
                        item.Asset.SafeName + ".fbx",
                        $"Mesh '{item.Asset.SafeName}' produced no convertible geometry.");
                    return;
                }

                var fbxExporter = new FbxSharpieExporter(
                    Path.GetFileName(item.FbxPath),
                    scaleFactor: 1f,
                    versionIndex: 4,
                    isAscii: false,
                    is60Fps: false,
                    exportSkins: includeSkin,
                    exportAnimations: false,
                    exportBlendShape: true,
                    castToBone: false,
                    boneSize: 10f,
                    exportMeshes: true,
                    writeExportReport: false)
                {
                    ReleaseImportedBuffersAfterEncode = true
                };
                fbxExporter.Export(converted, item.FbxPath);
                WriteModelImporterMetaFile(item.MetaPath, item.Asset.Guid, item.MeshNodeName);
                item.Asset.Exported = true;
            }
            catch (Exception ex)
            {
                Logger.Warning($"UnityProjectExporter: failed to export mesh '{item.Asset.SafeName}': {ex.Message}");
                state.RecordAssetFailure(
                    "Mesh",
                    item.Asset.Mesh.m_Name ?? item.Asset.SafeName,
                    item.Asset.Mesh.assetsFile?.fileName,
                    item.Asset.Mesh.m_PathID,
                    "MeshExportError",
                    item.Asset.SafeName + ".fbx",
                    $"Failed to export mesh '{item.Asset.SafeName}': {ex.Message}");
            }
            finally
            {
                if (!item.WasProcessed)
                {
                    long releasedEst = item.Asset.Mesh.EstimateProcessedByteSize();
                    if (item.Asset.Mesh.ReleaseProcessedData())
                    {
                        Interlocked.Add(ref releasedBytesSinceGc, releasedEst);
                    }
                }
            }
        }

        for (int start = 0; start < total; start += MeshExportBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int end = Math.Min(total, start + MeshExportBatchSize);

            try
            {
                for (int i = start; i < end; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var asset = state.MeshesToExport[i];
                    bool wasProcessed = asset.Mesh.IsDataProcessed;
                    try
                    {
                        asset.Mesh.EnsureProcessed();
                        if (asset.Mesh.m_VertexCount <= 0 || asset.Mesh.m_Vertices == null || asset.Mesh.m_Vertices.Length == 0)
                        {
                            if (!wasProcessed)
                            {
                                asset.Mesh.ReleaseProcessedData();
                            }
                            state.RecordAssetSkipped(
                                "Mesh",
                                asset.Mesh.m_Name ?? asset.SafeName,
                                asset.Mesh.assetsFile?.fileName,
                                asset.Mesh.m_PathID,
                                "EmptyMeshVertices",
                                asset.SafeName + ".fbx",
                                $"Mesh '{asset.SafeName}' has zero vertices and was skipped.");
                            continue;
                        }

                        if (asset.RequiresSkinning && asset.MaxSkinBoneCount > 0)
                        {
                            asset.CachedActiveSkinBoneMask = FbxSharpieExporter.ComputeActiveSkinBoneMask(asset.Mesh, asset.MaxSkinBoneCount);
                        }

                        var fbxPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(meshesDir, asset.SafeName + ".fbx"));
                        var metaPath = EnsureConfinedPath(state.RootDirWithSep, fbxPath + ".meta");
                        var meshNodeName = SanitizeObjGroupName(asset.SafeName, "Mesh");
                        batch.Add((asset, fbxPath, metaPath, meshNodeName, wasProcessed));
                    }
                    catch (OperationCanceledException)
                    {
                        if (!wasProcessed)
                        {
                            asset.Mesh.ReleaseProcessedData();
                        }
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (!wasProcessed)
                        {
                            asset.Mesh.ReleaseProcessedData();
                        }
                        Logger.Warning($"UnityProjectExporter: failed to prepare mesh '{asset.SafeName}': {ex.Message}");
                        state.RecordAssetFailure(
                            "Mesh",
                            asset.Mesh.m_Name ?? asset.SafeName,
                            asset.Mesh.assetsFile?.fileName,
                            asset.Mesh.m_PathID,
                            "MeshPrepareError",
                            asset.SafeName + ".fbx",
                            $"Failed to prepare mesh '{asset.SafeName}': {ex.Message}");
                    }
                }

                if (batch.Count == 1)
                {
                    WriteSingleMeshFbx(batch[0]);
                }
                else if (batch.Count > 1)
                {
                    Parallel.ForEach(batch, parallelOpts, WriteSingleMeshFbx);
                }
            }
            finally
            {
                for (int b = 0; b < batch.Count; b++)
                {
                    if (!batch[b].WasProcessed)
                    {
                        batch[b].Asset.Mesh.ReleaseProcessedData();
                    }
                }
                batch.Clear();

                if (Interlocked.Read(ref releasedBytesSinceGc) >= MeshReleaseGcThresholdBytes)
                {
                    Interlocked.Exchange(ref releasedBytesSinceGc, 0);
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                }
            }
        }
    }

    private static string SanitizeObjGroupName(string? rawName, string fallback = "Mesh")
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return fallback;
        }

        var sb = new StringBuilder(rawName.Length);
        for (int i = 0; i < rawName.Length; i++)
        {
            char c = rawName[i];
            sb.Append(char.IsWhiteSpace(c) || c < 0x20 ? '_' : c);
        }

        var cleaned = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    private static void WriteModelImporterMetaFile(string metaPath, string guid, string meshName)
    {
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(guid);
        sw.WriteLine("ModelImporter:");
        sw.WriteLine("  serializedVersion: 21300");
        sw.WriteLine("  internalIDToNameTable:");
        sw.WriteLine("  - first:");
        sw.WriteLine("      43: 4300000");
        sw.Write("    second: ");
        WriteYamlScalarString(sw, meshName);
        sw.WriteLine();
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  materials:");
        sw.WriteLine("    materialImportMode: 2");
        sw.WriteLine("    materialName: 0");
        sw.WriteLine("    materialSearch: 1");
        sw.WriteLine("    materialLocation: 1");
        sw.WriteLine("  animations:");
        sw.WriteLine("    legacyGenerateAnimations: 4");
        sw.WriteLine("    bakeSimulation: 0");
        sw.WriteLine("    resampleCurves: 1");
        sw.WriteLine("    optimizeGameObjects: 0");
        sw.WriteLine("    isReadable: 0");
        sw.WriteLine("  meshes:");
        sw.WriteLine("    lODScreenPercentages: []");
        sw.WriteLine("    globalScale: 1");
        sw.WriteLine("    meshCompression: 0");
        sw.WriteLine("    addColliders: 0");
        sw.WriteLine("    useSRGBMaterialColor: 1");
        sw.WriteLine("    sortHierarchyByName: 1");
        sw.WriteLine("    importVisibility: 1");
        sw.WriteLine("    importBlendShapes: 1");
        sw.WriteLine("    importCameras: 1");
        sw.WriteLine("    importLights: 1");
        sw.WriteLine("    fileIdsGeneration: 2");
        sw.WriteLine("    useFileUnits: 1");
        sw.WriteLine("    weldVertices: 1");
        sw.WriteLine("    indexFormat: 0");
        sw.WriteLine("  tangentSpace:");
        sw.WriteLine("    normalSmoothAngle: 60");
        sw.WriteLine("    normalImportMode: 0");
        sw.WriteLine("    tangentImportMode: 3");
        sw.WriteLine("    normalCalculationMode: 4");
        sw.WriteLine("  fileIDToRecycleName:");
        sw.Write("    4300000: ");
        WriteYamlScalarString(sw, meshName);
        sw.WriteLine();
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    private static void ExportTerrains(
        ExportState state,
        string meshesDir,
        string texturesDir,
        string materialsDir,
        CancellationToken cancellationToken)
    {
        var terrainOpts = new TerrainConversionOptions
        {
            MaxGridResolution = state.Options.MaxTerrainGridResolution,
            MaxBakedTextureSize = state.Options.MaxTerrainBakedTextureSize,
            ImageFormat = ImageFormat.Png,
            CompositeSplatmap = state.Options.ExportTextures
        };

        Func<PPtr<Texture2D>, Texture2D?>? terrainTexResolver = state.Options.ObjectResolver != null
            ? ptr =>
            {
                if (ptr == null || ptr.IsNull) return null;
                if (ptr.TryGet(out var direct) && direct != null) return direct;
                if (ptr.TryGetAssetsFile(out var file) && file != null)
                {
                    if (state.Options.ObjectResolver(file, 0, ptr.m_PathID) is Texture2D resolved) return resolved;
                }
                return null;
            }
            : null;
        Func<PPtr<TerrainLayer>, TerrainLayer?>? terrainLayerResolver = state.Options.ObjectResolver != null
            ? ptr =>
            {
                if (ptr == null || ptr.IsNull) return null;
                if (ptr.TryGet(out var direct) && direct != null) return direct;
                if (ptr.TryGetAssetsFile(out var file) && file != null)
                {
                    if (state.Options.ObjectResolver(file, 0, ptr.m_PathID) is TerrainLayer resolved) return resolved;
                }
                return null;
            }
            : null;

        for (int i = 0; i < state.TerrainAssets.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = state.TerrainAssets[i];
            var meshData = TerrainMeshConverter.BuildTerrainMeshData(asset.TerrainData, terrainOpts, terrainTexResolver, terrainLayerResolver);
            if (meshData == null || meshData.Positions.Length == 0 || meshData.Indices.Length < 3)
            {
                state.RecordAssetSkipped(
                    "TerrainData",
                    asset.TerrainData.m_Name ?? asset.SafeName,
                    asset.TerrainData.assetsFile?.fileName,
                    asset.TerrainData.m_PathID,
                    "EmptyTerrainMesh",
                    asset.SafeName + ".fbx",
                    $"Terrain '{asset.SafeName}' produced no valid terrain mesh geometry.");
                continue;
            }

            asset.HasExportedMesh = true;

            // 1. Write Terrain binary FBX + meta via shared ModelConverter + ModelExporter.ExportFbx.
            var terrainNodeName = SanitizeObjGroupName(asset.SafeName, "Terrain");
            var fbxPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(meshesDir, asset.SafeName + ".fbx"));
            using (var terrainConverted = ModelConverter.CreateForTerrainMeshData(meshData, terrainNodeName))
            {
                ModelExporter.ExportFbx(
                    fbxPath,
                    terrainConverted,
                    skins: false,
                    animation: false,
                    blendShape: false,
                    castToBone: false,
                    boneSize: 10f,
                    scaleFactor: 1f,
                    versionIndex: 4,
                    isAscii: false,
                    combineMeshes: false,
                    writeExportReport: false);
            }
            WriteModelImporterMetaFile(EnsureConfinedPath(state.RootDirWithSep, fbxPath + ".meta"), asset.MeshGuid, terrainNodeName);

            // 2. Write baked splatmap PNGs (Albedo + optional Normal + optional MaskMap) + .meta.
            if (state.Options.ExportTextures && meshData.BakedAlbedoBytes is { Length: > 0 })
            {
                var pngPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(texturesDir, asset.SafeName + "_Albedo.png"));
                File.WriteAllBytes(pngPath, meshData.BakedAlbedoBytes);
                WriteTextureMetaFile(EnsureConfinedPath(state.RootDirWithSep, pngPath + ".meta"), asset.TextureGuid, isNormalMap: false);
                asset.HasBakedTexture = true;
            }
            if (state.Options.ExportTextures && meshData.BakedNormalBytes is { Length: > 0 })
            {
                var normPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(texturesDir, asset.SafeName + "_Normal.png"));
                File.WriteAllBytes(normPath, meshData.BakedNormalBytes);
                WriteTextureMetaFile(EnsureConfinedPath(state.RootDirWithSep, normPath + ".meta"), asset.NormalTextureGuid, isNormalMap: true);
                asset.HasBakedNormalTexture = true;
            }
            if (state.Options.ExportTextures && meshData.BakedMaskMapBytes is { Length: > 0 })
            {
                var maskPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(texturesDir, asset.SafeName + "_MaskMap.png"));
                File.WriteAllBytes(maskPath, meshData.BakedMaskMapBytes);
                WriteTextureMetaFile(EnsureConfinedPath(state.RootDirWithSep, maskPath + ".meta"), asset.MaskTextureGuid, isNormalMap: false, isLinear: true);
                asset.HasBakedMaskTexture = true;
            }
            if (asset.HasBakedTexture || asset.HasBakedNormalTexture || asset.HasBakedMaskTexture)
            {
                SkiaSharp.SKGraphics.PurgeAllCaches();
            }

            // 3. Write Terrain Material .mat + meta (preserving bit-exact Built-in Standard output when BuiltIn + diffuse-only).
            if (state.Options.ExportMaterials)
            {
                var matName = asset.SafeName + "_Mat";
                var matPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(materialsDir, matName + ".mat"));
                WriteTerrainMaterialFile(
                    matPath,
                    matName,
                    asset.HasBakedTexture ? asset.TextureGuid : null,
                    asset.HasBakedNormalTexture ? asset.NormalTextureGuid : null,
                    asset.HasBakedMaskTexture ? asset.MaskTextureGuid : null,
                    meshData.HasCustomPbrScalars ? meshData.AverageMetallic : (float?)null,
                    meshData.HasCustomPbrScalars ? meshData.AverageSmoothness : (float?)null,
                    state.EffectiveRenderPipeline);
                WriteMaterialMetaFile(EnsureConfinedPath(state.RootDirWithSep, matPath + ".meta"), asset.MaterialGuid);
            }
        }
    }

    private static void WriteTerrainMaterialFile(
        string matPath,
        string matName,
        string? textureGuid,
        string? normalGuid = null,
        string? maskGuid = null,
        float? averageMetallic = null,
        float? averageSmoothness = null,
        UnityProjectRenderPipelineMode effectivePipeline = UnityProjectRenderPipelineMode.BuiltIn)
    {
        using var fs = new FileStream(matPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        if (effectivePipeline == UnityProjectRenderPipelineMode.BuiltIn
            && normalGuid == null
            && maskGuid == null
            && !averageMetallic.HasValue
            && !averageSmoothness.HasValue)
        {
            sw.WriteLine("%YAML 1.1");
            sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
            sw.WriteLine("--- !u!21 &2100000");
            sw.WriteLine("Material:");
            sw.WriteLine("  serializedVersion: 8");
            sw.WriteLine("  m_ObjectHideFlags: 0");
            sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
            sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
            sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
            sw.Write("  m_Name: ");
            WriteYamlScalarString(sw, matName);
            sw.WriteLine();
            sw.WriteLine("  # OriginalShader: Nature/Terrain/Standard");
            sw.WriteLine("  m_Shader: {fileID: 46, guid: 0000000000000000f000000000000000, type: 0}");
            sw.WriteLine("  m_ValidKeywords: []");
            sw.WriteLine("  m_InvalidKeywords: []");
            sw.WriteLine("  m_LightmapFlags: 4");
            sw.WriteLine("  m_EnableInstancingVariants: 0");
            sw.WriteLine("  m_DoubleSidedGI: 0");
            sw.WriteLine("  m_CustomRenderQueue: -1");
            sw.WriteLine("  stringTagMap: {}");
            sw.WriteLine("  disabledShaderPasses: []");
            sw.WriteLine("  m_SavedProperties:");
            sw.WriteLine("    serializedVersion: 3");
            sw.WriteLine("    m_TexEnvs:");
            sw.WriteLine("    - _MainTex:");
            sw.Write("        m_Texture: ");
            if (textureGuid != null)
            {
                sw.Write("{fileID: 2800000, guid: ");
                sw.Write(textureGuid);
                sw.WriteLine(", type: 3}");
            }
            else
            {
                sw.WriteLine("{fileID: 0}");
            }
            sw.WriteLine("        m_Scale: {x: 1, y: 1}");
            sw.WriteLine("        m_Offset: {x: 0, y: 0}");
            sw.WriteLine("    m_Ints: []");
            sw.WriteLine("    m_Floats:");
            sw.WriteLine("    - _Glossiness: 0.1");
            sw.WriteLine("    - _Metallic: 0");
            sw.WriteLine("    m_Colors:");
            sw.WriteLine("    - _Color: {r: 1, g: 1, b: 1, a: 1}");
            return;
        }

        bool isUrp = effectivePipeline == UnityProjectRenderPipelineMode.Urp;
        bool isHdrp = effectivePipeline == UnityProjectRenderPipelineMode.Hdrp;
        float metallic = Math.Clamp(averageMetallic ?? 0f, 0f, 1f);
        float smoothness = Math.Clamp(averageSmoothness ?? 0.1f, 0f, 1f);

        var keywords = new List<string>(3);
        if (normalGuid != null)
        {
            keywords.Add("_NORMALMAP");
            if (isHdrp) keywords.Add("_NORMALMAP_TANGENT_SPACE");
        }
        if (maskGuid != null)
        {
            keywords.Add(isHdrp ? "_MASKMAP" : "_METALLICSPECGLOSSMAP");
        }

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.WriteLine("--- !u!21 &2100000");
        sw.WriteLine("Material:");
        sw.WriteLine("  serializedVersion: 8");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, matName);
        sw.WriteLine();
        sw.WriteLine(isHdrp
            ? "  # OriginalShader: HDRP/TerrainLit"
            : isUrp
                ? "  # OriginalShader: Universal Render Pipeline/Terrain/Lit"
                : "  # OriginalShader: Nature/Terrain/Standard");
        if (isUrp)
        {
            sw.Write("  m_Shader: {fileID: 4800000, guid: ");
            sw.Write(UrpLitShaderGuid);
            sw.WriteLine(", type: 3}");
        }
        else if (isHdrp)
        {
            sw.Write("  m_Shader: {fileID: 4800000, guid: ");
            sw.Write(HdrpLitShaderGuid);
            sw.WriteLine(", type: 3}");
        }
        else
        {
            sw.WriteLine("  m_Shader: {fileID: 46, guid: 0000000000000000f000000000000000, type: 0}");
        }
        WriteYamlStringArray(sw, "  m_ValidKeywords", keywords.ToArray());
        sw.WriteLine("  m_InvalidKeywords: []");
        sw.WriteLine("  m_LightmapFlags: 4");
        sw.WriteLine("  m_EnableInstancingVariants: 0");
        sw.WriteLine("  m_DoubleSidedGI: 0");
        sw.WriteLine("  m_CustomRenderQueue: -1");
        sw.WriteLine("  stringTagMap: {}");
        sw.WriteLine("  disabledShaderPasses: []");
        sw.WriteLine("  m_SavedProperties:");
        sw.WriteLine("    serializedVersion: 3");
        sw.WriteLine("    m_TexEnvs:");

        void WriteTexSlot(string slotName, string? guid)
        {
            sw.Write("    - ");
            sw.Write(slotName);
            sw.WriteLine(":");
            sw.Write("        m_Texture: ");
            if (guid != null)
            {
                sw.Write("{fileID: 2800000, guid: ");
                sw.Write(guid);
                sw.WriteLine(", type: 3}");
            }
            else
            {
                sw.WriteLine("{fileID: 0}");
            }
            sw.WriteLine("        m_Scale: {x: 1, y: 1}");
            sw.WriteLine("        m_Offset: {x: 0, y: 0}");
        }

        if (isHdrp)
        {
            WriteTexSlot("_BaseColorMap", textureGuid);
            if (normalGuid != null) WriteTexSlot("_NormalMap", normalGuid);
            if (maskGuid != null) WriteTexSlot("_MaskMap", maskGuid);
        }
        else if (isUrp)
        {
            WriteTexSlot("_BaseMap", textureGuid);
            if (normalGuid != null) WriteTexSlot("_BumpMap", normalGuid);
            if (maskGuid != null) WriteTexSlot("_MetallicGlossMap", maskGuid);
        }
        else
        {
            WriteTexSlot("_MainTex", textureGuid);
            if (normalGuid != null) WriteTexSlot("_BumpMap", normalGuid);
            if (maskGuid != null) WriteTexSlot("_MetallicGlossMap", maskGuid);
        }

        sw.WriteLine("    m_Ints: []");
        sw.WriteLine("    m_Floats:");
        if (isHdrp)
        {
            sw.Write("    - _Smoothness: ");
            WriteFloat(sw, smoothness);
            sw.WriteLine();
            sw.Write("    - _Metallic: ");
            WriteFloat(sw, metallic);
            sw.WriteLine();
            sw.WriteLine("    - _SurfaceType: 0");
            sw.WriteLine("    - _NormalScale: 1");
        }
        else if (isUrp)
        {
            // In URP/Lit (LitInput.hlsl), _MetallicGlossMap.a is multiplied by _Smoothness when
            // _METALLICSPECGLOSSMAP is enabled; emit 1 so per-pixel baked smoothness is not double-scaled.
            sw.Write("    - _Smoothness: ");
            WriteFloat(sw, maskGuid != null ? 1f : smoothness);
            sw.WriteLine();
            sw.Write("    - _Metallic: ");
            WriteFloat(sw, metallic);
            sw.WriteLine();
            sw.WriteLine("    - _Surface: 0");
            sw.WriteLine("    - _BumpScale: 1");
        }
        else
        {
            sw.Write("    - _Glossiness: ");
            WriteFloat(sw, smoothness);
            sw.WriteLine();
            sw.Write("    - _Metallic: ");
            WriteFloat(sw, metallic);
            sw.WriteLine();
            if (normalGuid != null) sw.WriteLine("    - _BumpScale: 1");
        }
        sw.WriteLine("    m_Colors:");
        if (isUrp || isHdrp)
        {
            sw.WriteLine("    - _BaseColor: {r: 1, g: 1, b: 1, a: 1}");
        }
        sw.WriteLine("    - _Color: {r: 1, g: 1, b: 1, a: 1}");
        if (isUrp)
        {
            WriteUrpAssetVersionSubObject(sw);
        }
    }

    private static void ExportMaterials(ExportState state, string materialsDir, CancellationToken cancellationToken)
    {
        for (int i = 0; i < state.MaterialsToExport.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = state.MaterialsToExport[i];
            var matPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(materialsDir, asset.SafeName + ".mat"));
            var metaPath = EnsureConfinedPath(state.RootDirWithSep, matPath + ".meta");

            try
            {
                var shaderTarget = ResolveMaterialShaderTarget(asset, state.EffectiveRenderPipeline);
                asset.MappedTargetShader = shaderTarget.TargetShaderName;
                asset.PreservedNativeShader = shaderTarget.PreservedNative;
                asset.FallbackToStandard = shaderTarget.IsFallbackToStandard;

                if (state.EffectiveRenderPipeline == UnityProjectRenderPipelineMode.BuiltIn)
                {
                    asset.HadKeywords = asset.Material.m_ValidKeywords is { Length: > 0 };
                    asset.HadNativeTextureSlots = asset.ResolvedTexEnvs.Any(static e => e.Texture != null && e.Texture.Exported);
                    WriteMaterialFileStreaming(matPath, asset);
                }
                else
                {
                    WriteSrpMaterialFileStreaming(matPath, asset, shaderTarget, state.EffectiveRenderPipeline);
                }
                WriteMaterialMetaFile(metaPath, asset.Guid);
                asset.Exported = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warning($"UnityProjectExporter: failed to export material '{asset.SafeName}': {ex.Message}");
                state.RecordAssetFailure(
                    "Material",
                    asset.Material.m_Name ?? asset.SafeName,
                    asset.Material.assetsFile?.fileName,
                    asset.Material.m_PathID,
                    "MaterialWriteError",
                    asset.SafeName + ".mat",
                    $"Failed to write material '{asset.SafeName}': {ex.Message}");
            }
        }
    }

    private static void ExportColliderAuxiliaryMeshes(ExportState state, string assetsDir, CancellationToken cancellationToken)
    {
        string? collidersDir = null;

        for (int i = 0; i < state.ColliderAuxiliaryTargets.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = state.ColliderAuxiliaryTargets[i];

            Mesh? colliderMeshToRelease = null;
            bool colliderMeshWasProcessed = true;

            Mesh? ResolveColliderMesh(PPtr<Mesh> meshPtr)
            {
                Mesh? resolved = null;
                if (target.ResolvedMesh != null)
                {
                    resolved = target.ResolvedMesh;
                }
                else if (!meshPtr.IsNull && meshPtr.TryGet(out var directMesh) && directMesh != null)
                {
                    resolved = directMesh;
                }
                else if (!meshPtr.IsNull)
                {
                    foreach (var sf in state.GetAssetsFilesSnapshot(target.ColliderObject.assetsFile?.assetsManager))
                    {
                        if (sf.TryGetObject(meshPtr.m_PathID, out var found) && found is Mesh foundMesh)
                        {
                            resolved = foundMesh;
                            break;
                        }
                    }
                }

                if (resolved != null)
                {
                    colliderMeshToRelease = resolved;
                    colliderMeshWasProcessed = resolved.IsDataProcessed;
                }

                return resolved;
            }

            ColliderMeshGeometry? geometry;
            try
            {
                geometry = ColliderMeshConverter.TryBuildColliderMesh(
                    target.ColliderObject,
                    target.OwnerGameObjectName,
                    fieldProvider: obj => ReadColliderFields(obj, state),
                    meshResolver: ResolveColliderMesh);
            }
            finally
            {
                if (colliderMeshToRelease != null && !colliderMeshWasProcessed)
                {
                    colliderMeshToRelease.ReleaseProcessedData();
                }
            }

            if (geometry == null || geometry.VertexCount == 0 || geometry.TriangleCount == 0)
            {
                state.RecordAssetSkipped(
                    target.ColliderObject.type.ToString(),
                    target.OwnerGameObjectName,
                    target.ColliderObject.assetsFile?.fileName,
                    target.ColliderObject.m_PathID,
                    "EmptyColliderGeometry",
                    "ColliderAuxiliaryMesh",
                    $"Collider on '{target.OwnerGameObjectName}' produced no auxiliary mesh geometry.");
                continue;
            }

            if (collidersDir == null)
            {
                collidersDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Colliders"));
                WriteFolderMeta(state.RootDirWithSep, Path.Combine(assetsDir, "Colliders.meta"), "Colliders");
            }

            var safeGoStem = SanitizeFileName(target.OwnerGameObjectName, "GameObject");
            var safeColliderFileName = state.AllocateUniqueAssetName(
                state.UsedColliderFileNames,
                $"{safeGoStem}_Collider_{geometry.ColliderKind}",
                "Collider",
                target.ColliderObject.m_PathID);

            var objPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(collidersDir, safeColliderFileName + ".obj"));
            var metaPath = EnsureConfinedPath(state.RootDirWithSep, objPath + ".meta");
            var guid = ComputeUnityAssetGuid(
                "collider-mesh",
                target.ColliderObject.assetsFile?.fileName,
                target.ColliderObject.m_PathID,
                safeColliderFileName);

            try
            {
                var colliderGroupName = SanitizeObjGroupName(safeColliderFileName, "Collider");
                ColliderMeshConverter.WriteObj(geometry, objPath, colliderGroupName);
                WriteModelImporterMetaFile(metaPath, guid, colliderGroupName);
                state.ColliderMeshesExported++;
            }
            catch (Exception ex)
            {
                Logger.Warning($"UnityProjectExporter: failed to export auxiliary collider mesh '{safeColliderFileName}': {ex.Message}");
                state.RecordAssetFailure(
                    target.ColliderObject.type.ToString(),
                    target.OwnerGameObjectName,
                    target.ColliderObject.assetsFile?.fileName,
                    target.ColliderObject.m_PathID,
                    "ColliderMeshWriteError",
                    safeColliderFileName + ".obj",
                    $"Failed to write auxiliary collider mesh '{safeColliderFileName}': {ex.Message}");
            }
        }
    }

    private static void WriteMaterialFileStreaming(string matPath, ExportedMaterialAsset asset)
    {
        var mat = asset.Material;
        using var fs = new FileStream(matPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        int shaderFileId = 46; // Unity built-in Standard fallback
        if (!string.IsNullOrEmpty(asset.OriginalShaderName)
            && BuiltInUnityShaderFileIds.TryGetValue(asset.OriginalShaderName, out var knownId))
        {
            shaderFileId = knownId;
        }

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.WriteLine("--- !u!21 &2100000");
        sw.WriteLine("Material:");
        sw.WriteLine("  serializedVersion: 8");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, string.IsNullOrEmpty(mat.m_Name) ? asset.SafeName : mat.m_Name);
        sw.WriteLine();
        if (!string.IsNullOrEmpty(asset.OriginalShaderName))
        {
            sw.Write("  # OriginalShader: ");
            WriteSanitizedYamlComment(sw, asset.OriginalShaderName);
            sw.WriteLine();
        }
        sw.Write("  m_Shader: {fileID: ");
        WriteInvariant(sw, shaderFileId);
        sw.WriteLine(", guid: 0000000000000000f000000000000000, type: 0}");

        WriteYamlStringArray(sw, "  m_ValidKeywords", mat.m_ValidKeywords);
        WriteYamlStringArray(sw, "  m_InvalidKeywords", mat.m_InvalidKeywords);

        sw.Write("  m_LightmapFlags: ");
        WriteInvariant(sw, mat.m_LightmapFlags);
        sw.WriteLine();
        sw.Write("  m_EnableInstancingVariants: ");
        sw.WriteLine(mat.m_EnableInstancingVariants ? "1" : "0");
        sw.Write("  m_DoubleSidedGI: ");
        sw.WriteLine(mat.m_DoubleSidedGI ? "1" : "0");
        sw.Write("  m_CustomRenderQueue: ");
        int effectiveQueue = mat.m_CustomRenderQueue;
        if (shaderFileId == 46 && effectiveQueue >= 0)
        {
            // Built-in Standard enforces strict queue bands per RenderType tag:
            // Opaque/unset: -1..2449, TransparentCutout: 2450..2500, Transparent: 2501..3999.
            string? renderType = null;
            if (mat.stringTagMap != null)
            {
                for (int i = 0; i < mat.stringTagMap.Length; i++)
                {
                    if (string.Equals(mat.stringTagMap[i].Key, "RenderType", StringComparison.OrdinalIgnoreCase))
                    {
                        renderType = mat.stringTagMap[i].Value;
                        break;
                    }
                }
            }

            bool outOfBand = string.Equals(renderType, "TransparentCutout", StringComparison.OrdinalIgnoreCase)
                ? (effectiveQueue < 2450 || effectiveQueue > 2500)
                : string.Equals(renderType, "Transparent", StringComparison.OrdinalIgnoreCase)
                    ? (effectiveQueue < 2501 || effectiveQueue > 3999)
                    : effectiveQueue > 2449;
            if (outOfBand)
            {
                effectiveQueue = -1;
            }
        }
        WriteInvariant(sw, effectiveQueue);
        sw.WriteLine();

        if (mat.stringTagMap == null || mat.stringTagMap.Length == 0)
        {
            sw.WriteLine("  stringTagMap: {}");
        }
        else
        {
            sw.WriteLine("  stringTagMap:");
            for (int i = 0; i < mat.stringTagMap.Length; i++)
            {
                sw.Write("    ");
                WriteYamlKey(sw, mat.stringTagMap[i].Key);
                sw.Write(": ");
                WriteYamlScalarString(sw, mat.stringTagMap[i].Value);
                sw.WriteLine();
            }
        }

        WriteYamlStringArray(sw, "  disabledShaderPasses", mat.disabledShaderPasses);

        sw.WriteLine("  m_SavedProperties:");
        sw.WriteLine("    serializedVersion: 3");

        // Build effective m_TexEnvs preserving all original properties while aliasing URP/ShaderGraph
        // primary albedo (_BaseMap, _BaseColorMap, etc.) -> _MainTex and normal -> _BumpMap using
        // ModelConverter's shared texture slot classifier so Built-in Standard renders textures immediately.
        var effectiveTexEnvs = new List<(string PropName, ExportedTextureAsset? Texture, Vector2 Scale, Vector2 Offset)>(asset.ResolvedTexEnvs.Count + 2);
        bool hasBoundMainTex = false;
        bool hasBoundBumpMap = false;
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset, int Priority)? bestAlbedo = null;
        (ExportedTextureAsset Texture, Vector2 Scale, Vector2 Offset)? bestNormal = null;

        for (int i = 0; i < asset.ResolvedTexEnvs.Count; i++)
        {
            var entry = asset.ResolvedTexEnvs[i];
            effectiveTexEnvs.Add(entry);
            if (entry.Texture != null && entry.Texture.Exported)
            {
                if (string.Equals(entry.PropName, "_MainTex", StringComparison.Ordinal))
                {
                    hasBoundMainTex = true;
                }
                else if (string.Equals(entry.PropName, "_BumpMap", StringComparison.Ordinal))
                {
                    hasBoundBumpMap = true;
                }

                int dest = ModelConverter.GetTextureDestination(entry.PropName);
                if (dest == 0 && !entry.Texture.IsNormalMap)
                {
                    int prio = ModelConverter.GetDiffuseSlotPriority(entry.PropName);
                    if (!bestAlbedo.HasValue || prio < bestAlbedo.Value.Priority)
                    {
                        bestAlbedo = (entry.Texture, entry.Scale, entry.Offset, prio);
                    }
                }
                else if (dest == 1 && !bestNormal.HasValue)
                {
                    bestNormal = (entry.Texture, entry.Scale, entry.Offset);
                }
            }
        }

        if (!hasBoundMainTex && bestAlbedo.HasValue)
        {
            int existingIdx = effectiveTexEnvs.FindIndex(static e => string.Equals(e.PropName, "_MainTex", StringComparison.Ordinal));
            var aliased = ("_MainTex", (ExportedTextureAsset?)bestAlbedo.Value.Texture, bestAlbedo.Value.Scale, bestAlbedo.Value.Offset);
            if (existingIdx >= 0) effectiveTexEnvs[existingIdx] = aliased;
            else effectiveTexEnvs.Insert(0, aliased);
        }

        if (!hasBoundBumpMap && bestNormal.HasValue)
        {
            int existingIdx = effectiveTexEnvs.FindIndex(static e => string.Equals(e.PropName, "_BumpMap", StringComparison.Ordinal));
            var aliased = ("_BumpMap", (ExportedTextureAsset?)bestNormal.Value.Texture, bestNormal.Value.Scale, bestNormal.Value.Offset);
            if (existingIdx >= 0) effectiveTexEnvs[existingIdx] = aliased;
            else effectiveTexEnvs.Add(aliased);
        }

        if (effectiveTexEnvs.Count == 0)
        {
            sw.WriteLine("    m_TexEnvs: []");
        }
        else
        {
            sw.WriteLine("    m_TexEnvs:");
            for (int i = 0; i < effectiveTexEnvs.Count; i++)
            {
                var (propName, texAsset, scale, offset) = effectiveTexEnvs[i];
                sw.Write("    - ");
                WriteYamlKey(sw, propName);
                sw.WriteLine(":");
                sw.Write("        m_Texture: ");
                if (texAsset != null && texAsset.Exported)
                {
                    sw.Write("{fileID: 2800000, guid: ");
                    sw.Write(texAsset.Guid);
                    sw.WriteLine(", type: 3}");
                }
                else
                {
                    sw.WriteLine("{fileID: 0}");
                }
                sw.Write("        m_Scale: {x: ");
                WriteFloat(sw, scale.X);
                sw.Write(", y: ");
                WriteFloat(sw, scale.Y);
                sw.WriteLine("}");
                sw.Write("        m_Offset: {x: ");
                WriteFloat(sw, offset.X);
                sw.Write(", y: ");
                WriteFloat(sw, offset.Y);
                sw.WriteLine("}");
            }
        }

        var ints = mat.m_SavedProperties?.m_Ints;
        if (ints == null || ints.Length == 0)
        {
            sw.WriteLine("    m_Ints: []");
        }
        else
        {
            sw.WriteLine("    m_Ints:");
            for (int i = 0; i < ints.Length; i++)
            {
                sw.Write("    - ");
                WriteYamlKey(sw, ints[i].Key);
                sw.Write(": ");
                WriteInvariant(sw, ints[i].Value);
                sw.WriteLine();
            }
        }

        var floats = mat.m_SavedProperties?.m_Floats;
        if (floats == null || floats.Length == 0)
        {
            sw.WriteLine("    m_Floats: []");
        }
        else
        {
            sw.WriteLine("    m_Floats:");
            for (int i = 0; i < floats.Length; i++)
            {
                sw.Write("    - ");
                WriteYamlKey(sw, floats[i].Key);
                sw.Write(": ");
                WriteFloat(sw, floats[i].Value);
                sw.WriteLine();
            }
        }

        var colors = mat.m_SavedProperties?.m_Colors;
        if (colors == null || colors.Length == 0)
        {
            sw.WriteLine("    m_Colors: []");
        }
        else
        {
            bool hasMainColor = false;
            Color? baseColorFallback = null;
            sw.WriteLine("    m_Colors:");
            for (int i = 0; i < colors.Length; i++)
            {
                var kv = colors[i];
                if (string.Equals(kv.Key, "_Color", StringComparison.Ordinal))
                {
                    hasMainColor = true;
                }
                else if (string.Equals(kv.Key, "_BaseColor", StringComparison.Ordinal))
                {
                    baseColorFallback = kv.Value;
                }

                WriteMaterialColorProperty(sw, kv.Key, kv.Value);
            }

            if (!hasMainColor && baseColorFallback.HasValue)
            {
                WriteMaterialColorProperty(sw, "_Color", baseColorFallback.Value);
            }
        }
    }

    private static void WriteMaterialColorProperty(StreamWriter sw, string key, Color c)
    {
        sw.Write("    - ");
        WriteYamlKey(sw, key);
        sw.Write(": {r: ");
        WriteFloat(sw, c.R);
        sw.Write(", g: ");
        WriteFloat(sw, c.G);
        sw.Write(", b: ");
        WriteFloat(sw, c.B);
        sw.Write(", a: ");
        WriteFloat(sw, c.A);
        sw.WriteLine("}");
    }

    private static void WriteMaterialMetaFile(string metaPath, string guid)
    {
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(guid);
        sw.WriteLine("NativeFormatImporter:");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  mainObjectFileID: 2100000");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    // Manifest Building

    private static UnityProjectExportStatistics BuildStatistics(ExportState state)
    {
        return new UnityProjectExportStatistics
        {
            GameObjects = state.TotalAdditiveGameObjectsOverride ?? state.SceneNodes.Count,
            ActiveGameObjects = state.ActiveGameObjects,
            InactiveGameObjects = state.InactiveGameObjects,
            Transforms = state.TransformCount,
            MeshFilters = state.MeshFilterCount,
            MeshRenderers = state.MeshRendererCount,
            SkinnedMeshRenderers = state.SkinnedMeshRendererCount,
            ShadowsOnlyRenderers = state.ShadowsOnlyRendererCount,
            Cameras = state.CameraCount,
            Lights = state.LightCount,
            LODGroups = state.LodGroupCount,
            Colliders = state.ColliderCount,
            Terrains = state.TerrainCount,
            NativeTerrains = state.NativeTerrainAssets.Count(static t => t.Exported),
            TerrainLayers = state.TerrainLayersToExport.Count(static l => l.Exported),
            PrefabInstances = state.PrefabInstanceCount,
            PrefabVariants = state.PrefabVariantCount,
            Rigidbodies = state.RigidbodyCount,
            Joints = state.JointCount,
            NavMeshDataAssets = state.NavMeshDataToExport.Count(static n => n.Exported),
            NavMeshComponents = state.NavMeshComponentCount,
            VisualEffects = state.VisualEffectCount,
            VisualEffectAssets = state.VfxAssetsToExport.Count(static v => v.Exported),
            UiDocuments = state.UiDocumentCount,
            UiToolkitAssets = state.UiToolkitAssetsToExport.Count(static u => u.Exported && !u.IsTmpAsset),
            TmpAssets = state.UiToolkitAssetsToExport.Count(static u => u.Exported && u.IsTmpAsset),
            MonoBehaviours = state.MonoBehaviourCount,
            Canvases = state.CanvasCount,
            CanvasGroups = state.CanvasGroupCount,
            CanvasRenderers = state.CanvasRendererCount,
            ParticleSystems = state.ParticleSystemCount,
            ParticleSystemRenderers = state.ParticleSystemRendererCount,
            PlayableDirectors = state.PlayableDirectorCount,
            TimelineAssets = state.TimelinesToExport.Count(static t => t.Exported),
            TimelineTracks = state.TimelinesToExport.Where(static t => t.Exported).Sum(static t => t.Tracks.Count),
            TimelineClips = state.TimelinesToExport.Where(static t => t.Exported).Sum(static t => t.Tracks.Sum(static tr => tr.Clips.Count)),
            UniqueMeshes = state.MeshesToExport.Count(static m => m.Exported) + state.TerrainAssets.Count(static t => t.HasExportedMesh),
            UniqueMaterials = state.MaterialsToExport.Count(static m => m.Exported) + (state.Options.ExportMaterials ? state.TerrainAssets.Count(static t => t.HasExportedMesh) : 0),
            UniqueTextures = state.TexturesToExport.Count(static t => t.Exported)
                + state.TerrainAssets.Count(static t => t.HasBakedTexture)
                + state.TerrainAssets.Count(static t => t.HasBakedNormalTexture)
                + state.TerrainAssets.Count(static t => t.HasBakedMaskTexture)
                + state.TerrainHolesMasksExported,
            UniqueSprites = state.SpritesToExport.Count(static s => s.Exported),
            UniqueFonts = state.FontsToExport.Count(static f => f.Exported),
            UniqueAnimationClips = state.AnimationClipsToExport.Count(static a => a.Exported),
            UniqueAudioClips = state.AudioClipsToExport.Count(static a => a.Exported),
            UniqueComputeShaders = state.ComputeShadersToExport.Count(static c => c.Exported),
            ColliderMeshesExported = state.ColliderMeshesExported,
            LodGroupsFiltered = state.LodGroupsFiltered,
            RenderersSkippedByLodFilter = state.RenderersSkippedByLodFilter
        };
    }

    private static UnityProjectExportManifest BuildManifest(
        UnityProjectExportOptions options,
        string safeSceneName,
        string unityVersion,
        long elapsedMs,
        string outputDirFull,
        string sceneFilePath,
        string? prefabFilePath,
        string? unityPackagePath,
        ExportState state,
        UnityProjectScriptExportSummary? scriptSummary)
    {
        var layersUsed = new SortedDictionary<int, string>();
        foreach (var layerIdx in state.UsedLayers)
        {
            layersUsed[layerIdx] = GetLayerDisplayName(layerIdx, state.UsedLayers);
        }

        var mappedByShaderName = new Dictionary<string, (string MappedTarget, bool PreservedNative)>(StringComparer.Ordinal);
        for (int i = 0; i < state.MaterialsToExport.Count; i++)
        {
            var m = state.MaterialsToExport[i];
            if (m.Exported && !string.IsNullOrEmpty(m.OriginalShaderName) && !mappedByShaderName.ContainsKey(m.OriginalShaderName))
            {
                mappedByShaderName[m.OriginalShaderName] = (m.MappedTargetShader, m.PreservedNativeShader);
            }
        }

        var shadersReferenced = state.ShaderUsage
            .OrderByDescending(static kv => kv.Value.Count)
            .ThenBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(kv =>
            {
                var mapped = mappedByShaderName.TryGetValue(kv.Key, out var info)
                    ? info
                    : (MappedTarget: "Standard", PreservedNative: false);
                return new UnityProjectShaderReference
                {
                    ShaderName = kv.Key,
                    UsageCount = kv.Value.Count,
                    IsCustom = kv.Value.IsCustom,
                    ShaderFamily = ShaderConversionClassifier.DescribeShaderFamily(kv.Key),
                    MappedTargetShader = mapped.MappedTarget,
                    PreservedNativeShader = mapped.PreservedNative
                };
            })
            .ToList();

        var scriptsReferenced = state.ScriptUsage.Values
            .OrderByDescending(static s => s.Count)
            .ThenBy(static s => s.Assembly, StringComparer.Ordinal)
            .ThenBy(static s => s.Namespace, StringComparer.Ordinal)
            .ThenBy(static s => s.ClassName, StringComparer.Ordinal)
            .Select(static s => new UnityProjectScriptReference
            {
                Assembly = s.Assembly,
                Namespace = s.Namespace,
                ClassName = s.ClassName,
                DeterministicGuid = s.Guid,
                InstanceCount = s.Count,
                RecoveryKind = s.RecoveryKind,
                SourceOrigin = s.SourceOrigin,
                RelativeAssetPath = s.RelativeAssetPath,
                FieldCount = s.FieldCount
            })
            .ToList();

        var effectiveScriptMode = ResolveEffectiveScriptRecoveryMode(options);
        var scriptRecoverySummary = new UnityProjectScriptRecoverySummary
        {
            Mode = effectiveScriptMode.ToString(),
            TotalScriptsReferenced = scriptsReferenced.Count,
            OfficialUnityPackageCount = scriptsReferenced.Count(static s => s.SourceOrigin == ScriptSourceOrigin.OfficialUnityPackage),
            RecoveredSourceCount = scriptsReferenced.Count(static s => s.RecoveryKind == ScriptRecoveryKind.RecoveredSource && s.SourceOrigin != ScriptSourceOrigin.OfficialUnityPackage),
            ApproximateDecompiledCount = scriptsReferenced.Count(static s => s.RecoveryKind == ScriptRecoveryKind.ApproximateDecompiled),
            StructuralStubCount = scriptsReferenced.Count(static s => s.RecoveryKind == ScriptRecoveryKind.StructuralStub),
            UnavailableCount = scriptsReferenced.Count(static s => s.RecoveryKind == ScriptRecoveryKind.Unavailable),
            GeneratedStubFilesCount = state.GeneratedStubFilesCount
        };

        var missingAssetsSorted = state.MissingAssets
            .OrderBy(static m => m.AssetType, StringComparer.Ordinal)
            .ThenBy(static m => m.SourceFile, StringComparer.Ordinal)
            .ThenBy(static m => m.PathId)
            .ToList();

        var identity = ExportBuildIdentity.Resolve(typeof(UnityProjectExporterService).Assembly);
        var stats = BuildStatistics(state);
        var unifiedDiagnostics = BuildUnifiedDiagnostics(state, options);
        var (skippedCount, partialCount, failedCount) = ComputeDiagnosticOutcomeCounts(state, stats, unifiedDiagnostics);
        var status = ExportReport.ComputeOutcomeStatus(
            exportedCount: Math.Max(1, stats.GameObjects),
            skippedCount: skippedCount,
            partialCount: partialCount,
            failedCount: failedCount);

        string ManifestPath(string path) => options.RelativeManifestPaths ? Path.GetRelativePath(outputDirFull, path) : path;

        return new UnityProjectExportManifest
        {
            Status = status,
            ExporterVersion = identity.DisplayVersion,
            CommitHash = identity.CommitHash,
            BuildChannel = identity.BuildChannel,
            SceneName = safeSceneName,
            ScenePath = options.ScenePath ?? string.Empty,
            UnityVersion = unityVersion,
            ExportTimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ElapsedMs = elapsedMs,
            OutputDirectory = options.RelativeManifestPaths ? "." : outputDirFull,
            SceneFilePath = string.IsNullOrEmpty(sceneFilePath) ? sceneFilePath : ManifestPath(sceneFilePath),
            PrefabFilePath = prefabFilePath == null ? null : ManifestPath(prefabFilePath),
            UnityPackagePath = unityPackagePath == null ? null : ManifestPath(unityPackagePath),
            Options = BuildExportOptionsDictionary(options),
            AdditionalScenes = state.AdditiveSceneEntries.Count > 0
                ? state.AdditiveSceneEntries.Select(static a => a.SceneName).ToList()
                : (options.AdditionalSceneNames != null
                    ? options.AdditionalSceneNames.Where(static n => !string.IsNullOrWhiteSpace(n)).ToList()
                    : new List<string>()),
            AdditiveScenes = new List<UnityAdditiveSceneManifestEntry>(state.AdditiveSceneEntries),
            SharedCrossSceneDependencies = new SortedDictionary<string, List<string>>(state.SharedCrossSceneDependencies, StringComparer.Ordinal),
            TerrainExports = BuildTerrainExportManifestEntries(state),
            TimelineExports = BuildTimelineExportManifestEntries(state),
            PrefabLineageNotes = BuildPrefabLineageNotes(state),
            Statistics = stats,
            LayersUsed = layersUsed,
            DetectedRenderPipeline = FormatRenderPipelineLabel(state.DetectedRenderPipeline),
            EffectiveRenderPipeline = FormatRenderPipelineLabel(state.EffectiveRenderPipeline),
            MaterialPipelineSummary = BuildMaterialPipelineSummary(state),
            ShadersReferenced = shadersReferenced,
            ComputeShaders = BuildComputeShaderManifestEntries(state),
            ScriptsReferenced = scriptsReferenced,
            ResolvedDependencies = options.ResolvedDependencies != null
                ? options.ResolvedDependencies.Where(static d => !string.IsNullOrWhiteSpace(d)).OrderBy(static d => d, StringComparer.Ordinal).ToList()
                : new List<string>(),
            MissingDependencies = options.MissingDependencies != null
                ? options.MissingDependencies.Where(static d => !string.IsNullOrWhiteSpace(d)).OrderBy(static d => d, StringComparer.Ordinal).ToList()
                : new List<string>(),
            MissingAssets = missingAssetsSorted,
            IsPartial = state.TruncationDiagnostics.Count > 0 || status == ExportOutcomeStatus.Partial,
            TruncationDiagnostics = new List<UnityProjectTruncationDiagnostic>(state.TruncationDiagnostics),
            Diagnostics = unifiedDiagnostics,
            ScriptExportSummary = scriptSummary,
            ScriptRecoverySummary = scriptRecoverySummary,
            UiValidationReport = state.UiValidationReport
        };
    }

    private static UnityProjectScriptRecoveryMode ResolveEffectiveScriptRecoveryMode(UnityProjectExportOptions options)
    {
        if (options.ScriptRecoveryMode != UnityProjectScriptRecoveryMode.None)
        {
            return options.ScriptRecoveryMode;
        }
        return options.GenerateMonoBehaviourStubs
            ? UnityProjectScriptRecoveryMode.StubsForMissing
            : UnityProjectScriptRecoveryMode.None;
    }

    private static UnityProjectScriptExportSummary? RunScriptRecoveryAndStubGeneration(
        string rootDirFull,
        string rootDirWithSep,
        string assetsDir,
        UnityProjectExportOptions options,
        ExportState state,
        Action<int, int, string>? progressCallback,
        CancellationToken cancellationToken)
    {
        var effectiveMode = ResolveEffectiveScriptRecoveryMode(options);
        UnityProjectScriptExportSummary? scriptSummary = null;

        string? scriptsDir = null;
        if (options.IncludeScriptsCallback != null && effectiveMode != UnityProjectScriptRecoveryMode.StubsOnly)
        {
            progressCallback?.Invoke(88, 100, "Exporting managed C# scripts...");
            scriptsDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Scripts"));
            scriptSummary = options.IncludeScriptsCallback(scriptsDir, cancellationToken);
            var scriptsMetaPath = EnsureConfinedPath(rootDirWithSep, Path.Combine(assetsDir, "Scripts.meta"));
            if (!File.Exists(scriptsMetaPath))
            {
                WriteFolderMeta(rootDirWithSep, scriptsMetaPath, "Scripts");
            }
        }

        // Index any scripts already emitted under Assets/Scripts so we classify recovered vs approximate vs stub honestly.
        var existingByGuid = new Dictionary<string, (string RelPath, ScriptRecoveryKind Kind, ScriptSourceOrigin Origin)>(StringComparer.OrdinalIgnoreCase);
        string candidateScriptsDir = scriptsDir ?? Path.Combine(assetsDir, "Scripts");
        if (Directory.Exists(candidateScriptsDir))
        {
            foreach (var csPath in Directory.EnumerateFiles(candidateScriptsDir, "*.cs", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string metaPath = csPath + ".meta";
                string guid = ReadGuidFromMetaFile(metaPath);
                if (string.IsNullOrEmpty(guid))
                {
                    continue;
                }

                string relPath = Path.GetRelativePath(rootDirFull, csPath).Replace('\\', '/');
                if (!AssetStudio.SceneExport.Recovery.MonoBehaviourStubGenerator.TryParseScriptRecoveryHeaderFromFile(csPath, out var kind, out var origin))
                {
                    kind = ScriptRecoveryKind.RecoveredSource;
                    origin = ScriptSourceOrigin.MonoAssembly;
                }
                existingByGuid[guid] = (relPath, kind, origin);
            }
        }

        foreach (var counter in state.ScriptUsage.Values)
        {
            if (counter.IsOfficialUnityPackage)
            {
                continue;
            }
            if (existingByGuid.TryGetValue(counter.Guid, out var existing))
            {
                counter.RecoveryKind = existing.Kind;
                counter.SourceOrigin = existing.Origin;
                counter.RelativeAssetPath = existing.RelPath;
            }
        }

        bool shouldGenerateStubs = effectiveMode == UnityProjectScriptRecoveryMode.StubsForMissing
            || effectiveMode == UnityProjectScriptRecoveryMode.StubsOnly;

        int generatedStubs = 0;
        var stubWarnings = new List<string>();
        if (shouldGenerateStubs)
        {
            var targets = state.ScriptUsage.Values
                .Where(s => !s.IsOfficialUnityPackage
                    && (effectiveMode == UnityProjectScriptRecoveryMode.StubsOnly || !existingByGuid.ContainsKey(s.Guid)))
                .OrderBy(static s => s.Assembly, StringComparer.Ordinal)
                .ThenBy(static s => s.Namespace, StringComparer.Ordinal)
                .ThenBy(static s => s.ClassName, StringComparer.Ordinal)
                .ToList();

            if (targets.Count > 0)
            {
                progressCallback?.Invoke(89, 100, $"Generating {targets.Count:N0} structural MonoBehaviour stub(s)...");
                scriptsDir ??= EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Scripts"));
                var scriptsMetaPath = EnsureConfinedPath(rootDirWithSep, Path.Combine(assetsDir, "Scripts.meta"));
                if (!File.Exists(scriptsMetaPath))
                {
                    WriteFolderMeta(rootDirWithSep, scriptsMetaPath, "Scripts");
                }

                var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var existing in existingByGuid.Values)
                {
                    reservedPaths.Add(existing.RelPath);
                }

                for (int i = 0; i < targets.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var counter = targets[i];
                    var schema = BuildStubSchemaForScriptCounter(counter, options, state);
                    var stub = AssetStudio.SceneExport.Recovery.MonoBehaviourStubGenerator.GeneratePreview(schema);

                    string relPath = ReserveUniqueScriptRelativePath(stub.RelativeAssetPath, reservedPaths);
                    string fullCsPath = EnsureConfinedPath(rootDirWithSep, Path.Combine(rootDirFull, relPath.Replace('/', Path.DirectorySeparatorChar)));
                    string fullMetaPath = EnsureConfinedPath(rootDirWithSep, fullCsPath + ".meta");

                    string parentDir = Path.GetDirectoryName(fullCsPath)!;
                    Directory.CreateDirectory(parentDir);
                    EnsureFolderMetaChain(rootDirFull, rootDirWithSep, assetsDir, parentDir);

                    File.WriteAllText(fullCsPath, stub.CSharpSource, Utf8NoBom);
                    File.WriteAllText(fullMetaPath, stub.MetaFileContent, Utf8NoBom);

                    counter.RecoveryKind = ScriptRecoveryKind.StructuralStub;
                    counter.SourceOrigin = stub.SourceOrigin;
                    counter.RelativeAssetPath = relPath;
                    counter.FieldCount = stub.FieldCount;
                    generatedStubs++;
                }

                state.GeneratedStubFilesCount = generatedStubs;
            }
        }

        if (scriptSummary == null && generatedStubs > 0)
        {
            scriptSummary = new UnityProjectScriptExportSummary
            {
                ExportedScriptFiles = generatedStubs,
                ExportedAssemblies = state.ScriptUsage.Values
                    .Where(static s => s.RecoveryKind == ScriptRecoveryKind.StructuralStub)
                    .Select(static s => UnityProjectGuidUtility.NormalizeAssemblyShortName(s.Assembly))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count(),
                OutputDirectory = scriptsDir ?? string.Empty,
                RecoveredSourceCount = state.ScriptUsage.Values.Count(static s => s.RecoveryKind == ScriptRecoveryKind.RecoveredSource && !s.IsOfficialUnityPackage),
                ApproximateDecompiledCount = state.ScriptUsage.Values.Count(static s => s.RecoveryKind == ScriptRecoveryKind.ApproximateDecompiled),
                StructuralStubCount = state.ScriptUsage.Values.Count(static s => s.RecoveryKind == ScriptRecoveryKind.StructuralStub),
                UnavailableCount = state.ScriptUsage.Values.Count(static s => s.RecoveryKind == ScriptRecoveryKind.Unavailable),
                Warnings = stubWarnings
            };
        }
        else if (scriptSummary != null)
        {
            var mergedWarnings = new List<string>(scriptSummary.Warnings);
            mergedWarnings.AddRange(stubWarnings);
            scriptSummary = new UnityProjectScriptExportSummary
            {
                ExportedScriptFiles = scriptSummary.ExportedScriptFiles + generatedStubs,
                ExportedAssemblies = scriptSummary.ExportedAssemblies,
                OutputDirectory = scriptSummary.OutputDirectory,
                RecoveredSourceCount = state.ScriptUsage.Values.Count(static s => s.RecoveryKind == ScriptRecoveryKind.RecoveredSource && !s.IsOfficialUnityPackage),
                ApproximateDecompiledCount = state.ScriptUsage.Values.Count(static s => s.RecoveryKind == ScriptRecoveryKind.ApproximateDecompiled),
                StructuralStubCount = state.ScriptUsage.Values.Count(static s => s.RecoveryKind == ScriptRecoveryKind.StructuralStub),
                UnavailableCount = state.ScriptUsage.Values.Count(static s => s.RecoveryKind == ScriptRecoveryKind.Unavailable),
                Warnings = mergedWarnings
            };
        }

        return scriptSummary;
    }

    private static AssetStudio.SceneExport.Recovery.MonoBehaviourStubSchema BuildStubSchemaForScriptCounter(
        ScriptUsageCounter counter,
        UnityProjectExportOptions options,
        ExportState state)
    {
        // Priority 1: IL2CPP DummyDll metadata-only inspection
        if (!string.IsNullOrWhiteSpace(options.Il2CppDummyDllDirectory)
            && AssetStudio.SceneExport.Recovery.MonoBehaviourStubGenerator.TryBuildSchemaFromAssemblyDirectory(
                options.Il2CppDummyDllDirectory,
                counter.Assembly,
                counter.Namespace,
                counter.ClassName,
                isIl2CppDummyDll: true,
                out var il2cppSchema)
            && il2cppSchema != null)
        {
            return il2cppSchema;
        }

        // Priority 2: Mono Managed assemblies metadata-only inspection
        if (!string.IsNullOrWhiteSpace(options.ManagedAssembliesDirectory)
            && AssetStudio.SceneExport.Recovery.MonoBehaviourStubGenerator.TryBuildSchemaFromAssemblyDirectory(
                options.ManagedAssembliesDirectory,
                counter.Assembly,
                counter.Namespace,
                counter.ClassName,
                isIl2CppDummyDll: false,
                out var monoSchema)
            && monoSchema != null)
        {
            return monoSchema;
        }

        // Priority 3: Live MonoBehaviour TypeTree
        if (counter.SampleBehaviour?.serializedType?.m_Type?.m_Nodes is { Count: > 0 } typeTreeNodes)
        {
            _ = typeTreeNodes;
            return AssetStudio.SceneExport.Recovery.MonoBehaviourStubGenerator.BuildSchemaFromTypeTree(
                counter.SampleScript,
                counter.SampleBehaviour.serializedType.m_Type,
                counter.ClassName);
        }

        // Priority 4: Dumped fields from MonoBehaviourFieldProvider / AssemblyLoader
        if (counter.SampleBehaviour != null)
        {
            var dumped = ReadMonoBehaviourFields(counter.SampleBehaviour, state, recordDiagnostics: false);
            if (dumped != null && dumped.Count > 0)
            {
                return AssetStudio.SceneExport.Recovery.MonoBehaviourStubGenerator.BuildSchemaFromOrderedDictionary(
                    counter.ClassName,
                    counter.Namespace,
                    counter.Assembly,
                    dumped);
            }
        }

        // Priority 5: Metadata-only empty structural stub (preserves exact MonoScript GUID and compiles cleanly)
        return new AssetStudio.SceneExport.Recovery.MonoBehaviourStubSchema(
            ClassName: counter.ClassName,
            NamespaceName: counter.Namespace,
            AssemblyName: counter.Assembly,
            Fields: Array.Empty<AssetStudio.SceneExport.Recovery.MonoBehaviourStubFieldDescriptor>(),
            SourceOrigin: ScriptSourceOrigin.Unknown);
    }

    private static string ReadGuidFromMetaFile(string metaPath)
    {
        if (!File.Exists(metaPath)) return string.Empty;
        try
        {
            using var sr = new StreamReader(metaPath, Encoding.UTF8);
            for (int i = 0; i < 8; i++)
            {
                string? line = sr.ReadLine();
                if (line == null) break;
                if (line.StartsWith("guid:", StringComparison.Ordinal))
                {
                    var guid = line["guid:".Length..].Trim();
                    return guid.Length == 32 ? guid.ToLowerInvariant() : string.Empty;
                }
            }
        }
        catch
        {
        }
        return string.Empty;
    }

    private static string ReserveUniqueScriptRelativePath(string relativePath, HashSet<string> reservedPaths)
    {
        var normalized = relativePath.Replace('\\', '/');
        if (reservedPaths.Add(normalized))
        {
            return normalized;
        }

        string dir = Path.GetDirectoryName(normalized)?.Replace('\\', '/') ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(normalized);
        string ext = Path.GetExtension(normalized);
        for (int suffix = 2; suffix < int.MaxValue; suffix++)
        {
            string candidate = string.IsNullOrEmpty(dir) ? $"{stem}_{suffix}{ext}" : $"{dir}/{stem}_{suffix}{ext}";
            if (reservedPaths.Add(candidate))
            {
                return candidate;
            }
        }
        return normalized;
    }

    private static void EnsureFolderMetaChain(string rootDirFull, string rootDirWithSep, string assetsDir, string leafDir)
    {
        string current = Path.GetFullPath(leafDir);
        string assetsFull = Path.GetFullPath(assetsDir);
        while (!string.IsNullOrEmpty(current) && !string.Equals(current, assetsFull, StringComparison.OrdinalIgnoreCase))
        {
            if (!current.StartsWith(assetsFull, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            string metaPath = EnsureConfinedPath(rootDirWithSep, current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".meta");
            if (!File.Exists(metaPath))
            {
                string relKey = Path.GetRelativePath(rootDirFull, current).Replace('\\', '/');
                WriteFolderMeta(rootDirWithSep, metaPath, relKey);
            }
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            current = parent;
        }
    }

    private static SortedDictionary<string, string> BuildExportOptionsDictionary(UnityProjectExportOptions options)
    {
        return new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["includeInactive"] = options.IncludeInactive.ToString(CultureInfo.InvariantCulture),
            ["targetLodLevel"] = options.TargetLodLevel?.ToString(CultureInfo.InvariantCulture) ?? "all",
            ["exportMeshes"] = options.ExportMeshes.ToString(CultureInfo.InvariantCulture),
            ["exportMaterials"] = options.ExportMaterials.ToString(CultureInfo.InvariantCulture),
            ["exportComputeShaders"] = options.ExportComputeShaders.ToString(CultureInfo.InvariantCulture),
            ["includeComputeShaderDisassembly"] = options.IncludeComputeShaderDisassembly.ToString(CultureInfo.InvariantCulture),
            ["targetRenderPipeline"] = options.TargetRenderPipeline.ToString(),
            ["exportTextures"] = options.ExportTextures.ToString(CultureInfo.InvariantCulture),
            ["exportMonoBehaviours"] = options.ExportMonoBehaviours.ToString(CultureInfo.InvariantCulture),
            ["exportTerrains"] = options.ExportTerrains.ToString(CultureInfo.InvariantCulture),
            ["terrainExportMode"] = options.TerrainExportMode.ToString(),
            ["exportColliders"] = options.ExportColliders.ToString(CultureInfo.InvariantCulture),
            ["exportPhysicsComponents"] = options.ExportPhysicsComponents.ToString(CultureInfo.InvariantCulture),
            ["exportNavigationComponents"] = options.ExportNavigationComponents.ToString(CultureInfo.InvariantCulture),
            ["exportVfxGraphComponents"] = options.ExportVfxGraphComponents.ToString(CultureInfo.InvariantCulture),
            ["exportUiToolkitComponents"] = options.ExportUiToolkitComponents.ToString(CultureInfo.InvariantCulture),
            ["exportPlayableDirectors"] = options.ExportPlayableDirectors.ToString(CultureInfo.InvariantCulture),
            ["exportPrefabInstances"] = options.ExportPrefabInstances.ToString(CultureInfo.InvariantCulture),
            ["exportColliderAuxiliaryMeshes"] = options.ExportColliderAuxiliaryMeshes.ToString(CultureInfo.InvariantCulture),
            ["alsoBuildUnityPackage"] = options.AlsoBuildUnityPackage.ToString(CultureInfo.InvariantCulture),
            ["maxYamlDepth"] = options.MaxYamlSerializationDepth.ToString(CultureInfo.InvariantCulture),
            ["maxYamlCollectionElements"] = options.MaxYamlCollectionElements.ToString(CultureInfo.InvariantCulture),
            ["maxYamlByteArrayLength"] = options.MaxYamlByteArrayLength.ToString(CultureInfo.InvariantCulture)
        };
    }

    private static List<ExportDiagnostic> BuildUnifiedDiagnostics(ExportState state, UnityProjectExportOptions options)
    {
        var list = new List<ExportDiagnostic>();
        foreach (var trunc in state.TruncationDiagnostics)
        {
            list.Add(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Warning,
                Outcome = ExportItemOutcome.Partial,
                Code = "Truncation",
                AssetName = trunc.AssetName,
                AssetType = trunc.AssetType,
                SourceFile = trunc.SourceFile,
                PathId = trunc.PathId,
                FieldOrResource = trunc.FieldPath,
                Message = $"Field '{trunc.FieldPath}' truncated at {trunc.LimitKind}={trunc.LimitValue} ({trunc.OmittedCount} of {trunc.TotalCount} omitted).",
                LimitKind = trunc.LimitKind,
                LimitValue = trunc.LimitValue,
                TotalCount = trunc.TotalCount,
                OmittedCount = trunc.OmittedCount
            });
        }

        foreach (var missing in state.MissingAssets)
        {
            list.Add(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Warning,
                Outcome = ExportItemOutcome.Partial,
                Code = "MissingAsset",
                AssetName = missing.OwnerGameObject,
                AssetType = missing.AssetType,
                SourceFile = missing.SourceFile,
                PathId = missing.PathId,
                Message = $"Referenced {missing.AssetType} (PathID {missing.PathId}) could not be resolved."
            });
        }

        if (options.MissingDependencies != null)
        {
            foreach (var dep in options.MissingDependencies.Where(static d => !string.IsNullOrWhiteSpace(d)).OrderBy(static d => d, StringComparer.Ordinal))
            {
                list.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "MissingDependency",
                    FieldOrResource = dep,
                    Message = $"External dependency could not be resolved: {dep}"
                });
            }
        }

        foreach (var diag in state.SnapshotDiagnostics()
            .OrderBy(static d => d.Code, StringComparer.Ordinal)
            .ThenBy(static d => d.SourceFile, StringComparer.Ordinal)
            .ThenBy(static d => d.PathId)
            .ThenBy(static d => d.FieldOrResource, StringComparer.Ordinal))
        {
            list.Add(diag);
        }

        return list;
    }

    // Object & Asset Resolution Helpers

    private static string DetectUnityVersion(IReadOnlyList<GameObject> roots, string? explicitVersion)
    {
        if (!string.IsNullOrWhiteSpace(explicitVersion) && !string.Equals(explicitVersion.Trim(), "0.0.0", StringComparison.Ordinal))
        {
            return explicitVersion.Trim();
        }

        for (int i = 0; i < roots.Count; i++)
        {
            var ver = roots[i]?.assetsFile?.unityVersion;
            if (!string.IsNullOrWhiteSpace(ver)
                && !string.Equals(ver, "0.0.0", StringComparison.Ordinal)
                && !string.Equals(ver, "2.5.0f5", StringComparison.Ordinal))
            {
                return ver.Trim();
            }
        }

        return DefaultFallbackUnityVersion;
    }

    private static string ResolveUnityTagString(ushort tagId)
    {
        return tagId switch
        {
            0 => "Untagged",
            1 => "Respawn",
            2 => "Finish",
            3 => "EditorOnly",
            4 => "MainCamera",
            5 => "Player",
            6 => "GameController",
            _ => $"Tag_{tagId.ToString(CultureInfo.InvariantCulture)}"
        };
    }

    private static string GetLayerDisplayName(int layerIndex, SortedSet<int> usedLayers)
    {
        if (layerIndex >= 0 && layerIndex < UnityBuiltInLayers.Length)
        {
            var builtin = UnityBuiltInLayers[layerIndex];
            if (!string.IsNullOrEmpty(builtin))
            {
                return builtin;
            }
            return usedLayers.Contains(layerIndex) ? $"Layer_{layerIndex.ToString(CultureInfo.InvariantCulture)}" : string.Empty;
        }

        return usedLayers.Contains(layerIndex) ? $"Layer_{layerIndex.ToString(CultureInfo.InvariantCulture)}" : string.Empty;
    }

    private static bool IsExportedUnityComponentType(ClassIDType classId, UnityProjectExportOptions? options)
    {
        return classId switch
        {
            ClassIDType.Transform
            or ClassIDType.RectTransform
            or ClassIDType.MeshFilter
            or ClassIDType.MeshRenderer
            or ClassIDType.SkinnedMeshRenderer
            or ClassIDType.Animator
            or ClassIDType.Camera
            or ClassIDType.Light
            or ClassIDType.LODGroup => true,
            ClassIDType.Terrain => options?.ExportTerrains ?? true,
            ClassIDType.MonoBehaviour => options?.ExportMonoBehaviours ?? true,
            ClassIDType.Canvas
            or ClassIDType.CanvasGroup
            or ClassIDType.CanvasRenderer => options?.ExportUiComponents ?? true,
            ClassIDType.ParticleSystem
            or ClassIDType.ParticleSystemRenderer => options?.ExportParticleSystems ?? true,
            ClassIDType.BoxCollider
            or ClassIDType.SphereCollider
            or ClassIDType.CapsuleCollider
            or ClassIDType.MeshCollider => options?.ExportColliders ?? true,
            ClassIDType.TerrainCollider => (options?.ExportColliders ?? true) && ((options?.TerrainExportMode ?? UnityTerrainExportMode.ConvertedMesh) == UnityTerrainExportMode.NativeTerrainData || (options?.ExportPhysicsComponents ?? false)),
            ClassIDType.Rigidbody
            or ClassIDType.FixedJoint
            or ClassIDType.HingeJoint
            or ClassIDType.SpringJoint
            or ClassIDType.CharacterJoint
            or ClassIDType.ConfigurableJoint => options?.ExportPhysicsComponents ?? false,
            ClassIDType.NavMeshAgent
            or ClassIDType.NavMeshObstacle
            or ClassIDType.OffMeshLink => options?.ExportNavigationComponents ?? true,
            ClassIDType.VisualEffect => options?.ExportVfxGraphComponents ?? true,
            ClassIDType.PlayableDirector => options?.ExportPlayableDirectors ?? true,
            _ => false
        };
    }

    private static AssetStudio.Object? ResolveComponentObject(GameObject owner, PPtr<Component> compPtr, ExportState? state = null)
    {
        if (compPtr.m_FileID == 0 && owner.assetsFile != null)
        {
            if (owner.assetsFile.TryGetObject(compPtr.m_PathID, out var localObj))
            {
                return localObj;
            }

            // Skip lazily materializing unexported component types (e.g., AudioSource, Rigidbody,
            // PlayableDirector) whose metadata in ObjectInfoDic confirms they will not be emitted.
            if (owner.assetsFile.ObjectInfoDic != null
                && owner.assetsFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var localInfo)
                && localInfo != null
                && !IsExportedUnityComponentType(ClassIDTypeHelper.FromClassId(localInfo.classID), state?.Options))
            {
                return null;
            }
        }

        if (state?.Options.ObjectResolver != null && owner.assetsFile != null)
        {
            try
            {
                var custom = state.Options.ObjectResolver(owner.assetsFile, compPtr.m_FileID, compPtr.m_PathID);
                if (custom != null)
                {
                    return custom;
                }
            }
            catch
            {
            }
        }

        if (compPtr.TryGet<AssetStudio.Object>(out var comp) && comp != null)
        {
            return comp;
        }

        var files = state != null
            ? state.GetAssetsFilesSnapshot(owner.assetsFile?.assetsManager)
            : SnapshotAssetsFiles(owner.assetsFile?.assetsManager);
        foreach (var sf in files)
        {
            if (sf.TryGetObject(compPtr.m_PathID, out var found))
            {
                return found;
            }
        }

        return null;
    }

    private static Transform? ResolveTransform(Transform owner, PPtr<Transform> ptr)
    {
        if (ptr.TryGet(out var tr) && tr != null)
        {
            return tr;
        }

        foreach (var sf in SnapshotAssetsFiles(owner.assetsFile?.assetsManager))
        {
            if (sf.TryGetObject(ptr.m_PathID, out var found) && found is Transform foundTr)
            {
                return foundTr;
            }
        }

        return null;
    }

    private static GameObject? ResolveGameObject(Component owner, PPtr<GameObject> ptr)
    {
        if (ptr.TryGet(out var go) && go != null)
        {
            return go;
        }

        foreach (var sf in SnapshotAssetsFiles(owner.assetsFile?.assetsManager))
        {
            if (sf.TryGetObject(ptr.m_PathID, out var found) && found is GameObject foundGo)
            {
                return foundGo;
            }
        }

        return null;
    }

    private static Mesh? ResolveMeshFromMeshFilter(GameObject ownerGo, MeshFilter mf, ExportState state)
    {
        if (mf.m_Mesh != null && !mf.m_Mesh.IsNull && mf.m_Mesh.TryGet(out var directMesh) && directMesh != null)
        {
            return directMesh;
        }

        if (state.Options.MeshResolver != null && ownerGo.m_MeshRenderer != null)
        {
            var resolved = state.Options.MeshResolver(ownerGo.m_MeshRenderer);
            if (resolved != null)
            {
                return resolved;
            }
        }

        if (mf.m_Mesh != null && !mf.m_Mesh.IsNull)
        {
            foreach (var sf in state.GetAssetsFilesSnapshot(mf.assetsFile?.assetsManager))
            {
                if (sf.TryGetObject(mf.m_Mesh.m_PathID, out var found) && found is Mesh foundMesh)
                {
                    return foundMesh;
                }
            }
        }

        return null;
    }

    private static Mesh? ResolveMeshForRenderer(GameObject ownerGo, Renderer renderer, ExportState state)
    {
        if (renderer is SkinnedMeshRenderer smr)
        {
            if (smr.m_Mesh != null && !smr.m_Mesh.IsNull && smr.m_Mesh.TryGet(out var direct) && direct != null)
            {
                return direct;
            }
            return state.Options.MeshResolver?.Invoke(smr);
        }

        if (ownerGo.m_MeshFilter != null)
        {
            return ResolveMeshFromMeshFilter(ownerGo, ownerGo.m_MeshFilter, state);
        }

        return state.Options.MeshResolver?.Invoke(renderer);
    }

    private static List<ExportedMaterialAsset?> ResolveRendererMaterials(
        Renderer renderer,
        Mesh? mesh,
        string ownerName,
        ExportState state)
    {
        var result = new List<ExportedMaterialAsset?>();
        if (!state.Options.ExportMaterials)
        {
            return result;
        }

        var matPtrs = renderer.m_Materials;
        int slotCount = matPtrs?.Length ?? 0;
        for (int i = 0; i < slotCount; i++)
        {
            Material? resolvedMat = null;
            if (state.Options.MaterialResolver != null && mesh != null)
            {
                try
                {
                    resolvedMat = state.Options.MaterialResolver(renderer, mesh, i);
                }
                catch
                {
                }
            }

            var matPtr = matPtrs![i];
            if (resolvedMat == null && matPtr != null && !matPtr.IsNull)
            {
                matPtr.TryGet(out resolvedMat);
            }

            if (resolvedMat != null)
            {
                result.Add(RegisterMaterialAsset(resolvedMat, state));
            }
            else
            {
                result.Add(null);
                if (matPtr != null && !matPtr.IsNull)
                {
                    state.RecordMissingAsset("Material", matPtr.m_PathID, ResolvePPtrFileName(renderer.assetsFile, matPtr.m_FileID), ownerName);
                }
            }
        }

        return result;
    }

    private static Texture2D? ResolveMaterialTexture(
        Material mat,
        string propName,
        PPtr<Texture>? texPtr,
        ExportState state)
    {
        if (texPtr != null && !texPtr.IsNull && texPtr.TryGet(out var tex) && tex is Texture2D directTex2D)
        {
            return directTex2D;
        }

        if (state.Options.TextureResolver != null)
        {
            try
            {
                var resolved = state.Options.TextureResolver(mat, propName, texPtr);
                if (resolved != null)
                {
                    return resolved;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static string ResolveShaderName(Material mat)
    {
        if (mat.m_Shader != null && !mat.m_Shader.IsNull && mat.m_Shader.TryGet(out var shader) && shader != null)
        {
            if (!string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name))
            {
                return shader.m_ParsedForm.m_Name;
            }
            if (!string.IsNullOrWhiteSpace(shader.m_Name))
            {
                return shader.m_Name;
            }
        }

        return string.Empty;
    }

    private static TerrainData? ResolveTerrainData(Terrain terrain)
    {
        if (terrain.m_TerrainData == null || terrain.m_TerrainData.IsNull)
        {
            return null;
        }

        if (terrain.m_TerrainData.TryGet(out var data) && data != null)
        {
            return data;
        }

        foreach (var sf in SnapshotAssetsFiles(terrain.assetsFile?.assetsManager))
        {
            if (sf.TryGetObject(terrain.m_TerrainData.m_PathID, out var found) && found is TerrainData td)
            {
                return td;
            }
        }

        return null;
    }

    private static MonoScript? ResolveMonoScript(MonoBehaviour mb, ExportState? state = null)
    {
        if (mb.m_Script == null || mb.m_Script.IsNull)
        {
            return null;
        }

        if (state?.Options.ObjectResolver != null && mb.assetsFile != null)
        {
            try
            {
                if (state.Options.ObjectResolver(mb.assetsFile, mb.m_Script.m_FileID, mb.m_Script.m_PathID) is MonoScript customScript)
                {
                    return customScript;
                }
            }
            catch
            {
            }
        }

        if (mb.m_Script.TryGet(out var script) && script != null)
        {
            return script;
        }

        var scriptFiles = state != null
            ? state.GetAssetsFilesSnapshot(mb.assetsFile?.assetsManager)
            : SnapshotAssetsFiles(mb.assetsFile?.assetsManager);
        foreach (var sf in scriptFiles)
        {
            if (sf.TryGetObject(mb.m_Script.m_PathID, out var found) && found is MonoScript foundScript)
            {
                return foundScript;
            }
        }

        return null;
    }

    private static string GetMonoBehaviourDiagnosticName(MonoBehaviour mb, string? ownerGameObjectName = null)
    {
        if (!string.IsNullOrWhiteSpace(mb.m_Name))
        {
            return mb.m_Name;
        }

        if (mb.m_Script != null && mb.m_Script.TryGet(out var ms) && !string.IsNullOrWhiteSpace(ms?.m_ClassName))
        {
            return ms.m_ClassName;
        }

        if (!string.IsNullOrWhiteSpace(ownerGameObjectName))
        {
            return $"{ownerGameObjectName}.MonoBehaviour_{mb.m_PathID}";
        }

        return $"MonoBehaviour_{mb.m_PathID}";
    }

    private static bool HasUnparsedMonoBehaviourPayload(MonoBehaviour mb)
    {
        if (mb.serializedType?.m_Type?.m_Nodes is { Count: > 0 })
        {
            return false;
        }

        if (mb.reader != null && mb.reader.byteSize > 0)
        {
            return true;
        }

        if (mb.assetsFile?.ObjectInfoDic != null
            && mb.assetsFile.ObjectInfoDic.TryGetValue(mb.m_PathID, out var info)
            && info != null
            && info.byteSize > 0)
        {
            return true;
        }

        return mb.serializedType != null;
    }

    private static OrderedDictionary? ReadMonoBehaviourFields(
        MonoBehaviour mb,
        ExportState state,
        bool recordDiagnostics = false,
        string? ownerGameObjectName = null)
    {
        bool recordedError = false;
        string diagName = recordDiagnostics ? GetMonoBehaviourDiagnosticName(mb, ownerGameObjectName) : string.Empty;
        string sourceFile = mb.assetsFile?.fileName ?? string.Empty;

        if (state.Options.MonoBehaviourFieldProvider != null)
        {
            try
            {
                var custom = state.Options.MonoBehaviourFieldProvider(mb);
                if (custom != null)
                {
                    return custom;
                }
            }
            catch (Exception ex)
            {
                if (recordDiagnostics)
                {
                    recordedError = true;
                    state.RecordAssetFailure(
                        "MonoBehaviour",
                        diagName,
                        sourceFile,
                        mb.m_PathID,
                        "MonoBehaviourFieldProviderError",
                        "serializedFields",
                        $"Custom MonoBehaviour field provider failed for '{diagName}': {ex.Message}");
                }
            }
        }

        if (mb.serializedType?.m_Type?.m_Nodes is { Count: > 0 })
        {
            try
            {
                return mb.ToType(mb.serializedType.m_Type);
            }
            catch (Exception ex)
            {
                if (recordDiagnostics)
                {
                    recordedError = true;
                    state.RecordAssetFailure(
                        "MonoBehaviour",
                        diagName,
                        sourceFile,
                        mb.m_PathID,
                        "MonoBehaviourTypeTreeParseError",
                        "serializedFields",
                        $"Failed to parse MonoBehaviour TypeTree for '{diagName}': {ex.Message}");
                }
            }
        }

        if (state.Options.AssemblyLoader != null)
        {
            try
            {
                var typeTree = mb.ConvertToTypeTree(state.Options.AssemblyLoader);
                if (typeTree?.m_Nodes is { Count: > 0 })
                {
                    return mb.ToType(typeTree);
                }
            }
            catch (Exception ex)
            {
                if (recordDiagnostics)
                {
                    recordedError = true;
                    state.RecordAssetFailure(
                        "MonoBehaviour",
                        diagName,
                        sourceFile,
                        mb.m_PathID,
                        "MonoBehaviourAssemblyTypeTreeError",
                        "serializedFields",
                        $"Failed to reconstruct MonoBehaviour fields from managed assembly for '{diagName}': {ex.Message}");
                }
            }
        }

        if (recordDiagnostics && !recordedError && HasUnparsedMonoBehaviourPayload(mb))
        {
            state.RecordAssetPartial(
                "MonoBehaviour",
                diagName,
                sourceFile,
                mb.m_PathID,
                "MonoBehaviourStrippedTypeTree",
                "serializedFields",
                $"MonoBehaviour '{diagName}' has a stripped TypeTree and no resolved field schema; serialized custom fields were omitted.");
        }

        return null;
    }

    private static OrderedDictionary? ReadColliderFields(AssetStudio.Object colliderObj, ExportState state, bool recordDiagnostics = false, string? ownerGameObjectName = null)
    {
        if (state.Options.ColliderFieldProvider != null)
        {
            try
            {
                var custom = state.Options.ColliderFieldProvider(colliderObj);
                if (custom != null)
                {
                    return custom;
                }
            }
            catch (Exception ex)
            {
                if (recordDiagnostics)
                {
                    state.RecordAssetPartial(
                        colliderObj.type.ToString(),
                        string.IsNullOrWhiteSpace(ownerGameObjectName) ? $"{colliderObj.type}_{colliderObj.m_PathID}" : ownerGameObjectName,
                        colliderObj.assetsFile?.fileName,
                        colliderObj.m_PathID,
                        "ColliderFieldProviderError",
                        "colliderFields",
                        $"Custom collider field provider failed: {ex.Message}");
                }
            }
        }

        if (colliderObj.serializedType?.m_Type?.m_Nodes is { Count: > 0 })
        {
            try
            {
                return colliderObj.ToType(colliderObj.serializedType.m_Type);
            }
            catch (Exception ex)
            {
                if (recordDiagnostics)
                {
                    state.RecordAssetPartial(
                        colliderObj.type.ToString(),
                        string.IsNullOrWhiteSpace(ownerGameObjectName) ? $"{colliderObj.type}_{colliderObj.m_PathID}" : ownerGameObjectName,
                        colliderObj.assetsFile?.fileName,
                        colliderObj.m_PathID,
                        "ColliderTypeTreeParseError",
                        "colliderFields",
                        $"Failed to parse {colliderObj.type} TypeTree: {ex.Message}");
                }
            }
        }

        return null;
    }

    private static bool TryLookupLocalFileId(
        SerializedFile? ownerFile,
        int fileId,
        long pathId,
        ExportState state,
        out long localFileId)
    {
        localFileId = 0;
        if (pathId == 0 || fileId < 0)
        {
            return false;
        }

        var targetFileName = ResolvePPtrFileName(ownerFile, fileId);
        if (state.LocalFileIdByKey.TryGetValue((targetFileName, pathId), out localFileId))
        {
            return true;
        }

        if (ownerFile != null && fileId == 0 && ownerFile.TryGetObject(pathId, out var obj) && obj != null)
        {
            if (state.LocalFileIdByObject.TryGetValue(obj, out localFileId))
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolvePPtrFileName(SerializedFile? ownerFile, int fileId)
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
            if (!string.IsNullOrWhiteSpace(ext?.fileName))
            {
                return ext.fileName;
            }
            if (!string.IsNullOrWhiteSpace(ext?.pathName))
            {
                return Path.GetFileName(ext.pathName.Replace('\\', '/'));
            }
        }

        return ownerFile.fileName ?? string.Empty;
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

}
