#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;

public sealed record Scene3DMeshStreamStats(
    int StreamedMeshCount,
    int OpenedBundleCount,
    int LazyBlockBundleCount,
    long LazyDecompressedBlockReads,
    long TotalLazyDecompressedBytes);

/// <summary>
/// Memory-less, demand-driven Scene 3D builder and GPU mesh streamer.
/// Never loads or retains bundles in the shared <see cref="AssetsManager"/>:
/// 1) Pass 1 opens only the scene's own serialized file(s) with <c>serializedFilesOnly: true</c> (zero .resS I/O),
///    extracts flat lightweight renderer/collider descriptors, and immediately disposes the scene file.
/// 2) Pass 2 opens only referenced Material and Shader bundles one at a time with <c>serializedFilesOnly: true</c>
///    (following each distinct cross-bundle Material Variant parent once) and disposes each bundle immediately.
/// 3) Pass 3 opens only referenced Mesh bundles one at a time (reading header SubMesh AABBs with zero .resS I/O
///    when available, or lazy 128 KB blocks via <see cref="UnityFsBlockStream"/> for MeshColliders/missing AABBs)
///    and disposes each bundle immediately.
/// 4) Pass 4 streams compact right-handed GPU mesh payloads one bundle at a time using <see cref="UnityFsBlockStream"/>
///    and bounded backpressure so peak RAM stays flat regardless of total scene/game bundle count.
/// </summary>
public static class Scene3DStreamingSceneAssembler
{
    public const int InitialMeshStreamBatchSize = 4;
    public const int RampMeshStreamBatchSize = 8;
    public const int DefaultMeshStreamBatchSize = 24;
    public const long DefaultMeshStreamBatchBytes = 6L * 1024 * 1024; // 6 MiB per GL upload batch
    public const long DefaultMaxPendingMeshUploadBytes = 24L * 1024 * 1024; // 24 MiB staging cap
    public const double MaxMeshStreamBatchDelayMs = 45.0;

    private static readonly object UploadBackpressureLock = new();
    private static long _uploadDrainVersion;

    internal static void NotifyUploadQueueDrained()
    {
        Interlocked.Increment(ref _uploadDrainVersion);
        lock (UploadBackpressureLock)
        {
            Monitor.PulseAll(UploadBackpressureLock);
        }
    }

    internal static void WaitForUploadCapacity(
        Func<bool> shouldWait,
        Func<bool>? shouldCancel,
        CancellationToken cancellationToken,
        int maxWaitMs = Timeout.Infinite)
    {
        if (cancellationToken.IsCancellationRequested || (shouldCancel != null && shouldCancel()))
        {
            return;
        }

        using var cancelRegistration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static () =>
            {
                lock (UploadBackpressureLock)
                {
                    Monitor.PulseAll(UploadBackpressureLock);
                }
            })
            : default;

        bool hasDeadline = maxWaitMs >= 0;
        long deadlineTicks = hasDeadline
            ? Stopwatch.GetTimestamp() + (long)(maxWaitMs * (Stopwatch.Frequency / 1000.0))
            : 0L;
        while (!cancellationToken.IsCancellationRequested
            && (shouldCancel == null || !shouldCancel()))
        {
            long seenVersion = Volatile.Read(ref _uploadDrainVersion);
            if (!shouldWait())
            {
                break;
            }

            int waitMs;
            if (hasDeadline)
            {
                long remainingTicks = deadlineTicks - Stopwatch.GetTimestamp();
                if (remainingTicks <= 0)
                {
                    break;
                }
                int remainingMs = (int)Math.Ceiling(remainingTicks * 1000.0 / Stopwatch.Frequency);
                waitMs = shouldCancel != null ? Math.Min(remainingMs, 50) : remainingMs;
            }
            else
            {
                waitMs = shouldCancel != null ? 50 : 250;
            }

            lock (UploadBackpressureLock)
            {
                if (cancellationToken.IsCancellationRequested
                    || Volatile.Read(ref _uploadDrainVersion) != seenVersion)
                {
                    continue;
                }

                Monitor.Wait(UploadBackpressureLock, Math.Max(1, waitMs));
            }
        }
    }

    internal static int ResolveAdaptiveMeshStreamBatchSize(int streamedSoFar) =>
        streamedSoFar < 16
            ? InitialMeshStreamBatchSize
            : (streamedSoFar < 48 ? RampMeshStreamBatchSize : DefaultMeshStreamBatchSize);

    internal readonly record struct AssetRefKey(string FileName, long PathId, string? OriginalPath = null)
    {
        public bool IsValid => !string.IsNullOrWhiteSpace(FileName) && PathId != 0;
    }

    private sealed class AssetRefKeyComparer : IEqualityComparer<AssetRefKey>
    {
        public static readonly AssetRefKeyComparer Instance = new();
        public bool Equals(AssetRefKey x, AssetRefKey y)
            => x.PathId == y.PathId && string.Equals(x.FileName, y.FileName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.OriginalPath, y.OriginalPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        public int GetHashCode(AssetRefKey obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FileName ?? string.Empty), obj.PathId,
                (OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).GetHashCode(obj.OriginalPath ?? string.Empty));
    }

    private readonly struct PPtrCacheKey : IEquatable<PPtrCacheKey>
    {
        public readonly SerializedFile OwnerFile;
        public readonly int FileId;
        public readonly long PathId;
        public readonly ClassIDType ExpectedType;

        public PPtrCacheKey(SerializedFile ownerFile, int fileId, long pathId, ClassIDType expectedType)
        {
            OwnerFile = ownerFile;
            FileId = fileId;
            PathId = pathId;
            ExpectedType = expectedType;
        }

        public bool Equals(PPtrCacheKey other) =>
            ReferenceEquals(OwnerFile, other.OwnerFile)
            && FileId == other.FileId
            && PathId == other.PathId
            && ExpectedType == other.ExpectedType;

        public override bool Equals(object? obj) => obj is PPtrCacheKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(OwnerFile), FileId, PathId, (int)ExpectedType);
    }

    private sealed class PendingRendererRecord
    {
        public string Name = string.Empty;
        public string HierarchyPath = string.Empty;
        public int Layer;
        public bool EffectiveActive;
        public bool RendererEnabled;
        public Matrix4x4 WorldMatrix;
        public bool IsStaticBatched;
        public int StaticBatchFirstSubMesh;
        public int StaticBatchSubMeshCount;
        public uint[]? SubsetIndices;
        public bool IsSprite;
        public Scene3DMeshGeometryPayload? SpriteGeometry;
        public string SpriteTextureAssetId = string.Empty;
        public System.Numerics.Vector4 SpriteTint = System.Numerics.Vector4.One;
        public AssetRefKey MeshRef;
        public AssetRefKey[] MaterialRefs = Array.Empty<AssetRefKey>();
        public byte CastShadows = Renderer.ShadowCastingModeOn;
        public byte ReceiveShadows = 1;
        public int LightmapIndex = -1;
        public System.Numerics.Vector4 LightmapScaleOffset = new(1f, 1f, 0f, 0f);
        public int DynamicLightmapIndex = -1;
        public System.Numerics.Vector4 DynamicLightmapScaleOffset = new(1f, 1f, 0f, 0f);
        public byte ReflectionProbeUsage = 1;
        public byte LightProbeUsage = 1;
        public bool StaticShadowCaster;
        public bool HasProbeAnchor;
        public System.Numerics.Vector3 ProbeAnchorWorldPos;
        public Scene3DAssetRef LightProbeVolumeOverride = Scene3DAssetRef.Empty;
        public uint RenderingLayerMask = 1;
        public uint SortingLayerID;
        public short SortingLayer;
        public short SortingOrder;
        public int RendererPriority;
        public float SortingFudge { get; set; }
        public bool HasAdditionalVertexStreams;
        public int LodGroupIndex = -1;
        public uint LodMask;
        public long GameObjectPathId;
        public string SourceFileName = string.Empty;
    }

    private sealed class PendingPrimitiveColliderRecord
    {
        public string Name = string.Empty;
        public string HierarchyPath = string.Empty;
        public int Layer;
        public bool EffectiveActive;
        public Matrix4x4 WorldMatrix;
        public ColliderMeshGeometry Geometry = null!;
        public long GameObjectPathId;
        public string SourceFileName = string.Empty;
    }

    internal readonly record struct ExtractedTerrainColliderData(
        bool Enabled,
        bool IsTrigger,
        bool EnableTreeColliders,
        int TerrainDataFileId,
        long TerrainDataPathId);

    private readonly record struct TerrainTileBuildMeta(
        int GroupingId,
        bool AllowAutoConnect,
        float HeightmapPixelError,
        int HeightmapMinimumLodSimplification,
        int HeightmapMaximumLod,
        bool DrawTreesAndFoliage,
        float DetailObjectDensity,
        float DetailObjectDistance,
        float TreeDistance);

    private sealed class PendingTerrainColliderRecord
    {
        public string Name = string.Empty;
        public string HierarchyPath = string.Empty;
        public int Layer;
        public bool EffectiveActive;
        public bool Enabled = true;
        public bool IsTrigger;
        public bool EnableTreeColliders = true;
        public Matrix4x4 WorldMatrix;
        public AssetRefKey TerrainDataRef;
        public long GameObjectPathId;
        public string SourceFileName = string.Empty;
    }

    internal static bool TryExtractTerrainColliderProperties(
        AssetStudio.Object? comp,
        out ExtractedTerrainColliderData data)
    {
        data = default;
        if (comp == null || comp.type != ClassIDType.TerrainCollider)
        {
            return false;
        }

        if (comp.serializedType?.m_Type?.m_Nodes is { Count: > 0 })
        {
            try
            {
                var dict = comp.ToType(comp.serializedType.m_Type);
                if (dict != null)
                {
                    bool enabled = !dict.Contains("m_Enabled") || ReadTerrainColliderBool(dict["m_Enabled"], defaultValue: true);
                    bool isTrigger = dict.Contains("m_IsTrigger") && ReadTerrainColliderBool(dict["m_IsTrigger"], defaultValue: false);
                    bool enableTrees = !dict.Contains("m_EnableTreeColliders") || ReadTerrainColliderBool(dict["m_EnableTreeColliders"], defaultValue: true);
                    int tdFileId = 0;
                    long tdPathId = 0;
                    if (dict.Contains("m_TerrainData") && dict["m_TerrainData"] is System.Collections.IDictionary tdDict)
                    {
                        if (tdDict.Contains("m_FileID") && tdDict["m_FileID"] != null)
                        {
                            tdFileId = Convert.ToInt32(tdDict["m_FileID"], System.Globalization.CultureInfo.InvariantCulture);
                        }
                        if (tdDict.Contains("m_PathID") && tdDict["m_PathID"] != null)
                        {
                            tdPathId = Convert.ToInt64(tdDict["m_PathID"], System.Globalization.CultureInfo.InvariantCulture);
                        }
                    }

                    data = new ExtractedTerrainColliderData(enabled, isTrigger, enableTrees, tdFileId, tdPathId);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"TerrainCollider TypeTree read failed for pathID={comp.m_PathID} in '{comp.assetsFile?.fileName}': {ex.Message}");
            }
        }

        return TryExtractTerrainColliderBinary(comp, out data);
    }

    private static bool ReadTerrainColliderBool(object? value, bool defaultValue) => value switch
    {
        bool b => b,
        byte by => by != 0,
        sbyte sb => sb != 0,
        int i => i != 0,
        uint ui => ui != 0,
        long l => l != 0,
        _ => defaultValue
    };

    private static bool TryExtractTerrainColliderBinary(
        AssetStudio.Object comp,
        out ExtractedTerrainColliderData data)
    {
        data = default;
        byte[]? raw = null;
        try
        {
            if (comp.assetsFile?.reader != null && comp.byteSize > 0)
            {
                raw = comp.GetRawData();
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"TerrainCollider raw binary read failed for pathID={comp.m_PathID} in '{comp.assetsFile?.fileName}': {ex.Message}");
            return false;
        }

        if (raw == null || raw.Length == 0)
        {
            return false;
        }

        var endian = comp.reader != null
            ? comp.reader.Endian
            : (comp.assetsFile?.header?.m_Endianess == 0 ? EndianType.LittleEndian : EndianType.BigEndian);
        var version = comp.assetsFile?.header?.m_Version
            ?? comp.reader?.m_Version
            ?? SerializedFileFormatVersion.LargeFilesSupport;
        int pptrSize = version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
        bool is2022_2OrUp = comp.version is { Length: >= 2 }
            && (comp.version[0] > 2022 || (comp.version[0] == 2022 && comp.version[1] >= 2));

        using var reader = new EndianBinaryReader(new MemoryStream(raw, writable: false), endian);
        long end = raw.Length;
        if (comp.platform == BuildTarget.NoTarget)
        {
            if (reader.Position + 4 > end) return false;
            reader.Position += 4;
        }

        if (reader.Position + pptrSize * 2 > end) return false;
        reader.Position += pptrSize * 2;

        if (is2022_2OrUp)
        {
            if (reader.Position + 12 > end) return false;
            reader.Position += 12;
        }

        long flagsStart = reader.Position;

        bool TryReadLayout(bool hasIsTrigger, bool hasProvidesContacts, bool alignAfterFlags, out ExtractedTerrainColliderData parsed)
        {
            parsed = default;
            reader.Position = flagsStart;
            bool isTrigger = false;
            if (hasIsTrigger)
            {
                if (reader.Position + 1 > end) return false;
                byte trigByte = reader.ReadByte();
                if (trigByte > 1) return false;
                isTrigger = trigByte != 0;
            }
            if (hasProvidesContacts)
            {
                if (reader.Position + 1 > end) return false;
                byte pcByte = reader.ReadByte();
                if (pcByte > 1) return false;
                if (alignAfterFlags) reader.AlignStream();
            }
            if (reader.Position + 1 > end) return false;
            byte enByte = reader.ReadByte();
            if (enByte > 1) return false;
            reader.AlignStream();

            if (reader.Position + pptrSize > end) return false;
            int fileId = reader.ReadInt32();
            long pathId = pptrSize == 12 ? reader.ReadInt64() : reader.ReadInt32();
            if (fileId < 0) return false;

            bool enableTrees = true;
            long remaining = end - reader.Position;
            if (remaining == 4)
            {
                byte treeByte = reader.ReadByte();
                if (treeByte > 1) return false;
                enableTrees = treeByte != 0;
                reader.AlignStream();
            }
            else if (remaining != 0)
            {
                return false;
            }

            parsed = new ExtractedTerrainColliderData(enByte != 0, isTrigger, enableTrees, fileId, pathId);
            return true;
        }

        if (is2022_2OrUp)
        {
            if (TryReadLayout(hasIsTrigger: false, hasProvidesContacts: true, alignAfterFlags: true, out data)
                || TryReadLayout(hasIsTrigger: true, hasProvidesContacts: true, alignAfterFlags: true, out data)
                || TryReadLayout(hasIsTrigger: false, hasProvidesContacts: true, alignAfterFlags: false, out data)
                || TryReadLayout(hasIsTrigger: true, hasProvidesContacts: true, alignAfterFlags: false, out data))
            {
                return true;
            }
        }

        return TryReadLayout(hasIsTrigger: false, hasProvidesContacts: false, alignAfterFlags: false, out data)
            || TryReadLayout(hasIsTrigger: true, hasProvidesContacts: false, alignAfterFlags: false, out data);
    }

    internal static Scene3DTerrainColliderInfo BuildTerrainColliderInfo(
        string name,
        string hierarchyPath,
        string sourceFileName,
        long gameObjectPathId,
        int layer,
        bool isActive,
        bool isEnabled,
        bool isTrigger,
        bool enableTreeColliders,
        Matrix4x4 worldMatrix,
        string terrainDataSourceFileName,
        string? terrainDataOriginalPath,
        long terrainDataPathId,
        TerrainData? terrainData)
    {
        string terrainDataId = AssetHandle.BuildUniqueID(terrainDataSourceFileName, terrainDataOriginalPath, terrainDataPathId);
        System.Numerics.Vector3 worldMin = worldMatrix.Translation;
        System.Numerics.Vector3 worldMax = worldMatrix.Translation;

        if (terrainData is { HasValidHeightmap: true, IsTruncated: false })
        {
            var map = terrainData.m_Heightmap;
            int cellsX = Math.Max(0, map.EffectiveWidth - 1);
            int cellsZ = Math.Max(0, map.EffectiveHeight - 1);
            float unit = TerrainMeshConverter.HeightUnit(map);
            short minH = short.MaxValue;
            short maxH = 0;
            var heights = map.m_Heights;
            if (heights != null && heights.Length > 0)
            {
                for (int i = 0; i < heights.Length; i++)
                {
                    short h = heights[i];
                    if (h < minH) minH = h;
                    if (h > maxH) maxH = h;
                }
            }
            else
            {
                minH = 0;
            }

            float y0 = Math.Max((short)0, minH) * unit;
            float y1 = Math.Max((short)0, maxH) * unit;
            float thickness = float.IsFinite(map.m_Thickness) && map.m_Thickness > 0f ? map.m_Thickness : 0f;
            var localMin = new System.Numerics.Vector3(-cellsX * map.m_Scale.X, Math.Min(y0, y1) - thickness, 0f);
            var localMax = new System.Numerics.Vector3(0f, Math.Max(y0, y1), cellsZ * map.m_Scale.Z);
            Scene3DSceneBuilder.TransformAabb(localMin, localMax, worldMatrix, out worldMin, out worldMax);
        }

        return new Scene3DTerrainColliderInfo(
            Name: string.IsNullOrWhiteSpace(name) ? "TerrainCollider" : name,
            HierarchyPath: hierarchyPath,
            SourceFileName: sourceFileName,
            GameObjectPathId: gameObjectPathId,
            Layer: Math.Clamp(layer, 0, 31),
            IsActive: isActive,
            IsEnabled: isEnabled,
            IsTrigger: isTrigger,
            EnableTreeColliders: enableTreeColliders,
            WorldMatrix: worldMatrix,
            WorldMin: worldMin,
            WorldMax: worldMax,
            TerrainDataSourceFileName: terrainDataSourceFileName,
            TerrainDataOriginalPath: terrainDataOriginalPath,
            TerrainDataPathId: terrainDataPathId,
            TerrainDataId: terrainDataId);
    }

    private sealed class PendingMeshColliderRecord
    {
        public string Name = string.Empty;
        public string HierarchyPath = string.Empty;
        public int Layer;
        public bool EffectiveActive;
        public bool IsTrigger;
        public Matrix4x4 WorldMatrix;
        public AssetRefKey MeshRef;
        public long GameObjectPathId;
        public string SourceFileName = string.Empty;
    }

    private sealed class RawMaterialData
    {
        public string Name = string.Empty;
        public string UniqueId = string.Empty;
        public int CustomRenderQueue;
        public int[] UnityVersion = Array.Empty<int>();
        public string[] ValidKeywords = Array.Empty<string>();
        public string[] InvalidKeywords = Array.Empty<string>();
        public string[] ModifiedSerializedProperties = Array.Empty<string>();
        public uint ModifiedSerializedPropertiesMask;
        public string[] LockedProperties = Array.Empty<string>();
        public BuildTextureStackReference[] BuildTextureStacks = Array.Empty<BuildTextureStackReference>();
        public KeyValuePair<string, Color>[] Colors = Array.Empty<KeyValuePair<string, Color>>();
        public KeyValuePair<string, float>[] Floats = Array.Empty<KeyValuePair<string, float>>();
        public KeyValuePair<string, int>[] Ints = Array.Empty<KeyValuePair<string, int>>();
        public KeyValuePair<string, string>[] StringTags = Array.Empty<KeyValuePair<string, string>>();
        public List<(string SlotName, string TextureAssetId, System.Numerics.Vector4 UvScaleOffset, UnityTexEnv TexEnv)> TexEnvs = new();
        public Dictionary<string, (TextureFormat Format, string Name, MaterialSamplerSettings Sampler)>? TextureMetaByAssetId;
        public Dictionary<string, int>? LayerColorMips;
        public AssetRefKey ShaderRef;
        public AssetRefKey ParentRef;
        public bool HasCutoutKeyword;
        public bool HasCutoutFloat;
        public bool PreserveAlphaHint;
        public uint LightmapFlags;
    }

    private sealed class RawShaderData
    {
        public string Name = string.Empty;
        public string? MainTextureProperty;
        public bool HasCutoutTag;
        public bool HasTransparentTag;
        public bool ForwardPassIsBlend;
        public bool ForwardPassIsAdditive;
        public bool HasCullOff;
        public List<RawPassStateSpec>? DynamicPassStates;
    }

    private readonly record struct RawPassStateSpec(
        SerializedShaderFloatValue? ColMask,
        SerializedShaderFloatValue? SrcBlend,
        SerializedShaderFloatValue? DestBlend,
        SerializedShaderFloatValue? BlendOp,
        SerializedShaderFloatValue? Culling);

    private sealed class MeshMetaRecord
    {
        public string Name = string.Empty;
        public int SubMeshCount;
        public (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)[] SubMeshBounds = Array.Empty<(System.Numerics.Vector3, System.Numerics.Vector3)>();
        public System.Numerics.Vector3 FullMin;
        public System.Numerics.Vector3 FullMax;
        public bool HasValidFullBounds;
    }

    /// <summary>
    /// Builds a complete metadata <see cref="Scene3DPreviewSnapshot"/> (zero retained Unity
    /// <see cref="Mesh"/>/<see cref="Texture2D"/>/<see cref="GameObject"/> objects and zero bundles added
    /// to <paramref name="mainAssetsManager"/>) by streaming scene, material, shader, and mesh headers
    /// one physical bundle at a time.
    /// </summary>
    public static Scene3DPreviewSnapshot? BuildLazySceneMetadataSnapshot(
        AssetsManager mainAssetsManager,
        LazySceneDescriptor? descriptor,
        IReadOnlyList<GameObject>? alreadyLoadedRoots,
        string sceneTitle,
        bool entireScene,
        long targetSubtreeGameObjectPathId,
        Func<string, string?> resolveDiskPathByFileName,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha,
        SQLiteProjectIndexCache? sqliteCache = null,
        string? cacheFolder = null,
        string? cacheSignature = null,
        CancellationToken cancellationToken = default,
        Action<int, int, string>? progressCallback = null)
    {
        ArgumentNullException.ThrowIfNull(mainAssetsManager);
        ArgumentNullException.ThrowIfNull(resolveDiskPathByFileName);
        ArgumentNullException.ThrowIfNull(shouldPreserveMaterialTextureAlpha);

        var source = descriptor?.OriginalPath ?? (alreadyLoadedRoots is { Count: > 0 } ? alreadyLoadedRoots[0].assetsFile?.originalPath : null);
        var arena = mainAssetsManager.ProjectIndex.Arena;
        string? ResolveDiskPathForReferrer(string? referrerPath, string? externalPath, string? name)
        {
            if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(externalPath)) return null;
            string leaf = AssetDiskPathResolver.ExtractLeafFileName(!string.IsNullOrEmpty(name) ? name : externalPath);
            if (string.IsNullOrEmpty(leaf)) return null;

            string? effectiveExternal = !string.IsNullOrEmpty(externalPath)
                ? externalPath
                : (name != null && name.AsSpan().IndexOfAny('/', '\\') >= 0 ? name : null);

            if (arena.TryGetSourcePath(leaf, referrerPath, effectiveExternal, out var indexedPath)
                && !string.IsNullOrEmpty(indexedPath)
                && File.Exists(indexedPath))
            {
                return indexedPath;
            }

            if (UnityPlayerScope.GetDataDirectory(referrerPath) is { } referrerPlayer)
            {
                if (AssetDiskPathResolver.IsBuiltInUnityVirtualResourceName(leaf))
                {
                    var resource = Path.Join(referrerPlayer.Replace('/', Path.DirectorySeparatorChar), "Resources", leaf);
                    return File.Exists(resource) ? resource : null;
                }

                string? referrerDir = !string.IsNullOrWhiteSpace(referrerPath) ? Path.GetDirectoryName(referrerPath) : null;
                if (string.IsNullOrEmpty(referrerDir)) return null;

                if (!string.IsNullOrEmpty(effectiveExternal)
                    && effectiveExternal.AsSpan().IndexOfAny('/', '\\') >= 0
                    && !effectiveExternal.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                    && !effectiveExternal.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
                    && !effectiveExternal.StartsWith("Library\\", StringComparison.OrdinalIgnoreCase)
                    && !effectiveExternal.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
                    && !effectiveExternal.StartsWith("Resources\\", StringComparison.OrdinalIgnoreCase))
                {
                    string normalizedExt = effectiveExternal.Replace('\\', Path.DirectorySeparatorChar);
                    string explicitTarget = Path.IsPathRooted(normalizedExt)
                        ? normalizedExt
                        : Path.GetFullPath(normalizedExt, referrerDir);
                    if (UnityPlayerScope.MatchesReference(referrerPath, effectiveExternal, explicitTarget)
                        && File.Exists(explicitTarget))
                    {
                        return explicitTarget;
                    }
                }

                if (leaf is "." or "..") return null;
                var direct = Path.Join(referrerDir, leaf);
                return UnityPlayerScope.MatchesReference(referrerPath, effectiveExternal, direct) && File.Exists(direct)
                    ? direct
                    : null;
            }

            return null;
        }

        if (UnityPlayerScope.HasPlayer(source))
        {
            resolveDiskPathByFileName = name => ResolveDiskPathForReferrer(source, null, name);
        }

        var pendingRenderers = new List<PendingRendererRecord>(512);
        var terrains = new List<Scene3DTerrainPlacement>();
        var terrainTileMetas = new List<TerrainTileBuildMeta>();
        var sortingLayers = SceneSortingLayerRegistry.Empty;
        var pendingTerrainColliders = new List<PendingTerrainColliderRecord>();
        var pendingPrimitiveColliders = new List<PendingPrimitiveColliderRecord>(64);
        var pendingMeshColliders = new List<PendingMeshColliderRecord>(64);
        var collectedLights = new List<Scene3DLightInfo>(32);
        var collectedProbes = new List<Scene3DReflectionProbeInfo>(8);
        var collectedLppvs = new List<Scene3DLightProbeProxyVolumeInfo>();
        var collectedParticleSystems = new List<Scene3DAssetRef>();
        var collectedTrailAndLines = new List<Scene3DAssetRef>();
        var collectedCanvases = new List<Scene3DAssetRef>();
        var collectedUiDocuments = new List<Scene3DAssetRef>();
        IReadOnlyList<Scene3DLodGroupInfo>? extractedLodGroups = null;
        Scene3DEnvironmentInfo? environment = null;
        var lightmaps = new List<Scene3DLightmapEntry>();
        var stringPool = new Scene3DStringPool(512);
        int skippedLodCount = 0;
        int skippedAuxCount = 0;
        int unassignedMeshRenderers = 0;

        Scene3DAssetRef ResolveSceneAssetRef(SerializedFile? ownerSf, int fileId, long pathId)
        {
            if (ownerSf == null || pathId == 0)
            {
                return Scene3DAssetRef.Empty;
            }

            var key = ResolvePPtrRef(ownerSf, fileId, pathId, mainAssetsManager, ClassIDType.UnknownType);
            if (!key.IsValid)
            {
                return Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(ownerSf, fileId, pathId);
            }

            var normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(key.FileName);
            var effectiveFileName = stringPool.Intern(!string.IsNullOrWhiteSpace(normalizedFileName) ? normalizedFileName : key.FileName);
            if (key.OriginalPath != null)
                return new Scene3DAssetRef(effectiveFileName, key.PathId, stringPool.Intern(AssetHandle.BuildUniqueID(effectiveFileName, key.OriginalPath, key.PathId)));
            string? extPath = fileId > 0 && ownerSf.m_Externals != null && fileId - 1 < ownerSf.m_Externals.Count
                ? ownerSf.m_Externals[fileId - 1]?.pathName
                : null;
            string uniqueId;
            if (mainAssetsManager.TryFindIndexedAssetForReference(ownerSf.originalPath, extPath, effectiveFileName, key.PathId, out _, out _, out var indexedUid, out var indexedOrigin)
                && !string.IsNullOrWhiteSpace(indexedUid))
            {
                if (!string.IsNullOrWhiteSpace(indexedOrigin.SerializedFileName))
                {
                    effectiveFileName = stringPool.Intern(indexedOrigin.SerializedFileName);
                }
                uniqueId = stringPool.Intern(indexedUid);
            }
            else
            {
                uniqueId = stringPool.Intern($"{effectiveFileName}#{key.PathId}");
            }

            return new Scene3DAssetRef(effectiveFileName, key.PathId, uniqueId);
        }

        ResolvedHdrpMaterialMetadata ResolveSceneMaterialMeta(SerializedFile? ownerSf, int fileId, long pathId)
        {
            if (ownerSf == null || pathId == 0)
            {
                return default;
            }

            string? extPath = fileId > 0 && ownerSf.m_Externals != null && fileId - 1 < ownerSf.m_Externals.Count
                ? ownerSf.m_Externals[fileId - 1]?.pathName
                : null;

            var key = ResolvePPtrRef(ownerSf, fileId, pathId, mainAssetsManager, ClassIDType.Material);
            if (!key.IsValid)
            {
                var fallbackRef = Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(ownerSf, fileId, pathId);
                string? fallbackPath = !string.IsNullOrWhiteSpace(fallbackRef.SourceFileName)
                    ? stringPool.InternNullable(
                        ResolveDiskPathForReferrer(ownerSf.originalPath, extPath, fallbackRef.SourceFileName)
                        ?? (UnityPlayerScope.HasPlayer(ownerSf.originalPath) ? null : resolveDiskPathByFileName(fallbackRef.SourceFileName)))
                    : null;
                return new ResolvedHdrpMaterialMetadata(string.Empty, stringPool.Intern(fallbackRef.SourceFileName), fallbackPath, fallbackRef.PathId);
            }

            var normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(key.FileName);
            var effectiveFileName = stringPool.Intern(!string.IsNullOrWhiteSpace(normalizedFileName) ? normalizedFileName : key.FileName);
            string materialName = string.Empty;
            string? originalPath = stringPool.InternNullable(key.OriginalPath);

            if (originalPath != null)
            {
                string id = AssetHandle.BuildUniqueID(effectiveFileName, originalPath, key.PathId);
                if (mainAssetsManager.ProjectIndex?.GetHandle(id) is { Type: ClassIDType.Material } handle
                    && !string.IsNullOrWhiteSpace(handle.Name))
                {
                    materialName = stringPool.Intern(handle.Name.Trim());
                }
            }
            else if (mainAssetsManager.TryFindIndexedAssetForReference(
                ownerSf.originalPath,
                extPath,
                effectiveFileName,
                key.PathId,
                out int arenaIndex,
                out var indexedType,
                out _,
                out var indexedOrigin))
            {
                if (!string.IsNullOrWhiteSpace(indexedOrigin.SerializedFileName))
                {
                    effectiveFileName = stringPool.Intern(indexedOrigin.SerializedFileName);
                }
                if (!string.IsNullOrWhiteSpace(indexedOrigin.OriginalPath))
                {
                    originalPath = stringPool.InternNullable(indexedOrigin.OriginalPath);
                }
                if (indexedType is ClassIDType.Material or ClassIDType.UnknownType)
                {
                    string indexedName = mainAssetsManager.ProjectIndex?.Arena?.GetName(arenaIndex) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(indexedName))
                    {
                        materialName = stringPool.Intern(indexedName.Trim());
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(originalPath) && !string.IsNullOrWhiteSpace(effectiveFileName))
            {
                originalPath = stringPool.InternNullable(
                    ResolveDiskPathForReferrer(ownerSf.originalPath, extPath, effectiveFileName)
                    ?? (UnityPlayerScope.HasPlayer(ownerSf.originalPath) ? null : resolveDiskPathByFileName(effectiveFileName)));
            }

            return new ResolvedHdrpMaterialMetadata(materialName, effectiveFileName, originalPath, key.PathId);
        }

        // =====================================================================
        // PASS 1: Scene Graph Only (1 scene file, serializedFilesOnly: true + lazy blocks -> ZERO .resS read!)
        // =====================================================================
        progressCallback?.Invoke(8, 100, $"Reading scene graph '{sceneTitle}'...");

        Scene3DEphemeralBundleScope? sceneScope = null;
        try
        {
            if (alreadyLoadedRoots != null && alreadyLoadedRoots.Count > 0)
            {
                var loadedSceneFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < alreadyLoadedRoots.Count; i++)
                {
                    if (alreadyLoadedRoots[i]?.assetsFile != null)
                    {
                        loadedSceneFiles.Add(alreadyLoadedRoots[i].assetsFile);
                    }
                }

                ExtractSceneGraphFromRoots(
                    alreadyLoadedRoots,
                    mainAssetsManager,
                    pendingRenderers,
                    terrains,
                    terrainTileMetas,
                    pendingTerrainColliders,
                    pendingPrimitiveColliders,
                    pendingMeshColliders,
                    collectedLights,
                    collectedProbes,
                    collectedLppvs,
                    collectedParticleSystems,
                    collectedTrailAndLines,
                    collectedCanvases,
                    collectedUiDocuments,
                    out extractedLodGroups,
                    ResolveSceneAssetRef,
                    loadedSceneFiles,
                    resolveDiskPathByFileName,
                    stringPool,
                    ref skippedLodCount,
                    ref skippedAuxCount,
                    ref unassignedMeshRenderers,
                    cancellationToken,
                    preopenedSceneScope: null);

                Scene3DSceneBuilder.ExtractSceneEnvironmentAndLightmaps(
                    loadedSceneFiles,
                    ResolveSceneAssetRef,
                    collectedLights,
                    out environment,
                    out lightmaps,
                    resolveDiskPathByFileName,
                    mainAssetsManager.TypeTreeStore,
                    cancellationToken,
                    collectedProbes,
                    ResolveSceneMaterialMeta,
                    lightProbeProxyVolumes: collectedLppvs);
                sortingLayers = SceneSortingLayerRegistry.LoadFromSerializedFiles(CollectSortingLayerCandidateFiles(loadedSceneFiles, mainAssetsManager));
            }
            else if (descriptor != null)
            {
                var sceneDiskPath = ResolveExistingDiskPath(descriptor.OriginalPath)
                    ?? resolveDiskPathByFileName(descriptor.SerializedFileName);
                if (string.IsNullOrWhiteSpace(sceneDiskPath) || !File.Exists(sceneDiskPath))
                {
                    return null;
                }

                sceneScope = Scene3DEphemeralBundleReader.Open(
                    sceneDiskPath,
                    projectRoot: mainAssetsManager.ProjectRoot,
                    specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                    externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                    serializedFilesOnly: true,
                    lazyBlockDecompression: true,
                    lazyFallbackWhenPartialSkipped: true);
                if (sceneScope == null || sceneScope.SerializedFiles.Count == 0)
                {
                    return null;
                }

                var sceneGraphTypes = CreateWaveASceneGraphTypes();

                var preferredSf = sceneScope.FindSerializedFile(descriptor.SerializedFileName);
                var targetFiles = SelectTargetSceneFiles(sceneScope.SerializedFiles, preferredSf);

                var roots = new List<GameObject>(128);
                var materializedFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
                for (int f = 0; f < targetFiles.Count; f++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sf = targetFiles[f];
                    sceneScope.MaterializeTypes(sf, sceneGraphTypes, cancellationToken);
                    materializedFiles.Add(sf);

                    if (!entireScene && targetSubtreeGameObjectPathId != 0)
                    {
                        if (sf.TryGetObject(targetSubtreeGameObjectPathId, out var targetObj) && targetObj is GameObject targetGo)
                        {
                            SceneGlbExportService.EnsureGameObjectComponentsLinked(targetGo);
                            roots.Add(targetGo);
                            break;
                        }
                    }
                    else
                    {
                        var sfRoots = SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true);
                        roots.AddRange(sfRoots);
                    }
                }

                if (roots.Count > 0)
                {
                    ExtractSceneGraphFromRoots(
                        roots,
                        mainAssetsManager,
                        pendingRenderers,
                        terrains,
                        terrainTileMetas,
                        pendingTerrainColliders,
                        pendingPrimitiveColliders,
                        pendingMeshColliders,
                        collectedLights,
                        collectedProbes,
                        collectedLppvs,
                        collectedParticleSystems,
                        collectedTrailAndLines,
                        collectedCanvases,
                        collectedUiDocuments,
                        out extractedLodGroups,
                        ResolveSceneAssetRef,
                        materializedFiles,
                        resolveDiskPathByFileName,
                        stringPool,
                        ref skippedLodCount,
                        ref skippedAuxCount,
                        ref unassignedMeshRenderers,
                        cancellationToken,
                        preopenedSceneScope: sceneScope);
                }

                // Extract singleton RenderSettings + LightmapSettings + Cameras/Volumes/Decals reusing Pass 1's already-open sceneScope!
                Scene3DSceneBuilder.ExtractSceneEnvironmentAndLightmaps(
                    materializedFiles,
                    ResolveSceneAssetRef,
                    collectedLights,
                    out environment,
                    out lightmaps,
                    resolveDiskPathByFileName,
                    mainAssetsManager.TypeTreeStore,
                    cancellationToken,
                    collectedProbes,
                    ResolveSceneMaterialMeta,
                    alreadyOpenScope: sceneScope,
                    lightProbeProxyVolumes: collectedLppvs);
                sortingLayers = SceneSortingLayerRegistry.LoadFromSerializedFiles(CollectSortingLayerCandidateFiles(materializedFiles, mainAssetsManager));

                // Release all materialized Pass-1 GameObjects, Transforms, Renderers, Lights & LODGroups BEFORE Pass 2+3
                // while keeping sceneScope's FileReaders & ObjectInfoDic alive for zero-reopen in-scene Material/Shader/Mesh reads!
                for (int i = 0; i < sceneScope.SerializedFiles.Count; i++)
                {
                    sceneScope.SerializedFiles[i].ClearMaterializedObjects();
                }
            }

            if (terrains.Count == 0 && pendingTerrainColliders.Count == 0 && pendingRenderers.Count == 0 && pendingPrimitiveColliders.Count == 0 && pendingMeshColliders.Count == 0)
            {
                var emptySortingLayers = sortingLayers.Count > 0
                    ? sortingLayers.Entries.Select(e => new Scene3DSortingLayerEntry(e.UniqueId, e.Name, e.Order, e.Locked)).ToArray()
                    : Array.Empty<Scene3DSortingLayerEntry>();
                return new Scene3DPreviewSnapshot
                {
                    SceneTitle = sceneTitle,
                    SortingLayers = emptySortingLayers,
                    SkippedLodRendererCount = skippedLodCount,
                    SkippedAuxiliaryRendererCount = skippedAuxCount,
                    UnassignedMeshRendererCount = unassignedMeshRenderers,
                    SceneLights = Scene3DSceneBuilder.FinalizeSceneLights(collectedLights, environment),
                    Environment = environment,
                    Lightmaps = lightmaps,
                    ReflectionProbes = collectedProbes,
                    LodGroups = extractedLodGroups is { Count: > 0 } ? extractedLodGroups : null,
                    ParticleSystems = collectedParticleSystems.Count > 0 ? collectedParticleSystems : Array.Empty<Scene3DAssetRef>(),
                    TrailAndLineRenderers = collectedTrailAndLines.Count > 0 ? collectedTrailAndLines : Array.Empty<Scene3DAssetRef>(),
                    Canvases = collectedCanvases.Count > 0 ? collectedCanvases : Array.Empty<Scene3DAssetRef>(),
                    UiDocuments = collectedUiDocuments.Count > 0 ? collectedUiDocuments : Array.Empty<Scene3DAssetRef>()
                };
            }

            // =====================================================================
            // UNIFIED PARALLEL LAZY PASS 2 + PASS 3:
            // Referenced Materials, Shaders & Mesh Metadata (1 lazy open per physical bundle;
            // reuses Pass 1's sceneScope directly for in-scene assets and header-only Mesh AABBs!)
            // =====================================================================
            var referencedMatKeys = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
            foreach (var tile in terrains)
                if (tile.Material.IsValid) referencedMatKeys.Add(tile.Material);
            for (int i = 0; i < pendingRenderers.Count; i++)
            {
                var mats = pendingRenderers[i].MaterialRefs;
                for (int m = 0; m < mats.Length; m++)
                {
                    if (mats[m].IsValid)
                    {
                        referencedMatKeys.Add(mats[m]);
                    }
                }
            }

            var referencedMeshKeys = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
            var meshColliderKeys = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
            for (int i = 0; i < pendingRenderers.Count; i++)
            {
                if (pendingRenderers[i].MeshRef.IsValid)
                {
                    referencedMeshKeys.Add(pendingRenderers[i].MeshRef);
                }
            }
            for (int i = 0; i < pendingMeshColliders.Count; i++)
            {
                if (pendingMeshColliders[i].MeshRef.IsValid)
                {
                    referencedMeshKeys.Add(pendingMeshColliders[i].MeshRef);
                    meshColliderKeys.Add(pendingMeshColliders[i].MeshRef);
                }
            }

            progressCallback?.Invoke(25, 100, $"Reading {referencedMatKeys.Count:N0} material(s) & {referencedMeshKeys.Count:N0} unique mesh(es) in parallel...");
            ResolveMaterialsShadersAndMeshMetadataEphemerally(
                mainAssetsManager,
                referencedMatKeys,
                referencedMeshKeys,
                meshColliderKeys,
                sceneScope,
                resolveDiskPathByFileName,
                shouldPreserveMaterialTextureAlpha,
                sqliteCache,
                cacheFolder,
                cacheSignature,
                out var resolvedSurfaces,
                out var meshMetaByKey,
                out var meshColliderGeomByKey,
                cancellationToken,
                progressCallback,
                source);

            // Dispose Pass-1 sceneScope before Pass 4 snapshot assembly so its stream buffers are freed promptly.
            sceneScope?.Dispose();
            sceneScope = null;

            // =====================================================================
            // PASS 4: Assemble zero-retention Scene3DPreviewSnapshot
            // =====================================================================
            progressCallback?.Invoke(88, 100, $"Assembling {pendingRenderers.Count:N0} scene instance(s)...");
            return AssembleSnapshotFromResolvedRecords(
                mainAssetsManager,
                sceneTitle,
                pendingRenderers,
                terrains,
                terrainTileMetas,
                pendingTerrainColliders,
                resolveDiskPathByFileName,
                pendingPrimitiveColliders,
                pendingMeshColliders,
                collectedLights,
                collectedProbes,
                collectedParticleSystems,
                collectedTrailAndLines,
                collectedCanvases,
                collectedUiDocuments,
                extractedLodGroups,
                environment,
                lightmaps,
                sortingLayers,
                resolvedSurfaces,
                meshMetaByKey,
                meshColliderGeomByKey,
                stringPool,
                skippedLodCount,
                skippedAuxCount,
                unassignedMeshRenderers,
                cancellationToken,
                source);
        }
        finally
        {
            sceneScope?.Dispose();
        }
    }

    internal static HashSet<ClassIDType> CreateWaveASceneGraphTypes()
    {
        var sceneGraphTypes = SceneHierarchyBuilderService.GetFastSceneHierarchyObjectTypes();
        sceneGraphTypes.Add(ClassIDType.LODGroup);
        sceneGraphTypes.Add(ClassIDType.Light);
        sceneGraphTypes.Add(ClassIDType.RenderSettings);
        sceneGraphTypes.Add(ClassIDType.LightmapSettings);
        sceneGraphTypes.Add(ClassIDType.QualitySettings);
        sceneGraphTypes.Add(ClassIDType.LightProbeProxyVolume);
        sceneGraphTypes.Add(ClassIDType.ReflectionProbe);
        sceneGraphTypes.Add(ClassIDType.Sprite);
        sceneGraphTypes.Add(ClassIDType.BoxCollider);
        sceneGraphTypes.Add(ClassIDType.SphereCollider);
        sceneGraphTypes.Add(ClassIDType.CapsuleCollider);
        sceneGraphTypes.Add(ClassIDType.MeshCollider);
        sceneGraphTypes.Add(ClassIDType.TerrainCollider);
        return sceneGraphTypes;
    }

    /// <summary>
    /// Streams compact right-handed GPU-ready mesh geometry for a <see cref="Scene3DPreviewSnapshot"/>
    /// one physical bundle at a time using <see cref="UnityFsBlockStream"/> lazy block decompression,
    /// discarding each <see cref="Mesh"/> and bundle immediately after packing and bounding queued CPU bytes.
    /// </summary>
    public static Scene3DMeshStreamStats StreamUniqueMeshesToGpu(
        AssetsManager mainAssetsManager,
        Scene3DPreviewSnapshot snapshot,
        Func<string, string?> resolveDiskPathByFileName,
        Action<IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>> onMeshBatch,
        Func<long>? getPendingUploadBytes = null,
        Action<int, int>? onProgress = null,
        long maxPendingUploadBytes = DefaultMaxPendingMeshUploadBytes,
        CancellationToken cancellationToken = default,
        Func<int, bool>? meshIndexFilter = null,
        Func<Scene3DUniqueMesh, GpuResidencySignals>? residencySignalSelector = null,
        Func<bool>? shouldCancel = null,
        Action<int>? onMeshAttempted = null,
        Func<bool>? shouldReprioritize = null)
    {
        ArgumentNullException.ThrowIfNull(mainAssetsManager);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(resolveDiskPathByFileName);
        ArgumentNullException.ThrowIfNull(onMeshBatch);

        var uniqueMeshes = snapshot.UniqueMeshes;
        var byDiskPath = new Dictionary<string, List<Scene3DUniqueMesh>>(StringComparer.OrdinalIgnoreCase);
        var inMemoryFallback = new List<Scene3DUniqueMesh>();
        int totalToStream = 0;

        for (int i = 0; i < uniqueMeshes.Count; i++)
        {
            var um = uniqueMeshes[i];
            if (um == null || um.ColliderGeometry != null || um.PreparedGeometry != null || um.MeshPathId == 0)
            {
                continue;
            }

            if (meshIndexFilter != null && !meshIndexFilter(um.MeshIndex))
            {
                continue;
            }

            totalToStream++;
            var diskPath = um.MeshOriginalPath ?? (!string.IsNullOrWhiteSpace(um.MeshSourceFileName)
                ? resolveDiskPathByFileName(um.MeshSourceFileName)
                : null);
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                if (!byDiskPath.TryGetValue(diskPath, out var list))
                {
                    list = new List<Scene3DUniqueMesh>(8);
                    byDiskPath[diskPath] = list;
                }
                list.Add(um);
            }
            else
            {
                inMemoryFallback.Add(um);
            }
        }

        if (totalToStream == 0)
        {
            return new Scene3DMeshStreamStats(0, 0, 0, 0, 0);
        }

        var pendingBatch = new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(DefaultMeshStreamBatchSize);
        long pendingBatchBytes = 0;
        long lastFlushTimestamp = Stopwatch.GetTimestamp();
        int streamedCount = 0;
        int openedBundleCount = 0;
        int lazyBlockBundleCount = 0;
        long lazyBlockReads = 0;
        long lazyDecompressedBytes = 0;

        bool ShouldStopLoop() =>
            cancellationToken.IsCancellationRequested
            || (shouldCancel != null && shouldCancel())
            || (shouldReprioritize != null && shouldReprioritize());

        void WaitForBackpressure()
        {
            if (getPendingUploadBytes == null || maxPendingUploadBytes <= 0)
            {
                return;
            }

            WaitForUploadCapacity(
                shouldWait: () => getPendingUploadBytes() >= maxPendingUploadBytes,
                shouldCancel: ShouldStopLoop,
                cancellationToken: cancellationToken,
                maxWaitMs: Timeout.Infinite);
        }

        void FlushBatch(bool force, bool allowDuringReprioritize = false)
        {
            if (pendingBatch.Count == 0)
            {
                return;
            }

            int targetBatchSize = ResolveAdaptiveMeshStreamBatchSize(streamedCount - pendingBatch.Count);
            double elapsedSinceLastFlushMs = (Stopwatch.GetTimestamp() - lastFlushTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (!force
                && pendingBatch.Count < targetBatchSize
                && pendingBatchBytes < DefaultMeshStreamBatchBytes
                && elapsedSinceLastFlushMs < MaxMeshStreamBatchDelayMs)
            {
                return;
            }

            if (!allowDuringReprioritize)
            {
                WaitForBackpressure();
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (shouldCancel != null && shouldCancel())
            {
                return;
            }
            if (!allowDuringReprioritize && shouldReprioritize != null && shouldReprioritize())
            {
                return;
            }

            var batchCopy = pendingBatch.ToArray();
            pendingBatch.Clear();
            pendingBatchBytes = 0;
            lastFlushTimestamp = Stopwatch.GetTimestamp();
            onMeshBatch(batchCopy);
            onProgress?.Invoke(streamedCount, totalToStream);
        }

        var orderedBundles = BuildMeshBundleOrder(byDiskPath, residencySignalSelector);
        for (int bIdx = 0; bIdx < orderedBundles.Count; bIdx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ShouldStopLoop())
            {
                break;
            }
            var bundleGroup = orderedBundles[bIdx];
            var diskPath = bundleGroup.DiskPath;
            var entries = bundleGroup.Entries;

            using (var fileReadLock = ResourceAccessCoordinator.Shared.AcquireRead(
                ResourceAccessCoordinator.FileKey(diskPath),
                cancellationToken))
            using (var scope = Scene3DEphemeralBundleReader.Open(
                diskPath,
                projectRoot: mainAssetsManager.ProjectRoot,
                specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                serializedFilesOnly: false,
                lazyBlockDecompression: true))
            {
                if (scope == null)
                {
                    if (onMeshAttempted != null)
                    {
                        for (int i = 0; i < entries.Count; i++) onMeshAttempted(entries[i].MeshIndex);
                    }
                    continue;
                }

                openedBundleCount++;
                if (scope.UsedLazyBlockDecompression)
                {
                    lazyBlockBundleCount++;
                }

                // Group slices by (SourceFileName, PathId) so static-batched multi-submesh Meshes are processed ONCE,
                // and sort by (FileOrder, ByteStart) ascending so UnityFsBlockStream reads strictly forward (zero LRU thrashing).
                var byMeshKey = new Dictionary<AssetRefKey, List<Scene3DUniqueMesh>>(AssetRefKeyComparer.Instance);
                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    var key = new AssetRefKey(entry.MeshSourceFileName, entry.MeshPathId);
                    if (!byMeshKey.TryGetValue(key, out var sliceList))
                    {
                        sliceList = new List<Scene3DUniqueMesh>(2);
                        byMeshKey[key] = sliceList;
                    }
                    sliceList.Add(entry);
                }

                var orderedMeshEntries = new List<(AssetRefKey Key, List<Scene3DUniqueMesh> Slices, int FileOrder, long ByteStart)>(byMeshKey.Count);
                foreach (var meshKvp in byMeshKey)
                {
                    scope.TryGetObjectSortKey(meshKvp.Key.FileName, meshKvp.Key.PathId, out int fileOrder, out long byteStart);
                    orderedMeshEntries.Add((meshKvp.Key, meshKvp.Value, fileOrder, byteStart));
                }
                if (orderedMeshEntries.Count > 1)
                {
                    orderedMeshEntries.Sort(static (a, b) =>
                    {
                        int cmp = a.FileOrder.CompareTo(b.FileOrder);
                        return cmp != 0 ? cmp : a.ByteStart.CompareTo(b.ByteStart);
                    });
                }

                using var sharedDirectReadCtx = new MeshDirectSceneReadContext();
                for (int mIdx = 0; mIdx < orderedMeshEntries.Count; mIdx++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (ShouldStopLoop())
                    {
                        break;
                    }
                    var (meshKey, slices, _, _) = orderedMeshEntries[mIdx];
                    if (slices[0].TerrainPatch.HasValue)
                    {
                        var data = scope.MaterializeObject<TerrainData>(meshKey.FileName, meshKey.PathId)
                            ?? throw new InvalidDataException($"Cannot read TerrainData '{meshKey.FileName}#{meshKey.PathId}'.");
                        foreach (var entry in slices)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (ShouldStopLoop()) break;
                            Queue(entry, entry.PreparedGeometry is { IsValid: true } prepared
                                ? prepared
                                : Scene3DTerrainGeometry.Build(data, entry.TerrainPatch!.Value));
                        }
                        continue;
                    }
                    // cacheInSerializedFile: false -> Mesh becomes GC-eligible immediately after packing its slices!
                    var mesh = scope.MaterializeObject<Mesh>(meshKey.FileName, meshKey.PathId, cacheInSerializedFile: false);
                    if (mesh == null)
                    {
                        if (onMeshAttempted != null)
                        {
                            for (int s = 0; s < slices.Count; s++) onMeshAttempted(slices[s].MeshIndex);
                        }
                        continue;
                    }

                    // Reuse cloned FileReaders across ALL meshes in this bundle via sharedDirectReadCtx,
                    // and cache raw vertex/index buffers across slices when slices.Count > 1.
                    bool multiSlice = slices.Count > 1;
                    for (int s = 0; s < slices.Count; s++)
                    {
                        var um = slices[s];
                        var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, um.FirstSubMesh, um.SubMeshCount, sharedDirectReadCtx, cacheBuffersForMultiSlice: multiSlice);
                        if (payload.IsValid)
                        {
                            Queue(um, payload);
                        }
                        else
                        {
                            onMeshAttempted?.Invoke(um.MeshIndex);
                        }
                    }
                    if (multiSlice)
                    {
                        sharedDirectReadCtx.ResetMeshBuffers();
                    }
                }

                lazyBlockReads += scope.LazyDecompressedBlockReadCount;
                lazyDecompressedBytes += scope.TotalLazyDecompressedBytes;
            }

            FlushBatch(force: false);
        }

        // In-memory fallback (for already-loaded non-disk serialized files, e.g., unit tests or memory streams)
        if (inMemoryFallback.Count > 1)
        {
            inMemoryFallback.Sort((a, b) =>
            {
                int fileCmp = StringComparer.OrdinalIgnoreCase.Compare(a.MeshSourceFileName, b.MeshSourceFileName);
                if (fileCmp != 0) return fileCmp;
                long offA = long.MaxValue;
                long offB = long.MaxValue;
                if (!string.IsNullOrWhiteSpace(a.MeshSourceFileName)
                    && mainAssetsManager.TryFindSerializedFile(a.MeshSourceFileName, a.MeshOriginalPath, out var sfA)
                    && sfA != null)
                {
                    sfA.TryGetObjectMetadata(a.MeshPathId, out offA, out _, out _, out _);
                }
                if (!string.IsNullOrWhiteSpace(b.MeshSourceFileName)
                    && mainAssetsManager.TryFindSerializedFile(b.MeshSourceFileName, b.MeshOriginalPath, out var sfB)
                    && sfB != null)
                {
                    sfB.TryGetObjectMetadata(b.MeshPathId, out offB, out _, out _, out _);
                }
                return offA.CompareTo(offB);
            });
        }

        for (int i = 0; i < inMemoryFallback.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ShouldStopLoop())
            {
                break;
            }
            var um = inMemoryFallback[i];
            if (um.TerrainPatch is { } patch)
            {
                if (um.PreparedGeometry is { IsValid: true } prepared)
                {
                    Queue(um, prepared);
                    continue;
                }
                var data = um.SourceTerrain;
                if (data == null && mainAssetsManager.TryFindSerializedFile(um.MeshSourceFileName, um.MeshOriginalPath, out var file)
                    && file.TryGetObject(um.MeshPathId, out var asset)) data = asset as TerrainData;
                if (data == null) throw new InvalidDataException($"Cannot read TerrainData '{um.MeshSourceFileName}#{um.MeshPathId}'.");
                Queue(um, Scene3DTerrainGeometry.Build(data, patch));
                continue;
            }
            Mesh? mesh = um.SourceMesh;
            if (mesh == null
                && !string.IsNullOrWhiteSpace(um.MeshSourceFileName)
                && mainAssetsManager.TryFindSerializedFile(um.MeshSourceFileName, um.MeshOriginalPath, out var sf)
                && sf != null)
            {
                if (sf.TryGetObject(um.MeshPathId, out var existingObj) && existingObj is Mesh existingMesh)
                {
                    mesh = existingMesh;
                }
                else if (sf.reader != null && sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(um.MeshPathId, out var info))
                {
                    using var localReader = sf.reader.Clone();
                    var objReader = new ObjectReader(localReader, sf, info);
                    mesh = AssetsManager.CreateObjectFromReader(objReader) as Mesh;
                }
            }

            if (mesh == null)
            {
                onMeshAttempted?.Invoke(um.MeshIndex);
                continue;
            }

            var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, um.FirstSubMesh, um.SubMeshCount);
            if (payload.IsValid)
            {
                Queue(um, payload);
            }
            else
            {
                onMeshAttempted?.Invoke(um.MeshIndex);
            }
        }

        FlushBatch(
            force: true,
            allowDuringReprioritize: shouldReprioritize != null && shouldReprioritize() && (shouldCancel == null || !shouldCancel()));
        return new Scene3DMeshStreamStats(
            streamedCount,
            openedBundleCount,
            lazyBlockBundleCount,
            lazyBlockReads,
            lazyDecompressedBytes);

        void Queue(Scene3DUniqueMesh mesh, Scene3DMeshGeometryPayload payload)
        {
            if (!payload.IsValid) return;
            pendingBatch.Add((mesh.MeshIndex, payload));
            pendingBatchBytes += payload.EstimatedCpuBytes;
            streamedCount++;
            FlushBatch(force: false);
        }
    }

    private static List<(string DiskPath, List<Scene3DUniqueMesh> Entries)> BuildMeshBundleOrder(
        Dictionary<string, List<Scene3DUniqueMesh>> byDiskPath,
        Func<Scene3DUniqueMesh, GpuResidencySignals>? residencySignalSelector)
    {
        var result = new List<(string DiskPath, List<Scene3DUniqueMesh> Entries)>(byDiskPath.Count);
        if (byDiskPath.Count == 0)
        {
            return result;
        }

        if (byDiskPath.Count == 1 || residencySignalSelector == null)
        {
            foreach (var kv in byDiskPath)
            {
                result.Add((kv.Key, kv.Value));
            }
            return result;
        }

        var scored = new (string DiskPath, List<Scene3DUniqueMesh> Entries, GpuResidencySignals Signals)[byDiskPath.Count];
        int cursor = 0;
        foreach (var kv in byDiskPath)
        {
            var entries = kv.Value;
            GpuResidencySignals best = default;
            bool hasBest = false;
            for (int i = 0; i < entries.Count; i++)
            {
                var candidate = residencySignalSelector(entries[i]);
                if (!hasBest || GpuResidencyManager.ComparePriority(in candidate, in best) > 0)
                {
                    best = candidate;
                    hasBest = true;
                }
            }
            scored[cursor++] = (kv.Key, entries, best);
        }

        Array.Sort(scored, static (left, right) =>
            GpuResidencyManager.ComparePriority(in right.Signals, in left.Signals));

        for (int i = 0; i < scored.Length; i++)
        {
            result.Add((scored[i].DiskPath, scored[i].Entries));
        }

        return result;
    }

    private static void ExtractSceneGraphFromRoots(
        IReadOnlyList<GameObject> roots,
        AssetsManager mainAssetsManager,
        List<PendingRendererRecord> pendingRenderers,
        List<Scene3DTerrainPlacement> terrains,
        List<TerrainTileBuildMeta> terrainTileMetas,
        List<PendingTerrainColliderRecord> pendingTerrainColliders,
        List<PendingPrimitiveColliderRecord> pendingPrimitiveColliders,
        List<PendingMeshColliderRecord> pendingMeshColliders,
        List<Scene3DLightInfo> collectedLights,
        List<Scene3DReflectionProbeInfo> collectedProbes,
        List<Scene3DLightProbeProxyVolumeInfo> collectedLppvs,
        List<Scene3DAssetRef> collectedParticleSystems,
        List<Scene3DAssetRef> collectedTrailAndLines,
        List<Scene3DAssetRef> collectedCanvases,
        List<Scene3DAssetRef> collectedUiDocuments,
        out IReadOnlyList<Scene3DLodGroupInfo> extractedLodGroups,
        Func<SerializedFile?, int, long, Scene3DAssetRef> resolveAssetRef,
        HashSet<SerializedFile> discoveredSceneFiles,
        Func<string, string?> resolveDiskPathByFileName,
        Scene3DStringPool stringPool,
        ref int skippedLodCount,
        ref int skippedAuxCount,
        ref int unassignedMeshRenderers,
        CancellationToken cancellationToken,
        Scene3DEphemeralBundleScope? preopenedSceneScope = null)
    {
        var collected = new List<GameObject>(Math.Max(roots.Count * 8, 64));
        var visited = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<GameObject>(Math.Max(roots.Count, 64));
        bool hasAnyLodGroup = false;
        var seenFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);

        for (int i = roots.Count - 1; i >= 0; i--)
        {
            var r = roots[i];
            if (r != null && visited.Add(r))
            {
                stack.Push(r);
            }
        }

        while (stack.Count > 0)
        {
            if ((collected.Count & 511) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var go = stack.Pop();
            SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
            collected.Add(go);

            if (go.assetsFile != null)
            {
                discoveredSceneFiles.Add(go.assetsFile);
                if (!hasAnyLodGroup && seenFiles.Add(go.assetsFile))
                {
                    var sf = go.assetsFile;
                    if (sf.Objects != null)
                    {
                        for (int oi = 0; oi < sf.Objects.Count; oi++)
                        {
                            if (sf.Objects[oi] is LODGroup)
                            {
                                hasAnyLodGroup = true;
                                break;
                            }
                        }
                    }
                }
            }

            var transform = Scene3DSceneBuilder.ResolveTransform(go);
            if (transform?.m_Children == null) continue;
            for (int c = transform.m_Children.Length - 1; c >= 0; c--)
            {
                if (transform.m_Children[c].TryGet(out var childTr)
                    && childTr?.m_GameObject != null
                    && childTr.m_GameObject.TryGet(out var childGo)
                    && childGo != null
                    && visited.Add(childGo))
                {
                    stack.Push(childGo);
                }
            }
        }

        var spriteRefs = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
        for (int i = 0; i < collected.Count; i++)
        {
            var spriteRenderer = collected[i]?.m_SpriteRenderer;
            if (spriteRenderer?.m_Sprite == null || spriteRenderer.m_Sprite.IsNull)
            {
                continue;
            }

            if (!spriteRenderer.m_Sprite.TryGet(out var loadedSprite)
                || loadedSprite == null)
            {
                var spriteRef = ResolvePPtrRef(
                    spriteRenderer.assetsFile,
                    spriteRenderer.m_Sprite.m_FileID,
                    spriteRenderer.m_Sprite.m_PathID,
                    mainAssetsManager,
                    ClassIDType.Sprite);
                if (spriteRef.IsValid)
                {
                    spriteRefs.Add(spriteRef);
                }
            }
        }

        var spritesByRef = ResolveSpritesEphemerally(
            mainAssetsManager,
            spriteRefs,
            resolveDiskPathByFileName,
            cancellationToken,
            preopenedSceneScope);

        var transformSolver = new Scene3DFlatTransformSolver(Math.Max(64, collected.Count / 2));
        var pptrCache = new Dictionary<PPtrCacheKey, AssetRefKey>(256);
        var singleMaterialArrayCache = new Dictionary<AssetRefKey, AssetRefKey[]>(64, AssetRefKeyComparer.Instance);

        var lodExtraction = hasAnyLodGroup
            ? Scene3DSceneBuilder.ExtractSceneLodGroups(
                collected,
                worldMatrixCache: null,
                visitingScratch: null,
                traverseChildren: false,
                cancellationToken: cancellationToken,
                transformSolver: transformSolver)
            : Scene3DLodGroupExtractionResult.Empty;
        extractedLodGroups = lodExtraction.LodGroups;
        _ = skippedLodCount;

        AssetRefKey ResolvePPtrCached(SerializedFile? ownerSf, int fileId, long pathId, ClassIDType expectedType)
        {
            if (ownerSf == null || pathId == 0)
            {
                return default;
            }

            var cacheKey = new PPtrCacheKey(ownerSf, fileId, pathId, expectedType);
            if (pptrCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            var resolved = ResolvePPtrRef(ownerSf, fileId, pathId, mainAssetsManager, expectedType);
            if (resolved.IsValid)
            {
                resolved = new AssetRefKey(
                    stringPool.Intern(resolved.FileName),
                    resolved.PathId,
                    stringPool.InternNullable(resolved.OriginalPath));
            }

            pptrCache[cacheKey] = resolved;
            return resolved;
        }

        for (int idx = 0; idx < collected.Count; idx++)
        {
            if ((idx & 511) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var go = collected[idx];
            if (go == null) continue;

            Renderer? renderer = go.m_MeshRenderer as Renderer
                ?? (Renderer?)go.m_SkinnedMeshRenderer
                ?? go.m_SpriteRenderer;
            var components = go.m_Components;
            bool hasMultiComponents = components is { Length: > 1 };
            bool hasNonTransformSingleComponent = components is { Length: 1 }
                && (go.m_Transform == null || components[0].m_PathID != go.m_Transform.m_PathID);
            if (renderer == null && !hasMultiComponents && !hasNonTransformSingleComponent)
            {
                continue;
            }

            if (renderer == null && components != null)
            {
                var goFile = go.assetsFile;
                for (int c = 0; c < components.Length; c++)
                {
                    var compPtr = components[c];
                    if (compPtr.TryGet(out var comp) && comp is Renderer r)
                    {
                        renderer = r;
                        break;
                    }

                    if (compPtr.m_FileID == 0
                        && goFile?.ObjectInfoDic != null
                        && goFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                        && compInfo != null
                        && compInfo.classID == (int)ClassIDType.ParticleSystemRenderer)
                    {
                        skippedAuxCount++;
                    }
                }
            }

            List<Component>? colliders = null;
            List<AssetStudio.Object>? terrainColliderObjects = null;
            List<Light>? lights = null;
            List<ReflectionProbe>? probes = null;
            Terrain? terrain = null;
            Terrain? terrainAnyDrawMode = null;
            if (components != null && (hasMultiComponents || hasNonTransformSingleComponent))
            {
                for (int c = 0; c < components.Length; c++)
                {
                    if (!components[c].TryGet(out var comp)) continue;
                    if (comp is Terrain { IsTruncated: false } anyTerrain)
                    {
                        terrainAnyDrawMode = anyTerrain;
                        if (anyTerrain.m_DrawHeightmap) terrain = anyTerrain;
                    }
                    if (comp.type == ClassIDType.TerrainCollider)
                    {
                        terrainColliderObjects ??= new List<AssetStudio.Object>(1);
                        terrainColliderObjects.Add(comp);
                    }
                    else if (comp.type is ClassIDType.BoxCollider or ClassIDType.SphereCollider or ClassIDType.CapsuleCollider or ClassIDType.MeshCollider)
                    {
                        colliders ??= new List<Component>(2);
                        colliders.Add(comp);
                    }
                    else if (comp is Light lightComp)
                    {
                        lights ??= new List<Light>(1);
                        lights.Add(lightComp);
                    }
                    else if (comp is ReflectionProbe probeComp)
                    {
                        probes ??= new List<ReflectionProbe>(1);
                        probes.Add(probeComp);
                    }
                    else if (comp.type == ClassIDType.ParticleSystem && comp.assetsFile != null)
                    {
                        collectedParticleSystems.Add(new Scene3DAssetRef(comp.assetsFile.fileName ?? string.Empty, comp.m_PathID, AssetHandle.BuildUniqueID(comp.assetsFile, comp.m_PathID)));
                    }
                    else if (comp.type is ClassIDType.TrailRenderer or ClassIDType.LineRenderer && comp.assetsFile != null)
                    {
                        collectedTrailAndLines.Add(new Scene3DAssetRef(comp.assetsFile.fileName ?? string.Empty, comp.m_PathID, AssetHandle.BuildUniqueID(comp.assetsFile, comp.m_PathID)));
                    }
                    else if (comp.type == ClassIDType.Canvas && comp.assetsFile != null)
                    {
                        collectedCanvases.Add(new Scene3DAssetRef(comp.assetsFile.fileName ?? string.Empty, comp.m_PathID, AssetHandle.BuildUniqueID(comp.assetsFile, comp.m_PathID)));
                    }
                    else if (comp is MonoBehaviour mb && mb.m_Script != null && !mb.m_Script.IsNull && mb.assetsFile != null
                        && mb.m_Script.TryGet(out var ms) && ms != null
                        && string.Equals(ms.m_ClassName, "UIDocument", StringComparison.Ordinal)
                        && (string.Equals(ms.m_Namespace, "UnityEngine.UIElements", StringComparison.Ordinal)
                            || string.Equals(ms.m_Namespace, "UnityEngine.Experimental.UIElements", StringComparison.Ordinal)))
                    {
                        collectedUiDocuments.Add(new Scene3DAssetRef(mb.assetsFile.fileName ?? string.Empty, mb.m_PathID, AssetHandle.BuildUniqueID(mb.assetsFile, mb.m_PathID)));
                    }
                    else if (comp.type == ClassIDType.LightProbeProxyVolume)
                    {
                        var lppvTr = Scene3DSceneBuilder.ResolveTransform(go);
                        if (lppvTr == null || !transformSolver.ResolveEffectiveActive(go, lppvTr)) continue;
                        Matrix4x4 lppvWorld = transformSolver.ResolveWorldMatrixRH(lppvTr);
                        var lppvInfo = Scene3DSceneBuilder.ExtractLightProbeProxyVolumeInfo(comp, lppvWorld);
                        if (lppvInfo != null)
                        {
                            collectedLppvs.Add(lppvInfo);
                        }
                    }
                }
            }

            if (renderer == null && colliders == null && terrainColliderObjects == null && lights == null && probes == null && terrain == null)
            {
                continue;
            }

            var transform = Scene3DSceneBuilder.ResolveTransform(go);
            Matrix4x4 world = transform != null
                ? transformSolver.ResolveWorldMatrixRH(transform)
                : Matrix4x4.Identity;
            string path = transform != null
                ? transformSolver.ResolveHierarchyPath(transform, stringPool)
                : stringPool.Intern(go.m_Name ?? "GameObject");
            bool effectiveActive = transform != null
                ? transformSolver.ResolveEffectiveActive(go, transform)
                : go.m_IsActive;
            int layer = Math.Clamp(go.m_Layer, 0, 31);
            string sourceFile = stringPool.Intern(go.assetsFile?.fileName);
            string internedGoName = stringPool.Intern(go.m_Name);
            if (terrain != null && !terrain.m_TerrainData.IsNull)
            {
                terrains.Add(Scene3DTerrainPlacement.Read(terrain, go, path, effectiveActive, world, mainAssetsManager));
                terrainTileMetas.Add(new TerrainTileBuildMeta(
                    GroupingId: terrain.m_GroupingID,
                    AllowAutoConnect: terrain.m_AllowAutoConnect,
                    HeightmapPixelError: terrain.m_HeightmapPixelError,
                    HeightmapMinimumLodSimplification: terrain.m_HeightmapMinimumLODSimplification,
                    HeightmapMaximumLod: terrain.m_HeightmapMaximumLOD,
                    DrawTreesAndFoliage: terrain.m_DrawTreesAndFoliage,
                    DetailObjectDensity: terrain.m_DetailObjectDensity,
                    DetailObjectDistance: terrain.m_DetailObjectDistance,
                    TreeDistance: terrain.m_TreeDistance));
            }

            if (terrainColliderObjects != null)
            {
                for (int tci = 0; tci < terrainColliderObjects.Count; tci++)
                {
                    var tcObj = terrainColliderObjects[tci];
                    if (!TryExtractTerrainColliderProperties(tcObj, out var tcProps))
                    {
                        continue;
                    }

                    AssetRefKey tdRef = default;
                    if (tcProps.TerrainDataPathId != 0)
                    {
                        tdRef = ResolvePPtrCached(tcObj.assetsFile, tcProps.TerrainDataFileId, tcProps.TerrainDataPathId, ClassIDType.TerrainData);
                    }
                    else if (terrainAnyDrawMode != null && !terrainAnyDrawMode.m_TerrainData.IsNull)
                    {
                        tdRef = ResolvePPtrCached(
                            terrainAnyDrawMode.assetsFile,
                            terrainAnyDrawMode.m_TerrainData.m_FileID,
                            terrainAnyDrawMode.m_TerrainData.m_PathID,
                            ClassIDType.TerrainData);
                    }

                    if (!tdRef.IsValid)
                    {
                        continue;
                    }

                    pendingTerrainColliders.Add(new PendingTerrainColliderRecord
                    {
                        Name = internedGoName,
                        HierarchyPath = path,
                        Layer = layer,
                        EffectiveActive = effectiveActive,
                        Enabled = tcProps.Enabled,
                        IsTrigger = tcProps.IsTrigger,
                        EnableTreeColliders = tcProps.EnableTreeColliders,
                        WorldMatrix = world,
                        TerrainDataRef = tdRef,
                        GameObjectPathId = go.m_PathID,
                        SourceFileName = sourceFile
                    });
                }
            }

            if (lights != null)
            {
                for (int li = 0; li < lights.Count; li++)
                {
                    collectedLights.Add(Scene3DSceneBuilder.ExtractLightInfo(lights[li], go.m_Name, world, effectiveActive, resolveAssetRef));
                }
            }

            if (probes != null)
            {
                for (int pi = 0; pi < probes.Count; pi++)
                {
                    collectedProbes.Add(Scene3DSceneBuilder.ExtractReflectionProbeInfo(probes[pi], go.m_Name, world, effectiveActive, resolveAssetRef, transform));
                }
            }

            if (renderer is SpriteRenderer spriteRenderer)
            {
                if (Scene3DSceneBuilder.HasUnassignedMesh(go, renderer))
                {
                    unassignedMeshRenderers++;
                }
                else
                {
                    int spriteLodGroupIndex = -1;
                    uint spriteLodMask = 0u;
                    if (lodExtraction.HasLodGroups)
                    {
                        lodExtraction.TryGetRendererLod(renderer, out spriteLodGroupIndex, out spriteLodMask);
                    }

                    Sprite? sprite = null;
                    if (!spriteRenderer.m_Sprite.TryGet(out sprite) || sprite == null)
                    {
                        var spriteRef = ResolvePPtrRef(
                            spriteRenderer.assetsFile,
                            spriteRenderer.m_Sprite.m_FileID,
                            spriteRenderer.m_Sprite.m_PathID,
                            mainAssetsManager,
                            ClassIDType.Sprite);
                        spritesByRef.TryGetValue(spriteRef, out sprite);
                    }

                    if (sprite == null)
                    {
                        continue;
                    }

                    Texture2D? spriteTexture = null;
                    string spriteTextureId = string.Empty;
                    var texturePtr = sprite.m_RD.texture;
                    if (texturePtr != null && !texturePtr.IsNull)
                    {
                        if (texturePtr.TryGet(out var resolvedTexture) && resolvedTexture != null)
                        {
                            spriteTexture = resolvedTexture;
                            spriteTextureId = AssetHandle.BuildUniqueID(resolvedTexture.assetsFile, resolvedTexture.m_PathID);
                        }
                        else
                        {
                            spriteTextureId = Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(
                                sprite.assetsFile,
                                texturePtr.m_FileID,
                                texturePtr.m_PathID).AssetUniqueId;
                        }
                    }

                    var spriteGeometry = Scene3DMeshGeometryBuilder.BuildFromSprite(
                        sprite,
                        spriteTexture,
                        spriteRenderer.m_FlipX,
                        spriteRenderer.m_FlipY);
                    if (spriteGeometry.IsValid)
                    {
                        Scene3DSceneBuilder.ExtractRendererProbeAndShadowMetadata(
                            spriteRenderer,
                            resolveAssetRef,
                            transformSolver,
                            out bool spriteStaticShadowCaster,
                            out bool spriteHasProbeAnchor,
                            out var spriteProbeAnchorWorldPos,
                            out var spriteLppvOverride);
                        pendingRenderers.Add(new PendingRendererRecord
                        {
                            Name = go.m_Name ?? string.Empty,
                            HierarchyPath = path,
                            Layer = layer,
                            EffectiveActive = effectiveActive,
                            RendererEnabled = spriteRenderer.m_Enabled,
                            WorldMatrix = world,
                            IsSprite = true,
                            SpriteGeometry = spriteGeometry,
                            SpriteTextureAssetId = spriteTextureId,
                            SpriteTint = new System.Numerics.Vector4(
                                float.IsFinite(spriteRenderer.m_Color.R) ? Math.Clamp(spriteRenderer.m_Color.R, 0f, 1f) : 1f,
                                float.IsFinite(spriteRenderer.m_Color.G) ? Math.Clamp(spriteRenderer.m_Color.G, 0f, 1f) : 1f,
                                float.IsFinite(spriteRenderer.m_Color.B) ? Math.Clamp(spriteRenderer.m_Color.B, 0f, 1f) : 1f,
                                float.IsFinite(spriteRenderer.m_Color.A) ? Math.Clamp(spriteRenderer.m_Color.A, 0f, 1f) : 1f),
                            CastShadows = spriteRenderer.m_CastShadows,
                            ReceiveShadows = spriteRenderer.m_ReceiveShadows,
                            LightmapIndex = spriteRenderer.m_LightmapIndex == 0xFFFF ? -1 : spriteRenderer.m_LightmapIndex,
                            LightmapScaleOffset = Scene3DSceneBuilder.SanitizeLightmapScaleOffset(spriteRenderer.m_LightmapTilingOffset),
                            DynamicLightmapIndex = spriteRenderer.m_LightmapIndexDynamic == 0xFFFF ? -1 : spriteRenderer.m_LightmapIndexDynamic,
                            DynamicLightmapScaleOffset = Scene3DSceneBuilder.SanitizeLightmapScaleOffset(spriteRenderer.m_LightmapTilingOffsetDynamic),
                            ReflectionProbeUsage = spriteRenderer.m_ReflectionProbeUsage,
                            LightProbeUsage = spriteRenderer.m_LightProbeUsage,
                            StaticShadowCaster = spriteStaticShadowCaster,
                            HasProbeAnchor = spriteHasProbeAnchor,
                            ProbeAnchorWorldPos = spriteProbeAnchorWorldPos,
                            LightProbeVolumeOverride = spriteLppvOverride,
                            RenderingLayerMask = spriteRenderer.m_RenderingLayerMask,
                            SortingLayerID = spriteRenderer.m_SortingLayerID,
                            SortingLayer = spriteRenderer.m_SortingLayer,
                            SortingOrder = spriteRenderer.m_SortingOrder,
                            RendererPriority = spriteRenderer.m_RendererPriority,
                            LodGroupIndex = spriteLodGroupIndex,
                            LodMask = spriteLodMask,
                            GameObjectPathId = go.m_PathID,
                            SourceFileName = sourceFile
                        });
                    }
                }
            }
            else if (renderer != null)
            {
                if (Scene3DSceneBuilder.HasUnassignedMesh(go, renderer))
                {
                    unassignedMeshRenderers++;
                }
                else
                {
                    int lodGroupIndex = -1;
                    uint lodMask = 0u;
                    if (lodExtraction.HasLodGroups)
                    {
                        lodExtraction.TryGetRendererLod(renderer, out lodGroupIndex, out lodMask);
                    }

                    var meshRef = ResolveRendererMeshRefCached(go, renderer, ResolvePPtrCached);
                    if (meshRef.IsValid)
                    {
                        var matRefs = ResolveRendererMaterialRefsCached(renderer, ResolvePPtrCached, singleMaterialArrayCache);
                        bool isStaticBatched = false;
                        int firstSub = 0;
                        int subCount = 0;
                        uint[]? subsetIndices = null;
                        if (renderer.m_StaticBatchInfo is { subMeshCount: > 0 } sbi)
                        {
                            firstSub = sbi.firstSubMesh;
                            subCount = sbi.subMeshCount;
                            isStaticBatched = true;
                        }
                        else if (renderer.m_SubsetIndices is { Length: > 0 } subsets)
                        {
                            subsetIndices = subsets;
                            isStaticBatched = true;
                        }

                        Scene3DSceneBuilder.ExtractRendererProbeAndShadowMetadata(
                            renderer,
                            resolveAssetRef,
                            transformSolver,
                            out bool rendererStaticShadowCaster,
                            out bool rendererHasProbeAnchor,
                            out var rendererProbeAnchorWorldPos,
                            out var rendererLppvOverride);
                        pendingRenderers.Add(new PendingRendererRecord
                        {
                            Name = internedGoName,
                            HierarchyPath = path,
                            Layer = layer,
                            EffectiveActive = effectiveActive,
                            RendererEnabled = renderer.m_Enabled,
                            WorldMatrix = isStaticBatched ? Matrix4x4.Identity : world,
                            IsStaticBatched = isStaticBatched,
                            StaticBatchFirstSubMesh = firstSub,
                            StaticBatchSubMeshCount = subCount,
                            SubsetIndices = subsetIndices,
                            MeshRef = meshRef,
                            MaterialRefs = matRefs,
                            CastShadows = renderer.m_CastShadows,
                            ReceiveShadows = renderer.m_ReceiveShadows,
                            LightmapIndex = renderer.m_LightmapIndex == 0xFFFF ? -1 : renderer.m_LightmapIndex,
                            LightmapScaleOffset = Scene3DSceneBuilder.SanitizeLightmapScaleOffset(renderer.m_LightmapTilingOffset),
                            DynamicLightmapIndex = renderer.m_LightmapIndexDynamic == 0xFFFF ? -1 : renderer.m_LightmapIndexDynamic,
                            DynamicLightmapScaleOffset = Scene3DSceneBuilder.SanitizeLightmapScaleOffset(renderer.m_LightmapTilingOffsetDynamic),
                            ReflectionProbeUsage = renderer.m_ReflectionProbeUsage,
                            LightProbeUsage = renderer.m_LightProbeUsage,
                            StaticShadowCaster = rendererStaticShadowCaster,
                            HasProbeAnchor = rendererHasProbeAnchor,
                            ProbeAnchorWorldPos = rendererProbeAnchorWorldPos,
                            LightProbeVolumeOverride = rendererLppvOverride,
                            RenderingLayerMask = renderer.m_RenderingLayerMask,
                            SortingLayerID = renderer.m_SortingLayerID,
                            SortingLayer = renderer.m_SortingLayer,
                            SortingOrder = renderer.m_SortingOrder,
                            RendererPriority = renderer.m_RendererPriority,
                            HasAdditionalVertexStreams = renderer is MeshRenderer mr && mr.m_AdditionalVertexStreams is { IsNull: false },
                            LodGroupIndex = lodGroupIndex,
                            LodMask = lodMask,
                            GameObjectPathId = go.m_PathID,
                            SourceFileName = sourceFile
                        });
                    }
                }
            }

            if (colliders != null)
            {
                for (int ci = 0; ci < colliders.Count; ci++)
                {
                    var comp = colliders[ci];
                    if (comp.type == ClassIDType.MeshCollider)
                    {
                        if (ColliderMeshConverter.TryExtractColliderProperties(comp, null, out var props)
                            && props.Kind == ColliderKind.Mesh
                            && props.MeshPathId != 0)
                        {
                            var colMeshRef = ResolvePPtrCached(comp.assetsFile, props.MeshFileId, props.MeshPathId, ClassIDType.Mesh);
                            if (colMeshRef.IsValid)
                            {
                                pendingMeshColliders.Add(new PendingMeshColliderRecord
                                {
                                    Name = internedGoName,
                                    HierarchyPath = path,
                                    Layer = layer,
                                    EffectiveActive = effectiveActive,
                                    IsTrigger = props.IsTrigger,
                                    WorldMatrix = world,
                                    MeshRef = colMeshRef,
                                    GameObjectPathId = go.m_PathID,
                                    SourceFileName = sourceFile
                                });
                            }
                        }
                    }
                    else
                    {
                        var colGeom = ColliderMeshConverter.TryBuildColliderMesh(comp, go.m_Name ?? string.Empty);
                        if (colGeom != null && colGeom.Positions.Length > 0 && colGeom.TriangleIndices.Length >= 3)
                        {
                            pendingPrimitiveColliders.Add(new PendingPrimitiveColliderRecord
                            {
                                Name = go.m_Name ?? string.Empty,
                                HierarchyPath = path,
                                Layer = layer,
                                EffectiveActive = effectiveActive,
                                WorldMatrix = world,
                                Geometry = colGeom,
                                GameObjectPathId = go.m_PathID,
                                SourceFileName = sourceFile
                            });
                        }
                    }
                }
            }
        }
    }

    private sealed class CombinedBundleWork
    {
        public required string DiskPath { get; init; }
        public required string NormalizedPath { get; init; }
        public List<AssetRefKey> MaterialKeys { get; } = new(4);
        public List<AssetRefKey> MeshKeys { get; } = new(8);
        public bool HasColliderMesh { get; set; }
    }

    private sealed class CombinedBundleWaveResult
    {
        public List<(AssetRefKey Key, RawMaterialData Raw)>? Materials;
        public List<(AssetRefKey Key, RawShaderData Raw)>? Shaders;
        public List<AssetRefKey>? ExternalParentRefs;
        public List<AssetRefKey>? ExternalShaderRefs;
        public List<(AssetRefKey Key, MeshMetaRecord Meta)>? MeshMetas;
        public List<(AssetRefKey Key, ColliderMeshGeometry Geom)>? ColliderGeoms;
    }

    private static string NormalizeBundleDiskPath(string path)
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

    private static bool AreSameBundleDiskPath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(a, b, comparison);
    }

    private static int CompareAssetRefKeyDeterministic(AssetRefKey a, AssetRefKey b)
    {
        int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.FileName ?? string.Empty, b.FileName ?? string.Empty);
        if (cmp != 0) return cmp;
        cmp = a.PathId.CompareTo(b.PathId);
        if (cmp != 0) return cmp;
        return StringComparer.OrdinalIgnoreCase.Compare(a.OriginalPath ?? string.Empty, b.OriginalPath ?? string.Empty);
    }

    private static bool IsRefInOpenScope(
        Scene3DEphemeralBundleScope scope,
        string scopeNormalizedDiskPath,
        AssetRefKey key,
        ClassIDType expectedClassId)
    {
        if (!key.IsValid)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(key.OriginalPath)
            && !AreSameBundleDiskPath(NormalizeBundleDiskPath(key.OriginalPath), scopeNormalizedDiskPath))
        {
            return false;
        }

        var sf = scope.FindSerializedFile(key.FileName);
        if (sf?.ObjectInfoDic != null
            && sf.ObjectInfoDic.TryGetValue(key.PathId, out var info)
            && info != null
            && info.classID == (int)expectedClassId)
        {
            return true;
        }

        for (int i = 0; i < scope.SerializedFiles.Count; i++)
        {
            var candidate = scope.SerializedFiles[i];
            if (ReferenceEquals(candidate, sf))
            {
                continue;
            }
            if (candidate.ObjectInfoDic != null
                && candidate.ObjectInfoDic.TryGetValue(key.PathId, out var candInfo)
                && candInfo != null
                && candInfo.classID == (int)expectedClassId
                && (string.IsNullOrWhiteSpace(key.FileName)
                    || string.Equals(candidate.fileName, key.FileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(AssetIndexArena.NormalizeSerializedFileName(candidate.fileName), AssetIndexArena.NormalizeSerializedFileName(key.FileName), StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static SerializedFile? FindMeshSerializedFileInScope(Scene3DEphemeralBundleScope scope, AssetRefKey key)
    {
        var preferred = scope.FindSerializedFile(key.FileName);
        if (preferred?.ObjectInfoDic != null
            && preferred.ObjectInfoDic.TryGetValue(key.PathId, out var prefInfo)
            && prefInfo != null
            && prefInfo.classID == (int)ClassIDType.Mesh)
        {
            return preferred;
        }

        for (int i = 0; i < scope.SerializedFiles.Count; i++)
        {
            var candidate = scope.SerializedFiles[i];
            if (ReferenceEquals(candidate, preferred))
            {
                continue;
            }

            if (candidate.ObjectInfoDic != null
                && candidate.ObjectInfoDic.TryGetValue(key.PathId, out var info)
                && info != null
                && info.classID == (int)ClassIDType.Mesh)
            {
                return candidate;
            }
        }

        return null;
    }

    private static MeshMetaRecord ToMeshMetaRecord(FastMeshHeaderBounds fastBounds) => new()
    {
        Name = fastBounds.Name,
        SubMeshCount = fastBounds.SubMeshCount,
        SubMeshBounds = fastBounds.SubMeshBounds,
        FullMin = fastBounds.FullMin,
        FullMax = fastBounds.FullMax,
        HasValidFullBounds = true
    };

    private static void ResolveMaterialsShadersAndMeshMetadataEphemerally(
        AssetsManager mainAssetsManager,
        HashSet<AssetRefKey> rootMaterialKeys,
        HashSet<AssetRefKey> meshKeys,
        HashSet<AssetRefKey> meshColliderKeys,
        Scene3DEphemeralBundleScope? preopenedSceneScope,
        Func<string, string?> resolveDiskPathByFileName,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha,
        SQLiteProjectIndexCache? sqliteCache,
        string? cacheFolder,
        string? cacheSignature,
        out Dictionary<AssetRefKey, Scene3DResolvedSurface> resolvedSurfaces,
        out Dictionary<AssetRefKey, MeshMetaRecord> meshMetaByKey,
        out Dictionary<AssetRefKey, ColliderMeshGeometry> meshColliderGeomByKey,
        CancellationToken cancellationToken,
        Action<int, int, string>? progressCallback,
        string? sceneSourcePath = null)
    {
        resolvedSurfaces = new Dictionary<AssetRefKey, Scene3DResolvedSurface>(rootMaterialKeys.Count, AssetRefKeyComparer.Instance);
        meshMetaByKey = new Dictionary<AssetRefKey, MeshMetaRecord>(meshKeys.Count, AssetRefKeyComparer.Instance);
        meshColliderGeomByKey = new Dictionary<AssetRefKey, ColliderMeshGeometry>(meshColliderKeys.Count, AssetRefKeyComparer.Instance);

        if (rootMaterialKeys.Count == 0 && meshKeys.Count == 0)
        {
            return;
        }

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string? preopenedSceneNormalizedPath = preopenedSceneScope != null && !string.IsNullOrWhiteSpace(preopenedSceneScope.DiskPath)
            ? NormalizeBundleDiskPath(preopenedSceneScope.DiskPath)
            : null;
        int maxParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var callbackLock = new object();

        bool SafeShouldPreserveAlpha(Material? mat, string? shaderName)
        {
            lock (callbackLock)
            {
                return shouldPreserveMaterialTextureAlpha(mat, shaderName);
            }
        }

        var rawMaterials = new Dictionary<AssetRefKey, RawMaterialData>(rootMaterialKeys.Count, AssetRefKeyComparer.Instance);
        var rawShaders = new Dictionary<AssetRefKey, RawShaderData>(Math.Max(16, rootMaterialKeys.Count / 4), AssetRefKeyComparer.Instance);
        var attemptedMaterials = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
        var nextMaterialFrontier = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
        var pendingShaderKeys = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);

        // Build deterministic per-bundle combined work units for the initial pass (Materials + Mesh Metadata in ONE open per bundle).
        var workByPath = new Dictionary<string, CombinedBundleWork>(pathComparer);
        var noDiskMatKeys = new List<AssetRefKey>();
        var noDiskMeshKeys = new List<AssetRefKey>();

        var sortedRootMats = new List<AssetRefKey>(rootMaterialKeys);
        sortedRootMats.Sort(CompareAssetRefKeyDeterministic);
        for (int i = 0; i < sortedRootMats.Count; i++)
        {
            var key = sortedRootMats[i];
            if (!attemptedMaterials.Add(key)) continue;
            var diskPath = key.OriginalPath ?? resolveDiskPathByFileName(key.FileName);
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                string norm = NormalizeBundleDiskPath(diskPath);
                if (!workByPath.TryGetValue(norm, out var work))
                {
                    work = new CombinedBundleWork { DiskPath = diskPath, NormalizedPath = norm };
                    workByPath[norm] = work;
                }
                work.MaterialKeys.Add(key);
            }
            else
            {
                noDiskMatKeys.Add(key);
            }
        }

        var sortedMeshes = new List<AssetRefKey>(meshKeys);
        sortedMeshes.Sort(CompareAssetRefKeyDeterministic);
        for (int i = 0; i < sortedMeshes.Count; i++)
        {
            var key = sortedMeshes[i];
            var diskPath = key.OriginalPath ?? resolveDiskPathByFileName(key.FileName);
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                string norm = NormalizeBundleDiskPath(diskPath);
                if (!workByPath.TryGetValue(norm, out var work))
                {
                    work = new CombinedBundleWork { DiskPath = diskPath, NormalizedPath = norm };
                    workByPath[norm] = work;
                }
                work.MeshKeys.Add(key);
                if (meshColliderKeys.Contains(key))
                {
                    work.HasColliderMesh = true;
                }
            }
            else
            {
                noDiskMeshKeys.Add(key);
            }
        }

        var bundleWorkList = new List<CombinedBundleWork>(workByPath.Values);
        bundleWorkList.Sort((a, b) => pathComparer.Compare(a.NormalizedPath, b.NormalizedPath));

        if (bundleWorkList.Count > 0)
        {
            var results = new CombinedBundleWaveResult[bundleWorkList.Count];
            int completedBundles = 0;

            void ProcessCombinedBundle(int index)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var work = bundleWorkList[index];
                var slot = new CombinedBundleWaveResult();
                results[index] = slot;

                bool canReuseSceneScope = preopenedSceneScope != null
                    && preopenedSceneNormalizedPath != null
                    && AreSameBundleDiskPath(work.NormalizedPath, preopenedSceneNormalizedPath)
                    && !work.HasColliderMesh;

                Scene3DEphemeralBundleScope? scope = canReuseSceneScope
                    ? preopenedSceneScope
                    : Scene3DEphemeralBundleReader.Open(
                        work.DiskPath,
                        projectRoot: mainAssetsManager.ProjectRoot,
                        specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                        externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                        serializedFilesOnly: !work.HasColliderMesh,
                        lazyBlockDecompression: true,
                        lazyFallbackWhenPartialSkipped: true);

                List<AssetRefKey>? needsVertexBoundsFallback = null;
                if (scope != null)
                {
                    var reusableMeshReaders = work.MeshKeys.Count > 0
                        ? new Dictionary<SerializedFile, FileReader>(ReferenceEqualityComparer.Instance)
                        : null;
                    try
                    {
                        // 1) Materials + same-bundle variant parents + same-bundle shaders (offset-ordered)
                        if (work.MaterialKeys.Count > 0)
                        {
                            slot.Materials = new List<(AssetRefKey, RawMaterialData)>(work.MaterialKeys.Count);
                            var localAttemptedMats = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
                            var localReadShaders = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
                            List<AssetRefKey>? localPendingShaders = null;
                            var matQueue = new Queue<AssetRefKey>(work.MaterialKeys.Count);
                            var orderedMaterialKeys = OrderKeysByScopeOffset(scope, work.MaterialKeys);
                            for (int i = 0; i < orderedMaterialKeys.Count; i++)
                            {
                                var mk = orderedMaterialKeys[i];
                                if (localAttemptedMats.Add(mk))
                                {
                                    matQueue.Enqueue(mk);
                                }
                            }

                            while (matQueue.Count > 0)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var key = matQueue.Dequeue();
                                var mat = scope.MaterializeObject<Material>(key.FileName, key.PathId, cacheInSerializedFile: false);
                                if (mat == null) continue;

                                var raw = ExtractRawMaterialData(mat, mainAssetsManager, SafeShouldPreserveAlpha);
                                slot.Materials.Add((key, raw));

                                if (raw.ParentRef.IsValid)
                                {
                                    if (IsRefInOpenScope(scope, work.NormalizedPath, raw.ParentRef, ClassIDType.Material))
                                    {
                                        if (localAttemptedMats.Add(raw.ParentRef))
                                        {
                                            matQueue.Enqueue(raw.ParentRef);
                                        }
                                    }
                                    else
                                    {
                                        slot.ExternalParentRefs ??= new List<AssetRefKey>(4);
                                        slot.ExternalParentRefs.Add(raw.ParentRef);
                                    }
                                }

                                if (raw.ShaderRef.IsValid)
                                {
                                    if (IsRefInOpenScope(scope, work.NormalizedPath, raw.ShaderRef, ClassIDType.Shader))
                                    {
                                        if (localReadShaders.Add(raw.ShaderRef))
                                        {
                                            localPendingShaders ??= new List<AssetRefKey>(4);
                                            localPendingShaders.Add(raw.ShaderRef);
                                        }
                                    }
                                    else
                                    {
                                        slot.ExternalShaderRefs ??= new List<AssetRefKey>(4);
                                        slot.ExternalShaderRefs.Add(raw.ShaderRef);
                                    }
                                }
                            }

                            if (localPendingShaders is { Count: > 0 })
                            {
                                var orderedLocalShaders = OrderKeysByScopeOffset(scope, localPendingShaders);
                                slot.Shaders ??= new List<(AssetRefKey, RawShaderData)>(orderedLocalShaders.Count);
                                for (int si = 0; si < orderedLocalShaders.Count; si++)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    var shaderRef = orderedLocalShaders[si];
                                    var shader = scope.MaterializeObject<Shader>(shaderRef.FileName, shaderRef.PathId, cacheInSerializedFile: false);
                                    if (shader != null)
                                    {
                                        slot.Shaders.Add((shaderRef, ExtractRawShaderData(shader)));
                                    }
                                }
                            }
                        }

                        // 2) Mesh metadata via header-only TryReadFastMeshHeaderBounds (full Mesh ONLY for colliders / missing AABB), offset-ordered
                        if (work.MeshKeys.Count > 0)
                        {
                            slot.MeshMetas = new List<(AssetRefKey, MeshMetaRecord)>(work.MeshKeys.Count);
                            var orderedMeshKeys = OrderKeysByScopeOffset(scope, work.MeshKeys);
                            for (int i = 0; i < orderedMeshKeys.Count; i++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var key = orderedMeshKeys[i];
                                bool isCollider = meshColliderKeys.Contains(key);

                                if (!isCollider)
                                {
                                    var targetSf = FindMeshSerializedFileInScope(scope, key);
                                    if (targetSf != null)
                                    {
                                        FileReader? reusableReader = null;
                                        if (targetSf.reader != null && reusableMeshReaders != null
                                            && !reusableMeshReaders.TryGetValue(targetSf, out reusableReader))
                                        {
                                            reusableReader = targetSf.reader.Clone();
                                            reusableMeshReaders[targetSf] = reusableReader;
                                        }

                                        if (Scene3DShaderAssetSession.TryReadFastMeshHeaderBounds(
                                                targetSf,
                                                key.PathId,
                                                out var fastBounds,
                                                reusableReader,
                                                allowFullMeshFallback: false)
                                            && fastBounds != null)
                                        {
                                            slot.MeshMetas.Add((key, ToMeshMetaRecord(fastBounds)));
                                            continue;
                                        }

                                        if (work.HasColliderMesh)
                                        {
                                            var fullMesh = scope.MaterializeObject<Mesh>(key.FileName, key.PathId, cacheInSerializedFile: false);
                                            if (fullMesh != null)
                                            {
                                                var meta = ExtractMeshMetaFromHeader(fullMesh, allowVertexFallback: true);
                                                if (meta != null)
                                                {
                                                    slot.MeshMetas.Add((key, meta));
                                                }
                                            }
                                        }
                                        else
                                        {
                                            needsVertexBoundsFallback ??= new List<AssetRefKey>(4);
                                            needsVertexBoundsFallback.Add(key);
                                        }
                                    }
                                    continue;
                                }

                                // Collider mesh requires full vertex/index geometry (bundle opened with serializedFilesOnly: false, lazyBlockDecompression: true)
                                var colliderMesh = scope.MaterializeObject<Mesh>(key.FileName, key.PathId, cacheInSerializedFile: false);
                                if (colliderMesh == null) continue;

                                var colMeta = ExtractMeshMetaFromHeader(colliderMesh, allowVertexFallback: true);
                                if (colMeta != null)
                                {
                                    slot.MeshMetas.Add((key, colMeta));
                                }

                                var colGeom = ColliderMeshConverter.BuildMeshColliderMesh($"{colliderMesh.m_Name}_Collider_Mesh", colliderMesh, isTrigger: false);
                                if (colGeom != null && colGeom.Positions.Length > 0 && colGeom.TriangleIndices.Length >= 3)
                                {
                                    slot.ColliderGeoms ??= new List<(AssetRefKey, ColliderMeshGeometry)>(4);
                                    slot.ColliderGeoms.Add((key, colGeom));
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (reusableMeshReaders != null)
                        {
                            foreach (var r in reusableMeshReaders.Values)
                            {
                                try { r.Dispose(); } catch { }
                            }
                        }
                        if (!canReuseSceneScope)
                        {
                            scope.Dispose();
                        }
                    }
                }

                // Rare fallback: only if a non-collider mesh had missing/empty SubMesh localAABBs, read its vertex blocks lazily.
                if (needsVertexBoundsFallback is { Count: > 0 })
                {
                    using var lazyScope = Scene3DEphemeralBundleReader.Open(
                        work.DiskPath,
                        projectRoot: mainAssetsManager.ProjectRoot,
                        specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                        externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                        serializedFilesOnly: false,
                        lazyBlockDecompression: true);
                    if (lazyScope != null)
                    {
                        slot.MeshMetas ??= new List<(AssetRefKey, MeshMetaRecord)>(needsVertexBoundsFallback.Count);
                        var orderedFallbackMeshes = OrderKeysByScopeOffset(lazyScope, needsVertexBoundsFallback);
                        for (int i = 0; i < orderedFallbackMeshes.Count; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var key = orderedFallbackMeshes[i];
                            var mesh = lazyScope.MaterializeObject<Mesh>(key.FileName, key.PathId, cacheInSerializedFile: false);
                            if (mesh == null) continue;
                            var meta = ExtractMeshMetaFromHeader(mesh, allowVertexFallback: true);
                            if (meta != null)
                            {
                                slot.MeshMetas.Add((key, meta));
                            }
                        }
                    }
                }

                int done = Interlocked.Increment(ref completedBundles);
                if (progressCallback != null && ((done & 7) == 0 || done == bundleWorkList.Count))
                {
                    lock (callbackLock)
                    {
                        progressCallback(
                            26 + (int)(54.0 * done / bundleWorkList.Count),
                            100,
                            $"Reading material & mesh headers ({done}/{bundleWorkList.Count} bundles)...");
                    }
                }
            }

            if (bundleWorkList.Count == 1)
            {
                ProcessCombinedBundle(0);
            }
            else
            {
                Parallel.For(
                    0,
                    bundleWorkList.Count,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                            WorkloadKind.CpuBound,
                            WorkloadPriority.High,
                            Math.Min(maxParallelism, bundleWorkList.Count)),
                        CancellationToken = cancellationToken
                    },
                    ProcessCombinedBundle);
            }

            // Deterministic merge in sorted bundle order (0..N-1)
            for (int i = 0; i < results.Length; i++)
            {
                var slot = results[i];
                if (slot == null) continue;
                if (slot.Materials != null)
                {
                    for (int j = 0; j < slot.Materials.Count; j++)
                    {
                        var (k, raw) = slot.Materials[j];
                        rawMaterials[k] = raw;
                        attemptedMaterials.Add(k);
                    }
                }
                if (slot.Shaders != null)
                {
                    for (int j = 0; j < slot.Shaders.Count; j++)
                    {
                        var (k, raw) = slot.Shaders[j];
                        rawShaders.TryAdd(k, raw);
                    }
                }
                if (slot.ExternalParentRefs != null)
                {
                    for (int j = 0; j < slot.ExternalParentRefs.Count; j++)
                    {
                        nextMaterialFrontier.Add(slot.ExternalParentRefs[j]);
                    }
                }
                if (slot.ExternalShaderRefs != null)
                {
                    for (int j = 0; j < slot.ExternalShaderRefs.Count; j++)
                    {
                        pendingShaderKeys.Add(slot.ExternalShaderRefs[j]);
                    }
                }
                if (slot.MeshMetas != null)
                {
                    for (int j = 0; j < slot.MeshMetas.Count; j++)
                    {
                        var (k, meta) = slot.MeshMetas[j];
                        meshMetaByKey[k] = meta;
                    }
                }
                if (slot.ColliderGeoms != null)
                {
                    for (int j = 0; j < slot.ColliderGeoms.Count; j++)
                    {
                        var (k, geom) = slot.ColliderGeoms[j];
                        meshColliderGeomByKey[k] = geom;
                    }
                }
            }
        }

        // In-memory fallback for non-disk materials from the initial pass
        for (int i = 0; i < noDiskMatKeys.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = noDiskMatKeys[i];
            var mat = TryReadInMemoryObject<Material>(mainAssetsManager, key, ClassIDType.Material);
            if (mat != null)
            {
                var raw = ExtractRawMaterialData(mat, mainAssetsManager, shouldPreserveMaterialTextureAlpha);
                rawMaterials[key] = raw;
                if (raw.ParentRef.IsValid)
                {
                    nextMaterialFrontier.Add(raw.ParentRef);
                }
                if (raw.ShaderRef.IsValid)
                {
                    pendingShaderKeys.Add(raw.ShaderRef);
                }
            }
        }

        // In-memory fallback for non-disk meshes
        for (int i = 0; i < noDiskMeshKeys.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = noDiskMeshKeys[i];
            if (mainAssetsManager.TryFindSerializedFile(key.FileName, key.OriginalPath, out var sf) && sf != null)
            {
                bool isCollider = meshColliderKeys.Contains(key);
                if (!isCollider
                    && Scene3DShaderAssetSession.TryReadFastMeshHeaderBounds(sf, key.PathId, out var fastBounds, reusableReader: null, allowFullMeshFallback: true)
                    && fastBounds != null)
                {
                    meshMetaByKey[key] = ToMeshMetaRecord(fastBounds);
                    continue;
                }

                var mesh = TryReadInMemoryObject<Mesh>(mainAssetsManager, key, ClassIDType.Mesh);
                if (mesh != null)
                {
                    var meta = ExtractMeshMetaFromHeader(mesh, allowVertexFallback: true);
                    if (meta != null) meshMetaByKey[key] = meta;
                    if (isCollider)
                    {
                        var colGeom = ColliderMeshConverter.BuildMeshColliderMesh($"{mesh.m_Name}_Collider_Mesh", mesh, isTrigger: false);
                        if (colGeom != null && colGeom.Positions.Length > 0 && colGeom.TriangleIndices.Length >= 3)
                        {
                            meshColliderGeomByKey[key] = colGeom;
                        }
                    }
                }
            }
        }

        // Wave A (cross-bundle continuations): resolve remaining Material Variant parent chains in parallel until no unseen parents remain
        while (nextMaterialFrontier.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frontierList = new List<AssetRefKey>(nextMaterialFrontier.Count);
            foreach (var key in nextMaterialFrontier)
            {
                if (!attemptedMaterials.Contains(key) && !rawMaterials.ContainsKey(key))
                {
                    frontierList.Add(key);
                }
            }
            nextMaterialFrontier.Clear();
            if (frontierList.Count == 0) break;

            frontierList.Sort(CompareAssetRefKeyDeterministic);
            var matsByPath = new Dictionary<string, (string DiskPath, List<AssetRefKey> Keys)>(pathComparer);
            var waveNoDiskMats = new List<AssetRefKey>();

            for (int i = 0; i < frontierList.Count; i++)
            {
                var key = frontierList[i];
                if (!attemptedMaterials.Add(key)) continue;
                var diskPath = key.OriginalPath ?? resolveDiskPathByFileName(key.FileName);
                if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                {
                    string norm = NormalizeBundleDiskPath(diskPath);
                    if (!matsByPath.TryGetValue(norm, out var entry))
                    {
                        entry = (diskPath, new List<AssetRefKey>(4));
                        matsByPath[norm] = entry;
                    }
                    entry.Keys.Add(key);
                }
                else
                {
                    waveNoDiskMats.Add(key);
                }
            }

            if (matsByPath.Count > 0)
            {
                var orderedGroups = new List<(string NormPath, string DiskPath, List<AssetRefKey> Keys)>(matsByPath.Count);
                foreach (var kvp in matsByPath)
                {
                    orderedGroups.Add((kvp.Key, kvp.Value.DiskPath, kvp.Value.Keys));
                }
                orderedGroups.Sort((a, b) => pathComparer.Compare(a.NormPath, b.NormPath));

                var waveResults = new CombinedBundleWaveResult[orderedGroups.Count];

                void ProcessVariantGroup(int idx)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (normPath, diskPath, keys) = orderedGroups[idx];
                    var slot = new CombinedBundleWaveResult
                    {
                        Materials = new List<(AssetRefKey, RawMaterialData)>(keys.Count)
                    };
                    waveResults[idx] = slot;

                    bool reuseScene = preopenedSceneScope != null
                        && preopenedSceneNormalizedPath != null
                        && AreSameBundleDiskPath(normPath, preopenedSceneNormalizedPath);
                    var scope = reuseScene
                        ? preopenedSceneScope
                        : Scene3DEphemeralBundleReader.Open(
                            diskPath,
                            projectRoot: mainAssetsManager.ProjectRoot,
                            specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                            externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                            serializedFilesOnly: true,
                            lazyBlockDecompression: true,
                            lazyFallbackWhenPartialSkipped: true);
                    if (scope == null) return;

                    try
                    {
                        var localAttempted = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
                        var localShaders = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
                        List<AssetRefKey>? localPendingShaders = null;
                        var queue = new Queue<AssetRefKey>(keys.Count);
                        var orderedVariantKeys = OrderKeysByScopeOffset(scope, keys);
                        for (int i = 0; i < orderedVariantKeys.Count; i++)
                        {
                            if (localAttempted.Add(orderedVariantKeys[i]))
                            {
                                queue.Enqueue(orderedVariantKeys[i]);
                            }
                        }

                        while (queue.Count > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var key = queue.Dequeue();
                            var mat = scope.MaterializeObject<Material>(key.FileName, key.PathId, cacheInSerializedFile: false);
                            if (mat == null) continue;

                            var raw = ExtractRawMaterialData(mat, mainAssetsManager, SafeShouldPreserveAlpha);
                            slot.Materials.Add((key, raw));

                            if (raw.ParentRef.IsValid)
                            {
                                if (IsRefInOpenScope(scope, normPath, raw.ParentRef, ClassIDType.Material))
                                {
                                    if (localAttempted.Add(raw.ParentRef))
                                    {
                                        queue.Enqueue(raw.ParentRef);
                                    }
                                }
                                else
                                {
                                    slot.ExternalParentRefs ??= new List<AssetRefKey>(2);
                                    slot.ExternalParentRefs.Add(raw.ParentRef);
                                }
                            }

                            if (raw.ShaderRef.IsValid)
                            {
                                if (IsRefInOpenScope(scope, normPath, raw.ShaderRef, ClassIDType.Shader))
                                {
                                    if (localShaders.Add(raw.ShaderRef))
                                    {
                                        localPendingShaders ??= new List<AssetRefKey>(2);
                                        localPendingShaders.Add(raw.ShaderRef);
                                    }
                                }
                                else
                                {
                                    slot.ExternalShaderRefs ??= new List<AssetRefKey>(2);
                                    slot.ExternalShaderRefs.Add(raw.ShaderRef);
                                }
                            }
                        }

                        if (localPendingShaders is { Count: > 0 })
                        {
                            var orderedVariantShaders = OrderKeysByScopeOffset(scope, localPendingShaders);
                            slot.Shaders ??= new List<(AssetRefKey, RawShaderData)>(orderedVariantShaders.Count);
                            for (int si = 0; si < orderedVariantShaders.Count; si++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var shRef = orderedVariantShaders[si];
                                var sh = scope.MaterializeObject<Shader>(shRef.FileName, shRef.PathId, cacheInSerializedFile: false);
                                if (sh != null)
                                {
                                    slot.Shaders.Add((shRef, ExtractRawShaderData(sh)));
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (!reuseScene)
                        {
                            scope.Dispose();
                        }
                    }
                }

                if (orderedGroups.Count == 1)
                {
                    ProcessVariantGroup(0);
                }
                else
                {
                    Parallel.For(
                        0,
                        orderedGroups.Count,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                                WorkloadKind.CpuBound,
                                WorkloadPriority.High,
                                Math.Min(maxParallelism, orderedGroups.Count)),
                            CancellationToken = cancellationToken
                        },
                        ProcessVariantGroup);
                }

                for (int i = 0; i < waveResults.Length; i++)
                {
                    var slot = waveResults[i];
                    if (slot == null) continue;
                    if (slot.Materials != null)
                    {
                        for (int j = 0; j < slot.Materials.Count; j++)
                        {
                            var (k, raw) = slot.Materials[j];
                            rawMaterials[k] = raw;
                            attemptedMaterials.Add(k);
                        }
                    }
                    if (slot.Shaders != null)
                    {
                        for (int j = 0; j < slot.Shaders.Count; j++)
                        {
                            rawShaders.TryAdd(slot.Shaders[j].Key, slot.Shaders[j].Raw);
                        }
                    }
                    if (slot.ExternalParentRefs != null)
                    {
                        for (int j = 0; j < slot.ExternalParentRefs.Count; j++)
                        {
                            nextMaterialFrontier.Add(slot.ExternalParentRefs[j]);
                        }
                    }
                    if (slot.ExternalShaderRefs != null)
                    {
                        for (int j = 0; j < slot.ExternalShaderRefs.Count; j++)
                        {
                            pendingShaderKeys.Add(slot.ExternalShaderRefs[j]);
                        }
                    }
                }
            }

            for (int i = 0; i < waveNoDiskMats.Count; i++)
            {
                var key = waveNoDiskMats[i];
                var mat = TryReadInMemoryObject<Material>(mainAssetsManager, key, ClassIDType.Material);
                if (mat != null)
                {
                    var raw = ExtractRawMaterialData(mat, mainAssetsManager, shouldPreserveMaterialTextureAlpha);
                    rawMaterials[key] = raw;
                    if (raw.ParentRef.IsValid) nextMaterialFrontier.Add(raw.ParentRef);
                    if (raw.ShaderRef.IsValid) pendingShaderKeys.Add(raw.ShaderRef);
                }
            }
        }

        // Final shader pass: read any remaining external Shaders not already read in the initial or variant passes (parallel, lazy)
        foreach (var raw in rawMaterials.Values)
        {
            if (raw.ShaderRef.IsValid && !rawShaders.ContainsKey(raw.ShaderRef))
            {
                pendingShaderKeys.Add(raw.ShaderRef);
            }
        }

        if (pendingShaderKeys.Count > 0)
        {
            var remainingShaders = new List<AssetRefKey>(pendingShaderKeys.Count);
            foreach (var sk in pendingShaderKeys)
            {
                if (!rawShaders.ContainsKey(sk))
                {
                    remainingShaders.Add(sk);
                }
            }

            if (remainingShaders.Count > 0)
            {
                remainingShaders.Sort(CompareAssetRefKeyDeterministic);
                var shadersByPath = new Dictionary<string, (string DiskPath, List<AssetRefKey> Keys)>(pathComparer);
                var noDiskShaderKeys = new List<AssetRefKey>();

                for (int i = 0; i < remainingShaders.Count; i++)
                {
                    var sk = remainingShaders[i];
                    var diskPath = sk.OriginalPath ?? resolveDiskPathByFileName(sk.FileName);
                    if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                    {
                        string norm = NormalizeBundleDiskPath(diskPath);
                        if (!shadersByPath.TryGetValue(norm, out var entry))
                        {
                            entry = (diskPath, new List<AssetRefKey>(4));
                            shadersByPath[norm] = entry;
                        }
                        entry.Keys.Add(sk);
                    }
                    else
                    {
                        noDiskShaderKeys.Add(sk);
                    }
                }

                if (shadersByPath.Count > 0)
                {
                    var orderedShaderGroups = new List<(string NormPath, string DiskPath, List<AssetRefKey> Keys)>(shadersByPath.Count);
                    foreach (var kvp in shadersByPath)
                    {
                        orderedShaderGroups.Add((kvp.Key, kvp.Value.DiskPath, kvp.Value.Keys));
                    }
                    orderedShaderGroups.Sort((a, b) => pathComparer.Compare(a.NormPath, b.NormPath));

                    var shaderResults = new List<(AssetRefKey Key, RawShaderData Raw)>?[orderedShaderGroups.Count];

                    void ProcessShaderGroup(int idx)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (normPath, diskPath, keys) = orderedShaderGroups[idx];
                        bool reuseScene = preopenedSceneScope != null
                            && preopenedSceneNormalizedPath != null
                            && AreSameBundleDiskPath(normPath, preopenedSceneNormalizedPath);
                        var scope = reuseScene
                            ? preopenedSceneScope
                            : Scene3DEphemeralBundleReader.Open(
                                diskPath,
                                projectRoot: mainAssetsManager.ProjectRoot,
                                specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                                externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                                serializedFilesOnly: true,
                                lazyBlockDecompression: true,
                                lazyFallbackWhenPartialSkipped: true);
                        if (scope == null) return;

                        try
                        {
                            var localList = new List<(AssetRefKey, RawShaderData)>(keys.Count);
                            var orderedShaders = OrderKeysByScopeOffset(scope, keys);
                            for (int i = 0; i < orderedShaders.Count; i++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var sk = orderedShaders[i];
                                var shader = scope.MaterializeObject<Shader>(sk.FileName, sk.PathId, cacheInSerializedFile: false);
                                if (shader != null)
                                {
                                    localList.Add((sk, ExtractRawShaderData(shader)));
                                }
                            }
                            shaderResults[idx] = localList;
                        }
                        finally
                        {
                            if (!reuseScene)
                            {
                                scope.Dispose();
                            }
                        }
                    }

                    if (orderedShaderGroups.Count == 1)
                    {
                        ProcessShaderGroup(0);
                    }
                    else
                    {
                        Parallel.For(
                            0,
                            orderedShaderGroups.Count,
                            new ParallelOptions
                            {
                                MaxDegreeOfParallelism = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                                    WorkloadKind.CpuBound,
                                    WorkloadPriority.High,
                                    Math.Min(maxParallelism, orderedShaderGroups.Count)),
                                CancellationToken = cancellationToken
                            },
                            ProcessShaderGroup);
                    }

                    for (int i = 0; i < shaderResults.Length; i++)
                    {
                        var list = shaderResults[i];
                        if (list == null) continue;
                        for (int j = 0; j < list.Count; j++)
                        {
                            rawShaders[list[j].Key] = list[j].Raw;
                        }
                    }
                }

                for (int i = 0; i < noDiskShaderKeys.Count; i++)
                {
                    var sk = noDiskShaderKeys[i];
                    var shader = TryReadInMemoryObject<Shader>(mainAssetsManager, sk, ClassIDType.Shader);
                    if (shader != null)
                    {
                        rawShaders[sk] = ExtractRawShaderData(shader);
                    }
                }
            }
        }

        // Resolve each root Material key deterministically in pure CPU memory using merged variant properties + SQLite fallback
        for (int i = 0; i < sortedRootMats.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rootKey = sortedRootMats[i];
            if (rawMaterials.ContainsKey(rootKey))
            {
                var surface = ResolveSurfaceFromRawMaterialChain(
                    rootKey,
                    rawMaterials,
                    rawShaders,
                    shouldPreserveMaterialTextureAlpha,
                    sqliteCache,
                    cacheFolder,
                    cacheSignature);
                if (surface != null)
                {
                    resolvedSurfaces[rootKey] = surface;
                    continue;
                }
            }

            // Fallback when the Material's bundle is missing or encrypted: SQLite MaterialCache chain
            var fallbackSurface = TryResolveSurfaceFromSqliteMaterialCache(
                rootKey,
                mainAssetsManager,
                shouldPreserveMaterialTextureAlpha,
                sqliteCache,
                cacheFolder,
                cacheSignature,
                sceneSourcePath);
            if (fallbackSurface != null)
            {
                resolvedSurfaces[rootKey] = fallbackSurface;
            }
        }
    }

    private static T? TryReadInMemoryObject<T>(
        AssetsManager mainAssetsManager,
        AssetRefKey key,
        ClassIDType expectedClassId)
        where T : AssetStudio.Object
    {
        if (!mainAssetsManager.TryFindSerializedFile(key.FileName, key.OriginalPath, out var sf) || sf == null)
        {
            return null;
        }

        if (sf.TryGetObject(key.PathId, out var existing) && existing is T existingTyped)
        {
            return existingTyped;
        }

        if (sf.reader != null
            && sf.ObjectInfoDic != null
            && sf.ObjectInfoDic.TryGetValue(key.PathId, out var info)
            && (ClassIDType)info.classID == expectedClassId)
        {
            using var localReader = sf.reader.Clone();
            return AssetsManager.CreateObjectFromReader(new ObjectReader(localReader, sf, info)) as T;
        }

        return null;
    }

    private static RawMaterialData ExtractRawMaterialData(
        Material mat,
        AssetsManager mainAssetsManager,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha)
    {
        var raw = new RawMaterialData
        {
            Name = mat.m_Name ?? string.Empty,
            UniqueId = mat.assetsFile != null ? AssetHandle.BuildUniqueID(mat.assetsFile, mat.m_PathID) : string.Empty,
            CustomRenderQueue = mat.m_CustomRenderQueue,
            UnityVersion = mat.version ?? Array.Empty<int>(),
            ValidKeywords = mat.m_ValidKeywords ?? Array.Empty<string>(),
            InvalidKeywords = mat.m_InvalidKeywords ?? Array.Empty<string>(),
            ModifiedSerializedProperties = mat.m_ModifiedSerializedProperties ?? Array.Empty<string>(),
            ModifiedSerializedPropertiesMask = mat.m_ModifiedSerializedPropertiesMask,
            LockedProperties = mat.m_LockedProperties ?? Array.Empty<string>(),
            BuildTextureStacks = mat.m_BuildTextureStacks ?? Array.Empty<BuildTextureStackReference>(),
            Colors = mat.m_SavedProperties?.m_Colors ?? Array.Empty<KeyValuePair<string, Color>>(),
            Floats = mat.m_SavedProperties?.m_Floats ?? Array.Empty<KeyValuePair<string, float>>(),
            Ints = mat.m_SavedProperties?.m_Ints ?? Array.Empty<KeyValuePair<string, int>>(),
            StringTags = mat.stringTagMap ?? Array.Empty<KeyValuePair<string, string>>(),
            PreserveAlphaHint = shouldPreserveMaterialTextureAlpha(mat, null),
            LightmapFlags = mat.m_LightmapFlags
        };

        if (mat.m_Shader != null && !mat.m_Shader.IsNull)
        {
            raw.ShaderRef = ResolvePPtrRef(mat.assetsFile, mat.m_Shader.m_FileID, mat.m_Shader.m_PathID, mainAssetsManager, ClassIDType.Shader);
        }

        if (mat.m_Parent != null && !mat.m_Parent.IsNull)
        {
            raw.ParentRef = ResolvePPtrRef(mat.assetsFile, mat.m_Parent.m_FileID, mat.m_Parent.m_PathID, mainAssetsManager, ClassIDType.Material);
        }

        for (int i = 0; i < raw.ValidKeywords.Length; i++)
        {
            var kw = raw.ValidKeywords[i];
            if (string.IsNullOrWhiteSpace(kw)) continue;
            if (kw.Contains("ALPHATEST", StringComparison.OrdinalIgnoreCase)
                || kw.Contains("ALPHACLIP", StringComparison.OrdinalIgnoreCase)
                || kw.Contains("ALPHA_TEST", StringComparison.OrdinalIgnoreCase)
                || kw.Contains("ALPHA_CLIP", StringComparison.OrdinalIgnoreCase)
                || kw.Contains("CUTOUT", StringComparison.OrdinalIgnoreCase))
            {
                raw.HasCutoutKeyword = true;
                break;
            }
        }

        for (int i = 0; i < raw.Floats.Length; i++)
        {
            var fk = raw.Floats[i].Key;
            if (string.IsNullOrWhiteSpace(fk)) continue;
            if (((string.Equals(fk, "_AlphaTest", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_AlphaClip", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_AlphaCutoffEnable", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_UseAlphaClip", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_EnableAlphaCutoff", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_AlphaClipping", StringComparison.OrdinalIgnoreCase))
                    && raw.Floats[i].Value >= 0.5f)
                || ((string.Equals(fk, "_ClipThreshold", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_AlphaClipThreshold", StringComparison.OrdinalIgnoreCase))
                    && float.IsFinite(raw.Floats[i].Value) && raw.Floats[i].Value > 0.001f && raw.Floats[i].Value < 0.999f))
            {
                raw.HasCutoutFloat = true;
                break;
            }
        }
        if (!raw.HasCutoutFloat)
        {
            for (int i = 0; i < raw.Ints.Length; i++)
            {
                var ik = raw.Ints[i].Key;
                if (string.IsNullOrWhiteSpace(ik)) continue;
                if ((string.Equals(ik, "_AlphaTest", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ik, "_AlphaClip", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ik, "_AlphaCutoffEnable", StringComparison.OrdinalIgnoreCase))
                    && raw.Ints[i].Value >= 1)
                {
                    raw.HasCutoutFloat = true;
                    break;
                }
            }
        }

        var texEnvs = mat.m_SavedProperties?.m_TexEnvs;
        if (texEnvs != null && texEnvs.Length > 0)
        {
            for (int i = 0; i < texEnvs.Length; i++)
            {
                var slotName = texEnvs[i].Key;
                var env = texEnvs[i].Value;
                if (string.IsNullOrWhiteSpace(slotName) || env == null) continue;

                string texAssetId = string.Empty;
                if (env.m_Texture != null && !env.m_Texture.IsNull)
                {
                    texAssetId = ResolveTextureUniqueId(mat.assetsFile, env.m_Texture.m_FileID, env.m_Texture.m_PathID, mainAssetsManager);
                    if (env.m_Texture.TryGetAssetsFile(out var file)
                        && file.TryGetObject(env.m_Texture.m_PathID, out var loaded) && loaded is Texture2D texture)
                    {
                        if (!string.IsNullOrEmpty(texAssetId))
                        {
                            raw.TextureMetaByAssetId ??= new(StringComparer.Ordinal);
                            raw.TextureMetaByAssetId[texAssetId] = (
                                texture.m_TextureFormat,
                                texture.m_Name ?? string.Empty,
                                MaterialSamplerSettings.FromTexture(texture));
                        }
                        if (slotName is ("_BaseColorMap0" or "_BaseColorMap1" or "_BaseColorMap2" or "_BaseColorMap3"))
                        {
                            raw.LayerColorMips ??= new(StringComparer.Ordinal);
                            raw.LayerColorMips[texAssetId] = HdrpLitMaterial.LastColorMipLevel(texture);
                        }
                    }
                }

                // Store a lightweight detached UnityTexEnv (no SerializedFile pointer!) so MaterialPbrApproximationResolver can read scale/offset.
                var detachedEnv = new UnityTexEnv(
                    new PPtr<Texture>(env.m_Texture?.m_FileID ?? 0, env.m_Texture?.m_PathID ?? 0, null!),
                    env.m_Scale,
                    env.m_Offset);
                raw.TexEnvs.Add((slotName, texAssetId, Scene3DSceneBuilder.ExtractUvScaleOffset(env), detachedEnv));
            }
        }

        return raw;
    }

    private static RawShaderData ExtractRawShaderData(Shader shader)
    {
        var data = new RawShaderData
        {
            MainTextureProperty = MaterialPbrApproximationResolver.GetDeclaredMainTexture(shader),
            Name = !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name)
                ? shader.m_ParsedForm!.m_Name.Trim()
                : (shader.m_Name ?? string.Empty).Trim()
        };

        var parsedSubShaders = shader.m_ParsedForm?.m_SubShaders;
        if (parsedSubShaders is { Length: > 0 })
        {
            SerializedSubShader? activeSub = null;
            for (int si = 0; si < parsedSubShaders.Length; si++)
            {
                var candidate = parsedSubShaders[si];
                if (candidate?.m_Passes == null) continue;
                for (int pi = 0; pi < candidate.m_Passes.Length; pi++)
                {
                    var pass = candidate.m_Passes[pi];
                    if (pass != null && pass.m_Type == PassType.Normal && !Scene3DSceneBuilder.IsAuxiliaryShaderPass(pass))
                    {
                        activeSub = candidate;
                        break;
                    }
                }
                if (activeSub != null) break;
            }
            activeSub ??= parsedSubShaders.FirstOrDefault(static s => s != null);

            if (activeSub != null)
            {
                if (activeSub.m_Tags?.tags != null)
                {
                    for (int ti = 0; ti < activeSub.m_Tags.tags.Length; ti++)
                    {
                        var kv = activeSub.m_Tags.tags[ti];
                        if (string.Equals(kv.Key, "RenderType", StringComparison.OrdinalIgnoreCase))
                        {
                            if (string.Equals(kv.Value, "TransparentCutout", StringComparison.OrdinalIgnoreCase))
                                data.HasCutoutTag = true;
                            else if (string.Equals(kv.Value, "Transparent", StringComparison.OrdinalIgnoreCase))
                                data.HasTransparentTag = true;
                        }
                        else if (string.Equals(kv.Key, "Queue", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                        {
                            if (kv.Value.Contains("AlphaTest", StringComparison.OrdinalIgnoreCase))
                                data.HasCutoutTag = true;
                            else if (kv.Value.Contains("Transparent", StringComparison.OrdinalIgnoreCase)
                                || kv.Value.Contains("Overlay", StringComparison.OrdinalIgnoreCase))
                                data.HasTransparentTag = true;
                        }
                    }
                }

                if (activeSub.m_Passes != null)
                {
                    for (int pi = 0; pi < activeSub.m_Passes.Length; pi++)
                    {
                        var pass = activeSub.m_Passes[pi];
                        if (pass == null || pass.m_Type != PassType.Normal || Scene3DSceneBuilder.IsAuxiliaryShaderPass(pass)) continue;
                        var state = pass.m_State;
                        if (state == null) continue;
                        var rt0 = state.rtBlend is { Length: > 0 } ? state.rtBlend[0] : null;
                        bool hasDynamicProp = rt0?.colMask is { name.Length: > 0 }
                            || rt0?.srcBlend is { name.Length: > 0 }
                            || rt0?.destBlend is { name.Length: > 0 }
                            || rt0?.blendOp is { name.Length: > 0 }
                            || state.culling is { name.Length: > 0 };
                        if (hasDynamicProp)
                        {
                            (data.DynamicPassStates ??= []).Add(new RawPassStateSpec(
                                rt0?.colMask,
                                rt0?.srcBlend,
                                rt0?.destBlend,
                                rt0?.blendOp,
                                state.culling));
                            continue;
                        }

                        bool writesColor = true;
                        if (rt0?.colMask != null && rt0.colMask.val <= 0.5f)
                        {
                            writesColor = false;
                        }
                        if (writesColor && rt0?.destBlend != null && rt0.destBlend.val >= 0.5f)
                        {
                            float srcVal = rt0.srcBlend != null ? rt0.srcBlend.val : 5f;
                            float dstVal = rt0.destBlend.val;
                            data.ForwardPassIsBlend = true;
                            if (MathF.Abs(dstVal - 1f) < 0.25f && (MathF.Abs(srcVal - 1f) < 0.25f || MathF.Abs(srcVal - 5f) < 0.25f))
                            {
                                data.ForwardPassIsAdditive = true;
                            }
                        }
                        if (writesColor && state.culling != null && state.culling.val <= 0.5f)
                        {
                            data.HasCullOff = true;
                        }
                    }
                }
            }
        }

        return data;
    }

    private static Scene3DResolvedSurface? ResolveSurfaceFromRawMaterialChain(
        AssetRefKey rootKey,
        Dictionary<AssetRefKey, RawMaterialData> rawMaterials,
        Dictionary<AssetRefKey, RawShaderData> rawShaders,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha,
        SQLiteProjectIndexCache? sqliteCache,
        string? cacheFolder,
        string? cacheSignature)
    {
        var chain = new List<RawMaterialData>(4);
        var visited = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
        var cursorKey = rootKey;
        while (cursorKey.IsValid && visited.Add(cursorKey))
        {
            if (!rawMaterials.TryGetValue(cursorKey, out var node)) break;
            chain.Add(node);
            cursorKey = node.ParentRef;
        }

        if (chain.Count == 0) return null;

        var rootRaw = chain[0];
        var colors = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
        var floats = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var ints = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var texEnvs = new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase);
        var mergedSlotInfo = new Dictionary<string, (string TextureAssetId, System.Numerics.Vector4 UvScaleOffset)>(StringComparer.OrdinalIgnoreCase);
        var textureMetaByAssetId = new Dictionary<string, (TextureFormat Format, string Name, MaterialSamplerSettings Sampler)>(StringComparer.Ordinal);
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalidKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int renderQueue = 0;
        bool hasRenderQueue = false;
        bool shaderHasCutoutTag = false;
        bool shaderHasTransparentTag = false;
        bool shaderForwardPassIsBlend = false;
        bool shaderForwardPassIsAdditive = false;
        bool shaderHasCullOff = false;
        bool preserveAlphaHint = false;
        bool hasToonProps = false;
        string resolvedShaderName = string.Empty;
        string? mainTextureProperty = null;

        RawShaderData? resolvedRawShader = null;

        for (int m = 0; m < chain.Count; m++)
        {
            var node = chain[m];
            if (node.HasCutoutKeyword || node.HasCutoutFloat) shaderHasCutoutTag = true;
            if (node.PreserveAlphaHint) preserveAlphaHint = true;

            if (!hasRenderQueue && node.CustomRenderQueue >= 0)
            {
                renderQueue = node.CustomRenderQueue;
                hasRenderQueue = true;
            }

            if (string.IsNullOrEmpty(resolvedShaderName) && node.ShaderRef.IsValid)
            {
                if (rawShaders.TryGetValue(node.ShaderRef, out var sh))
                {
                    resolvedRawShader = sh;
                    resolvedShaderName = sh.Name;
                    mainTextureProperty ??= sh.MainTextureProperty;
                    if (sh.HasCutoutTag) shaderHasCutoutTag = true;
                    if (sh.HasTransparentTag) shaderHasTransparentTag = true;
                    if (sh.ForwardPassIsBlend) shaderForwardPassIsBlend = true;
                    if (sh.ForwardPassIsAdditive) shaderForwardPassIsAdditive = true;
                    if (sh.HasCullOff) shaderHasCullOff = true;
                }
            }

            if (node.TextureMetaByAssetId != null)
            {
                foreach (var kv in node.TextureMetaByAssetId)
                {
                    textureMetaByAssetId.TryAdd(kv.Key, kv.Value);
                }
            }

            for (int i = 0; i < node.Colors.Length; i++)
            {
                var ck = node.Colors[i].Key;
                if (!string.IsNullOrWhiteSpace(ck))
                {
                    colors.TryAdd(ck, node.Colors[i].Value);
                    if (ck.Equals("_1st_ShadeColor", StringComparison.OrdinalIgnoreCase)
                        || ck.Equals("_2nd_ShadeColor", StringComparison.OrdinalIgnoreCase)
                        || ck.Equals("_ShadeColor", StringComparison.OrdinalIgnoreCase))
                    {
                        hasToonProps = true;
                    }
                }
            }
            for (int i = 0; i < node.Floats.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(node.Floats[i].Key)) floats.TryAdd(node.Floats[i].Key, node.Floats[i].Value);
            }
            for (int i = 0; i < node.Ints.Length; i++)
            {
                var ik = node.Ints[i].Key;
                if (!string.IsNullOrWhiteSpace(ik))
                {
                    ints.TryAdd(ik, node.Ints[i].Value);
                    floats.TryAdd(ik, node.Ints[i].Value);
                }
            }
            for (int i = 0; i < node.TexEnvs.Count; i++)
            {
                var te = node.TexEnvs[i];
                if (string.IsNullOrWhiteSpace(te.SlotName)) continue;
                if (te.SlotName.Equals("_1st_ShadeMap", StringComparison.OrdinalIgnoreCase)
                    || te.SlotName.Equals("_ShadeTexture", StringComparison.OrdinalIgnoreCase)
                    || te.SlotName.Equals("_ToonRamp", StringComparison.OrdinalIgnoreCase)
                    || te.SlotName.Equals("_RampTex", StringComparison.OrdinalIgnoreCase)
                    || te.SlotName.Equals("_ShadowRampTex", StringComparison.OrdinalIgnoreCase))
                {
                    hasToonProps = true;
                }
                if (!texEnvs.TryGetValue(te.SlotName, out var existingEnv))
                {
                    texEnvs[te.SlotName] = te.TexEnv;
                    mergedSlotInfo[te.SlotName] = (te.TextureAssetId, te.UvScaleOffset);
                }
                else if (existingEnv.m_Texture == null || existingEnv.m_Texture.IsNull)
                {
                    var mergedEnv = MaterialPbrApproximationResolver.MergeTexEnvWithAncestor(existingEnv, te.TexEnv);
                    texEnvs[te.SlotName] = mergedEnv;
                    if (mergedSlotInfo.TryGetValue(te.SlotName, out var existingSlot)
                        && string.IsNullOrWhiteSpace(existingSlot.TextureAssetId)
                        && !string.IsNullOrWhiteSpace(te.TextureAssetId))
                    {
                        mergedSlotInfo[te.SlotName] = (te.TextureAssetId, Scene3DSceneBuilder.ExtractUvScaleOffset(mergedEnv));
                    }
                }
            }
            for (int i = 0; i < node.InvalidKeywords.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(node.InvalidKeywords[i]))
                {
                    invalidKeywords.Add(node.InvalidKeywords[i]);
                }
            }
            for (int i = 0; i < node.ValidKeywords.Length; i++)
            {
                var kw = node.ValidKeywords[i];
                if (!string.IsNullOrWhiteSpace(kw) && !invalidKeywords.Contains(kw))
                {
                    keywords.Add(kw);
                }
            }
            for (int i = 0; i < node.StringTags.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(node.StringTags[i].Key)) tags.TryAdd(node.StringTags[i].Key, node.StringTags[i].Value ?? string.Empty);
            }
        }

        if (!string.IsNullOrWhiteSpace(mainTextureProperty) && !texEnvs.ContainsKey("_MainTex") && texEnvs.TryGetValue(mainTextureProperty, out var declaredEnv))
        {
            texEnvs["_MainTex"] = declaredEnv;
            if (mergedSlotInfo.TryGetValue(mainTextureProperty, out var declaredSlot))
            {
                mergedSlotInfo["_MainTex"] = declaredSlot;
            }
        }

        if (resolvedRawShader?.DynamicPassStates is { Count: > 0 } dynamicStates)
        {
            for (int di = 0; di < dynamicStates.Count; di++)
            {
                var spec = dynamicStates[di];
                bool writesColor = true;
                if (Scene3DSceneBuilder.TryResolveShaderStateFloat(spec.ColMask, floats, out float colMaskVal) && colMaskVal <= 0.5f)
                {
                    writesColor = false;
                }
                if (writesColor && Scene3DSceneBuilder.TryResolveShaderStateFloat(spec.DestBlend, floats, out float dstVal) && dstVal >= 0.5f)
                {
                    float srcVal = Scene3DSceneBuilder.TryResolveShaderStateFloat(spec.SrcBlend, floats, out float parsedSrc) ? parsedSrc : 5f;
                    float blendOpVal = Scene3DSceneBuilder.TryResolveShaderStateFloat(spec.BlendOp, floats, out float parsedOp) ? parsedOp : 0f;
                    if (blendOpVal >= 0f)
                    {
                        shaderForwardPassIsBlend = true;
                    }
                    if (MathF.Abs(blendOpVal) < 0.25f
                        && MathF.Abs(dstVal - 1f) < 0.25f
                        && (MathF.Abs(srcVal - 1f) < 0.25f || MathF.Abs(srcVal - 5f) < 0.25f))
                    {
                        shaderForwardPassIsAdditive = true;
                    }
                }
                if (writesColor && Scene3DSceneBuilder.TryResolveShaderStateFloat(spec.Culling, floats, out float cullVal) && cullVal <= 0.5f)
                {
                    shaderHasCullOff = true;
                }
            }
        }

        var reconstructed = UnifiedMaterialReconstructor.ReconstructFromMergedProperties(
            materialName: rootRaw.Name,
            shaderName: resolvedShaderName,
            colors: colors,
            floats: floats,
            ints: ints,
            texEnvs: texEnvs,
            keywords: keywords,
            tags: tags,
            renderQueue: hasRenderQueue ? renderQueue : -1,
            unityVersion: rootRaw.UnityVersion,
            sourceFile: rootKey.FileName,
            pathId: rootKey.PathId);
        reconstructed = reconstructed with
        {
            InvalidKeywords = invalidKeywords.ToArray(),
            ModifiedSerializedProperties = rootRaw.ModifiedSerializedProperties,
            ModifiedSerializedPropertiesMask = rootRaw.ModifiedSerializedPropertiesMask,
            LockedProperties = rootRaw.LockedProperties,
            BuildTextureStacks = rootRaw.BuildTextureStacks,
            VariantChainLength = chain.Count
        };
        var pbr = reconstructed.ToPbrSurface();

        if (pbr.HdrpLit is { MainLayerInfluence: true } layered)
        {
            for (int i = 0; i < layered.Layers.Length; i++)
            {
                if (!mergedSlotInfo.TryGetValue("_BaseColorMap" + i, out var slot)) continue;
                foreach (var node in chain)
                {
                    if (node.LayerColorMips != null && node.LayerColorMips.TryGetValue(slot.TextureAssetId, out int level))
                    {
                        layered.Layers[i] = layered.Layers[i] with { ColorMipLevel = level };
                        break;
                    }
                }
            }
        }

        string texAssetId = string.Empty;
        System.Numerics.Vector4? baseUvOverride = null;

        bool TryPickSlot(string slotName)
        {
            if (mergedSlotInfo.TryGetValue(slotName, out var mergedSlot)
                && !string.IsNullOrWhiteSpace(mergedSlot.TextureAssetId))
            {
                texAssetId = mergedSlot.TextureAssetId;
                baseUvOverride = mergedSlot.UvScaleOffset;
                return true;
            }
            return false;
        }

        if (!string.IsNullOrWhiteSpace(pbr.BaseColorSlot?.PropertyName))
        {
            TryPickSlot(pbr.BaseColorSlot!.PropertyName);
        }
        if (string.IsNullOrEmpty(texAssetId))
        {
            foreach (var preferredSlot in MaterialPreviewBuilder.PreferredTextureSlots)
            {
                if (TryPickSlot(preferredSlot)) break;
            }
        }
        if (string.IsNullOrEmpty(texAssetId))
        {
            foreach (var customSlot in Scene3DSceneBuilder.CustomDiffuseTextureSlotOrder)
            {
                if (TryPickSlot(customSlot)) break;
            }
        }
        if (string.IsNullOrEmpty(texAssetId))
        {
            for (int m = 0; m < chain.Count && string.IsNullOrEmpty(texAssetId); m++)
            {
                var envs = chain[m].TexEnvs;
                for (int i = 0; i < envs.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(envs[i].SlotName)
                        || MaterialPreviewBuilder.IsNonDiffuseTextureSlot(envs[i].SlotName)
                        || string.IsNullOrWhiteSpace(envs[i].TextureAssetId))
                    {
                        continue;
                    }
                    if (TryPickSlot(envs[i].SlotName)) break;
                }
            }
        }
        if (string.IsNullOrEmpty(texAssetId)
            && !reconstructed.IsUnlit
            && (Scene3DSceneBuilder.InferIsToon(pbr, rootRaw.Name, reconstructed.ShaderName) || hasToonProps))
        {
            foreach (var shadeSlot in new[] { "_1st_ShadeMap", "_ShadeTexture", "_ShadeMap" })
            {
                if (TryPickSlot(shadeSlot)) break;
            }
        }
        if (string.IsNullOrEmpty(texAssetId)
            && sqliteCache != null
            && !string.IsNullOrWhiteSpace(cacheFolder)
            && !string.IsNullOrWhiteSpace(cacheSignature))
        {
            for (int m = 0; m < chain.Count && string.IsNullOrEmpty(texAssetId); m++)
            {
                var uid = chain[m].UniqueId;
                if (string.IsNullOrWhiteSpace(uid)) continue;
                var cachedMat = sqliteCache.LoadMaterialCacheEntry(cacheFolder, cacheSignature, uid);
                if (cachedMat != null
                    && !string.IsNullOrWhiteSpace(cachedMat.MainTextureAssetId)
                    && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(cachedMat.MainTextureSlotName))
                {
                    texAssetId = cachedMat.MainTextureAssetId;
                    break;
                }
                var texIds = sqliteCache.LoadMaterialTextureAssetIds(cacheFolder, cacheSignature, uid, slotName: null);
                if (texIds.Count > 0)
                {
                    texAssetId = texIds[0];
                    break;
                }
            }
        }

        (string AssetId, System.Numerics.Vector4? UvSt) FindSecondarySlotInfo(string? slotName)
        {
            if (string.IsNullOrWhiteSpace(slotName)) return (string.Empty, null);
            if (mergedSlotInfo.TryGetValue(slotName, out var mergedSlot)
                && !string.IsNullOrWhiteSpace(mergedSlot.TextureAssetId))
            {
                return (mergedSlot.TextureAssetId, mergedSlot.UvScaleOffset);
            }
            for (int m = 0; m < chain.Count; m++)
            {
                var envs = chain[m].TexEnvs;
                for (int i = 0; i < envs.Count; i++)
                {
                    if (string.Equals(envs[i].SlotName, slotName, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(envs[i].TextureAssetId))
                    {
                        return (envs[i].TextureAssetId, envs[i].UvScaleOffset);
                    }
                }
            }
            return (string.Empty, null);
        }

        (string AssetId, System.Numerics.Vector4? UvSt) FindFirstSecondaryInfo(string[] slotNames)
        {
            for (int s = 0; s < slotNames.Length; s++)
            {
                var found = FindSecondarySlotInfo(slotNames[s]);
                if (!string.IsNullOrEmpty(found.AssetId)) return found;
            }
            return (string.Empty, null);
        }

        var (normalTexAssetId, normalUvOverride) = FindSecondarySlotInfo(pbr.NormalSlot?.PropertyName);
        if (string.IsNullOrEmpty(normalTexAssetId))
        {
            (normalTexAssetId, normalUvOverride) = FindFirstSecondaryInfo(SceneMaterialResolver.PrimaryNormalTextureSlotOrder);
        }

        string maskTexAssetId = string.Empty;
        System.Numerics.Vector4? maskUvOverride = null;
        int maskPackingKind = 0;
        PackedChannelLayout? maskLayout = null;
        if (!string.IsNullOrWhiteSpace(pbr.MetallicRoughnessOrMaskSlot?.PropertyName))
        {
            (maskTexAssetId, maskUvOverride) = FindSecondarySlotInfo(pbr.MetallicRoughnessOrMaskSlot!.PropertyName);
            if (!string.IsNullOrEmpty(maskTexAssetId))
            {
                maskLayout = reconstructed.GetTextureBinding("MetallicRoughness")?.PackedLayout
                    ?? reconstructed.GetTextureBinding("MaskMap")?.PackedLayout
                    ?? reconstructed.GetTextureBinding("Specular")?.PackedLayout;
                maskPackingKind = SceneMaterialResolver.MapMaskPackingKind(reconstructed.MaskPacking, pbr.MetallicRoughnessOrMaskSlot!.PropertyName, maskLayout);
            }
        }
        if (string.IsNullOrEmpty(maskTexAssetId))
        {
            (string[] Slots, int Kind)[] orderedPackings =
            [
                (Scene3DSceneBuilder.HdrpMaskTextureSlotOrder, 2),
                (SceneMaterialResolver.MraoMaskTextureSlotOrder, 8),
                (SceneMaterialResolver.RmaMaskTextureSlotOrder, 7),
                (SceneMaterialResolver.OrmMaskTextureSlotOrder, 5),
                (Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder, 3),
                (SceneMaterialResolver.SpecGlossMaskTextureSlotOrder, 6),
                (Scene3DSceneBuilder.UnityMetallicGlossSlotOrder, 1)
            ];
            for (int p = 0; p < orderedPackings.Length && string.IsNullOrEmpty(maskTexAssetId); p++)
            {
                var slots = orderedPackings[p].Slots;
                for (int s = 0; s < slots.Length; s++)
                {
                    var found = FindSecondarySlotInfo(slots[s]);
                    if (!string.IsNullOrEmpty(found.AssetId))
                    {
                        (maskTexAssetId, maskUvOverride) = found;
                        var matchedFormat = textureMetaByAssetId.TryGetValue(maskTexAssetId, out var maskMeta)
                            ? maskMeta.Format
                            : (TextureFormat?)null;
                        maskLayout = PackedChannelMapResolver.Resolve(
                            reconstructed.UnityVersion,
                            reconstructed.Pipeline,
                            reconstructed.ShaderName,
                            reconstructed.ValidKeywords,
                            floats,
                            slots[s],
                            matchedFormat);
                        maskPackingKind = SceneMaterialResolver.MapMaskPackingKind(reconstructed.MaskPacking, slots[s], maskLayout);
                        if (maskPackingKind == 0)
                        {
                            maskPackingKind = orderedPackings[p].Kind;
                        }
                        break;
                    }
                }
            }
        }
        if (string.IsNullOrEmpty(maskTexAssetId))
        {
            (maskTexAssetId, maskUvOverride) = FindSecondarySlotInfo(pbr.OcclusionSlot?.PropertyName);
            if (string.IsNullOrEmpty(maskTexAssetId))
            {
                (maskTexAssetId, maskUvOverride) = FindFirstSecondaryInfo(Scene3DSceneBuilder.OcclusionTextureSlotOrder);
            }
            if (!string.IsNullOrEmpty(maskTexAssetId))
            {
                maskLayout = reconstructed.GetTextureBinding("Occlusion")?.PackedLayout;
                maskPackingKind = 4;
            }
        }

        var (emissionTexAssetId, emissionUvOverride) = FindSecondarySlotInfo(pbr.EmissionSlot?.PropertyName);
        if (string.IsNullOrEmpty(emissionTexAssetId))
        {
            (emissionTexAssetId, emissionUvOverride) = FindFirstSecondaryInfo(Scene3DSceneBuilder.EmissionTextureSlotOrder);
        }

        var (detailAlbedoTexAssetId, detailAlbedoUv) = FindSecondarySlotInfo(reconstructed.GetTextureBinding("DetailAlbedo")?.PropertyName);
        if (string.IsNullOrEmpty(detailAlbedoTexAssetId))
        {
            (detailAlbedoTexAssetId, detailAlbedoUv) = FindFirstSecondaryInfo(SceneMaterialResolver.DetailAlbedoTextureSlotOrder);
        }
        var (detailNormalTexAssetId, detailNormalUv) = FindSecondarySlotInfo(reconstructed.GetTextureBinding("DetailNormal")?.PropertyName);
        if (string.IsNullOrEmpty(detailNormalTexAssetId))
        {
            (detailNormalTexAssetId, detailNormalUv) = FindFirstSecondaryInfo(SceneMaterialResolver.DetailNormalTextureSlotOrder);
        }
        var (heightTexAssetId, heightUvOverride) = FindSecondarySlotInfo(reconstructed.GetTextureBinding("Height")?.PropertyName);
        if (string.IsNullOrEmpty(heightTexAssetId))
        {
            (heightTexAssetId, heightUvOverride) = FindFirstSecondaryInfo(SceneMaterialResolver.HeightTextureSlotOrder);
        }

        var effectiveShaderName = string.IsNullOrWhiteSpace(resolvedShaderName) ? reconstructed.ShaderName : resolvedShaderName;
        bool preserveAlpha = preserveAlphaHint
            || shouldPreserveMaterialTextureAlpha(null, effectiveShaderName);

        var surface = SceneMaterialResolver.BuildResolvedSurfaceFromReconstructed(
            rootMat: null,
            reconstructed: reconstructed,
            pbr: pbr,
            materialName: rootRaw.Name,
            materialSourceFileName: rootKey.FileName,
            materialPathId: rootKey.PathId,
            materialAssetId: rootRaw.UniqueId,
            baseTexAssetId: texAssetId,
            normalTexAssetId: normalTexAssetId,
            maskTexAssetId: maskTexAssetId,
            maskPackingKind: maskPackingKind,
            maskPackedLayoutOverride: maskLayout,
            emissionTexAssetId: emissionTexAssetId,
            detailAlbedoTexAssetId: detailAlbedoTexAssetId,
            detailNormalTexAssetId: detailNormalTexAssetId,
            heightTexAssetId: heightTexAssetId,
            preserveAlpha: preserveAlpha,
            shaderHasCutoutTag: shaderHasCutoutTag,
            shaderHasTransparentTag: shaderHasTransparentTag,
            shaderForwardPassIsBlend: shaderForwardPassIsBlend,
            shaderForwardPassIsAdditive: shaderForwardPassIsAdditive,
            shaderCullOff: shaderHasCullOff,
            floatMap: floats,
            colorMap: colors,
            keywordSet: keywords,
            textureSlotNames: texEnvs.Keys,
            hasToonProps: hasToonProps,
            baseUvOverride: baseUvOverride,
            normalUvOverride: normalUvOverride,
            maskUvOverride: maskUvOverride,
            emissionUvOverride: emissionUvOverride,
            detailUvOverride: detailAlbedoUv ?? detailNormalUv,
            heightUvOverride: heightUvOverride,
            hdrpLitOverride: pbr.HdrpLit?.ResolveMaps(map => map with { AssetId = FindSecondarySlotInfo(map.Property).AssetId }));

        MaterialSamplerSettings? LookupSampler(string assetId, MaterialSamplerSettings? fallback) =>
            !string.IsNullOrEmpty(assetId) && textureMetaByAssetId.TryGetValue(assetId, out var meta) && meta.Sampler.HasExplicitSettings
                ? meta.Sampler
                : fallback;
        NormalMapDescriptor? LookupNormal(string assetId, string? propName, float scale, NormalMapDescriptor? existing) =>
            !string.IsNullOrEmpty(assetId) && textureMetaByAssetId.TryGetValue(assetId, out var meta)
                ? NormalMapReconstruction.Classify(meta.Format, meta.Name, propName, effectiveShaderName, keywords, normalScale: scale, explicitOrientation: existing?.VerticalOrientation)
                : existing;

        var resolved = surface with
        {
            BaseSampler = LookupSampler(texAssetId, surface.BaseSampler),
            NormalSampler = LookupSampler(normalTexAssetId, surface.NormalSampler),
            MaskSampler = LookupSampler(maskTexAssetId, surface.MaskSampler),
            EmissionSampler = LookupSampler(emissionTexAssetId, surface.EmissionSampler),
            DetailAlbedoSampler = LookupSampler(detailAlbedoTexAssetId, surface.DetailAlbedoSampler),
            DetailNormalSampler = LookupSampler(detailNormalTexAssetId, surface.DetailNormalSampler),
            HeightSampler = LookupSampler(heightTexAssetId, surface.HeightSampler),
            NormalMapDescriptor = LookupNormal(normalTexAssetId, reconstructed.GetTextureBinding("Normal")?.PropertyName, surface.NormalScale, surface.NormalMapDescriptor),
            DetailNormalMapDescriptor = LookupNormal(detailNormalTexAssetId, reconstructed.GetTextureBinding("DetailNormal")?.PropertyName, surface.DetailNormalScale, surface.DetailNormalMapDescriptor)
        };
        if ((rootRaw.LightmapFlags & 4u) != 0
            && string.IsNullOrEmpty(emissionTexAssetId)
            && !Scene3DSceneBuilder.HasExplicitEmissionKeyword(keywords))
        {
            resolved = resolved with { EmissionColor = System.Numerics.Vector3.Zero };
        }
        return resolved;
    }

    internal static Scene3DResolvedSurface? TryResolveSurfaceFromSqliteMaterialCache(
        AssetRefKey key,
        AssetsManager mainAssetsManager,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha,
        SQLiteProjectIndexCache? sqliteCache,
        string? cacheFolder,
        string? cacheSignature,
        string? sceneSourcePath = null)
    {
        if (sqliteCache == null || string.IsNullOrWhiteSpace(cacheFolder) || string.IsNullOrWhiteSpace(cacheSignature))
        {
            return null;
        }

        string normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(key.FileName);
        string effectiveFileName = !string.IsNullOrWhiteSpace(normalizedFileName) ? normalizedFileName : key.FileName;
        string? lookupSourcePath = key.OriginalPath ?? sceneSourcePath;
        string? lookupId = null;
        if (key.OriginalPath != null)
        {
            lookupId = AssetHandle.BuildUniqueID(effectiveFileName, key.OriginalPath, key.PathId);
        }
        else if (mainAssetsManager.TryFindIndexedAssetForReference(lookupSourcePath, null, effectiveFileName, key.PathId, out _, out _, out var indexedUid, out var indexedOrigin))
        {
            lookupId = indexedUid;
            if (!string.IsNullOrWhiteSpace(indexedOrigin.SerializedFileName))
            {
                effectiveFileName = indexedOrigin.SerializedFileName;
            }
        }
        if (string.IsNullOrWhiteSpace(lookupId)
            && !string.Equals(effectiveFileName, key.FileName, StringComparison.OrdinalIgnoreCase)
            && mainAssetsManager.TryFindIndexedAssetForReference(
                lookupSourcePath,
                key.FileName.AsSpan().IndexOfAny('/', '\\') >= 0 ? key.FileName : null,
                key.FileName,
                key.PathId,
                out _,
                out _,
                out var rawIndexedUid,
                out var rawIndexedOrigin))
        {
            lookupId = rawIndexedUid;
            if (!string.IsNullOrWhiteSpace(rawIndexedOrigin.SerializedFileName))
            {
                effectiveFileName = rawIndexedOrigin.SerializedFileName;
            }
        }
        if (string.IsNullOrWhiteSpace(lookupId))
        {
            lookupId = $"{effectiveFileName}#{key.PathId}";
        }

        return ResolveSurfaceFromSqliteMaterialCacheById(
            lookupId,
            effectiveFileName,
            key.PathId,
            shouldPreserveMaterialTextureAlpha,
            sqliteCache,
            cacheFolder,
            cacheSignature);
    }

    internal static Scene3DResolvedSurface? ResolveSurfaceFromSqliteMaterialCacheById(
        string materialAssetId,
        string materialSourceFileName,
        long materialPathId,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha,
        SQLiteProjectIndexCache? sqliteCache,
        string? cacheFolder,
        string? cacheSignature)
    {
        if (sqliteCache == null
            || string.IsNullOrWhiteSpace(cacheFolder)
            || string.IsNullOrWhiteSpace(cacheSignature)
            || string.IsNullOrWhiteSpace(materialAssetId))
        {
            return null;
        }

        string effectiveSourceFileName = AssetIndexArena.NormalizeSerializedFileName(materialSourceFileName);
        if (string.IsNullOrWhiteSpace(effectiveSourceFileName))
        {
            effectiveSourceFileName = materialSourceFileName ?? string.Empty;
        }

        string? lookupId = materialAssetId;
        var visitedIds = new HashSet<string>(StringComparer.Ordinal);
        bool foundAnyEntry = false;
        string materialName = string.Empty;
        string shaderName = string.Empty;
        bool hasFiniteColor = false;
        float baseR = 1f;
        float baseG = 1f;
        float baseB = 1f;
        float baseA = 1f;
        string diffuseTexAssetId = string.Empty;
        var uvScaleOffset = new System.Numerics.Vector4(1f, 1f, 0f, 0f);
        string normalTexId = string.Empty;
        string maskTexId = string.Empty;
        string maskSlotName = string.Empty;
        int maskKind = 0;
        string emissionTexId = string.Empty;
        string detailAlbedoTexId = string.Empty;
        string detailNormalTexId = string.Empty;
        string heightTexId = string.Empty;
        var normalUv = new System.Numerics.Vector4(1f, 1f, 0f, 0f);
        var maskUv = new System.Numerics.Vector4(1f, 1f, 0f, 0f);
        var emissionUv = new System.Numerics.Vector4(1f, 1f, 0f, 0f);
        var detailUv = new System.Numerics.Vector4(1f, 1f, 0f, 0f);
        var heightUv = new System.Numerics.Vector4(1f, 1f, 0f, 0f);

        while (!string.IsNullOrWhiteSpace(lookupId) && visitedIds.Add(lookupId))
        {
            var cachedMat = sqliteCache.LoadMaterialCacheEntry(cacheFolder, cacheSignature, lookupId);
            if (cachedMat == null)
            {
                break;
            }

            foundAnyEntry = true;
            if (string.IsNullOrWhiteSpace(materialName) && !string.IsNullOrWhiteSpace(cachedMat.MaterialName))
            {
                materialName = cachedMat.MaterialName.Trim();
            }
            if (string.IsNullOrWhiteSpace(shaderName) && !string.IsNullOrWhiteSpace(cachedMat.ShaderName))
            {
                shaderName = cachedMat.ShaderName.Trim();
            }
            if (!hasFiniteColor
                && float.IsFinite(cachedMat.BaseColorR)
                && float.IsFinite(cachedMat.BaseColorG)
                && float.IsFinite(cachedMat.BaseColorB)
                && float.IsFinite(cachedMat.BaseColorA))
            {
                baseR = cachedMat.BaseColorR;
                baseG = cachedMat.BaseColorG;
                baseB = cachedMat.BaseColorB;
                baseA = cachedMat.BaseColorA;
                hasFiniteColor = true;
            }

            var slots = sqliteCache.LoadMaterialTextureSlots(cacheFolder, cacheSignature, lookupId);
            if (string.IsNullOrEmpty(diffuseTexAssetId)
                && !string.IsNullOrWhiteSpace(cachedMat.MainTextureAssetId)
                && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(cachedMat.MainTextureSlotName))
            {
                diffuseTexAssetId = cachedMat.MainTextureAssetId;
                for (int s = 0; s < slots.Count; s++)
                {
                    var sl = slots[s];
                    if (string.Equals(sl.SlotName, cachedMat.MainTextureSlotName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(sl.TextureAssetId, cachedMat.MainTextureAssetId, StringComparison.Ordinal))
                    {
                        float sx = float.IsFinite(sl.ScaleX) && MathF.Abs(sl.ScaleX) > 1e-5f ? sl.ScaleX : 1f;
                        float sy = float.IsFinite(sl.ScaleY) && MathF.Abs(sl.ScaleY) > 1e-5f ? sl.ScaleY : 1f;
                        float ox = float.IsFinite(sl.OffsetX) ? sl.OffsetX : 0f;
                        float oy = float.IsFinite(sl.OffsetY) ? sl.OffsetY : 0f;
                        uvScaleOffset = new System.Numerics.Vector4(sx, sy, ox, oy);
                        break;
                    }
                }
            }

            for (int s = 0; s < slots.Count; s++)
            {
                var sl = slots[s];
                if (string.IsNullOrWhiteSpace(sl.SlotName) || string.IsNullOrWhiteSpace(sl.TextureAssetId)) continue;
                var slUv = new System.Numerics.Vector4(
                    float.IsFinite(sl.ScaleX) && MathF.Abs(sl.ScaleX) > 1e-5f ? sl.ScaleX : 1f,
                    float.IsFinite(sl.ScaleY) && MathF.Abs(sl.ScaleY) > 1e-5f ? sl.ScaleY : 1f,
                    float.IsFinite(sl.OffsetX) ? sl.OffsetX : 0f,
                    float.IsFinite(sl.OffsetY) ? sl.OffsetY : 0f);
                if (string.IsNullOrEmpty(detailNormalTexId) && SceneMaterialResolver.DetailNormalTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    detailNormalTexId = sl.TextureAssetId;
                    detailUv = slUv;
                }
                else if (string.IsNullOrEmpty(detailAlbedoTexId) && SceneMaterialResolver.DetailAlbedoTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    detailAlbedoTexId = sl.TextureAssetId;
                    detailUv = slUv;
                }
                else if (string.IsNullOrEmpty(heightTexId) && SceneMaterialResolver.HeightTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    heightTexId = sl.TextureAssetId;
                    heightUv = slUv;
                }
                else if (string.IsNullOrEmpty(normalTexId) && SceneMaterialResolver.PrimaryNormalTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    normalTexId = sl.TextureAssetId;
                    normalUv = slUv;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.HdrpMaskTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskSlotName = sl.SlotName;
                    maskKind = 2;
                    maskUv = slUv;
                }
                else if (string.IsNullOrEmpty(maskTexId) && SceneMaterialResolver.MraoMaskTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskSlotName = sl.SlotName;
                    maskKind = 8;
                    maskUv = slUv;
                }
                else if (string.IsNullOrEmpty(maskTexId) && SceneMaterialResolver.RmaMaskTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskSlotName = sl.SlotName;
                    maskKind = 7;
                    maskUv = slUv;
                }
                else if (string.IsNullOrEmpty(maskTexId) && SceneMaterialResolver.OrmMaskTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskSlotName = sl.SlotName;
                    maskKind = 5;
                    maskUv = slUv;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskSlotName = sl.SlotName;
                    maskKind = 3;
                    maskUv = slUv;
                }
                else if (string.IsNullOrEmpty(maskTexId) && SceneMaterialResolver.SpecGlossMaskTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskSlotName = sl.SlotName;
                    maskKind = 6;
                    maskUv = slUv;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.UnityMetallicGlossSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskSlotName = sl.SlotName;
                    maskKind = 1;
                    maskUv = slUv;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.OcclusionTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskSlotName = sl.SlotName;
                    maskKind = 4;
                    maskUv = slUv;
                }
                else if (string.IsNullOrEmpty(emissionTexId) && Scene3DSceneBuilder.EmissionTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    emissionTexId = sl.TextureAssetId;
                    emissionUv = slUv;
                }
            }

            if (!string.IsNullOrEmpty(diffuseTexAssetId) && !string.IsNullOrEmpty(shaderName))
            {
                break;
            }

            lookupId = cachedMat.ParentMaterialAssetId;
        }

        if (!foundAnyEntry)
        {
            return null;
        }

        bool hasIdentity = !string.IsNullOrWhiteSpace(materialName) || !string.IsNullOrWhiteSpace(shaderName);
        bool hasSecondaryMaps = !string.IsNullOrEmpty(normalTexId)
            || !string.IsNullOrEmpty(maskTexId)
            || !string.IsNullOrEmpty(emissionTexId)
            || !string.IsNullOrEmpty(detailAlbedoTexId)
            || !string.IsNullOrEmpty(detailNormalTexId)
            || !string.IsNullOrEmpty(heightTexId);
        bool hasDiffuseTexture = !string.IsNullOrEmpty(diffuseTexAssetId);
        if (!hasIdentity && !hasDiffuseTexture && !hasSecondaryMaps && !hasFiniteColor)
        {
            return null;
        }

        var (subFamily, _) = MaterialPbrApproximationResolver.ClassifySubFamily(shaderName, materialName);
        bool isWaterMaterial = subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass
            && (MaterialPbrApproximationResolver.IsWaterName(shaderName)
                || MaterialPbrApproximationResolver.IsWaterName(materialName));

        var baseColor = new System.Numerics.Vector4(
            Math.Clamp(float.IsFinite(baseR) ? baseR : 1f, 0.05f, 1f),
            Math.Clamp(float.IsFinite(baseG) ? baseG : 1f, 0.05f, 1f),
            Math.Clamp(float.IsFinite(baseB) ? baseB : 1f, 0.05f, 1f),
            Math.Clamp(float.IsFinite(baseA) ? baseA : 1f, 0.20f, 1f));

        if (isWaterMaterial && !hasDiffuseTexture)
        {
            if (baseColor.X >= 0.96f && baseColor.Y >= 0.96f && baseColor.Z >= 0.96f && baseColor.W >= 0.99f)
            {
                baseColor = new System.Numerics.Vector4(0.18f, 0.48f, 0.62f, 0.65f);
            }
            else if (baseColor.W >= 0.99f)
            {
                baseColor = new System.Numerics.Vector4(baseColor.X, baseColor.Y, baseColor.Z, 0.65f);
            }
        }

        var syntheticPbr = new MaterialPbrSurface
        {
            SubFamily = subFamily,
            BaseColor = baseColor,
            AlphaMode = isWaterMaterial ? MaterialPbrAlphaMode.Blend : MaterialPbrAlphaMode.Opaque,
            Roughness = subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass ? 0.10f : 0.65f
        };

        var inferredAlpha = Scene3DSceneBuilder.InferSceneAlphaMode(syntheticPbr, materialName, shaderName);
        bool preserveAlpha = inferredAlpha != MaterialPbrAlphaMode.Opaque || shouldPreserveMaterialTextureAlpha(null, shaderName);
        var effectiveAlpha = preserveAlpha && inferredAlpha == MaterialPbrAlphaMode.Opaque
            ? MaterialPbrAlphaMode.Mask
            : inferredAlpha;

        bool isUnlit = !string.IsNullOrWhiteSpace(shaderName)
            && shaderName.Contains("unlit", StringComparison.OrdinalIgnoreCase);
        bool isToon = !isUnlit && Scene3DSceneBuilder.InferIsToon(syntheticPbr, materialName, shaderName);
        bool isDoubleSided = Scene3DSceneBuilder.InferIsDoubleSided(syntheticPbr, effectiveAlpha, materialName, shaderName);
        var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
            isUnlit,
            isToon,
            hasDiffuseTexture: hasDiffuseTexture,
            hasSecondaryPbrMaps: hasSecondaryMaps,
            hasMaterialOrShaderIdentity: hasIdentity || hasFiniteColor);

        var fallbackDecisions = new List<MaterialPropertyDecision>(2)
        {
            new(
                PropertyKey: "MaterialSource",
                TargetSlot: "Surface",
                Source: MaterialPropertySource.FallbackDefault,
                SourcePropertyName: materialAssetId,
                ValueSummary: "SQLite material cache fallback",
                Reason: "Material bundle unavailable; using cached base color, shader identity, and texture slots.")
        };
        if (maskKind != 0)
        {
            fallbackDecisions.Add(new MaterialPropertyDecision(
                PropertyKey: "MaskPacking",
                TargetSlot: "MaskMap",
                Source: MaterialPropertySource.InferredFromPipelineVersion,
                SourcePropertyName: maskSlotName,
                ValueSummary: $"Kind={maskKind}",
                Reason: "Inferred mask channel layout from cached slot name."));
        }

        var fallbackReconstructed = new ReconstructedMaterial
        {
            MaterialName = materialName,
            SourceFile = effectiveSourceFileName,
            PathId = materialPathId,
            ShaderName = shaderName,
            Pipeline = PackedChannelMapResolver.InferPipeline(shaderName),
            AlphaMode = effectiveAlpha,
            IsUnlit = isUnlit,
            IsDoubleSided = isDoubleSided,
            RenderQueue = -1,
            BaseColor = baseColor,
            Albedo = baseColor,
            Roughness = syntheticPbr.Roughness,
            Emission = !string.IsNullOrEmpty(emissionTexId) ? System.Numerics.Vector3.One : System.Numerics.Vector3.Zero,
            Decisions = fallbackDecisions
        };

        return new Scene3DResolvedSurface(
            BaseColor: baseColor,
            TextureAssetId: diffuseTexAssetId,
            UvScaleOffset: uvScaleOffset,
            PreserveAlpha: preserveAlpha,
            MaterialName: materialName,
            Roughness: syntheticPbr.Roughness,
            AlphaMode: (int)effectiveAlpha,
            IsUnlit: isUnlit,
            EmissionColor: !string.IsNullOrEmpty(emissionTexId) ? System.Numerics.Vector3.One : default,
            NormalTextureAssetId: normalTexId,
            MaskTextureAssetId: maskTexId,
            MaskPackingKind: maskKind,
            EmissionTextureAssetId: emissionTexId,
            IsDoubleSided: isDoubleSided,
            IsToon: isToon,
            ShadingMode: shadingMode,
            ShaderName: shaderName,
            MaterialAssetId: materialAssetId,
            MaterialSourceFileName: effectiveSourceFileName,
            MaterialPathId: materialPathId)
        {
            ReconstructedMaterial = fallbackReconstructed,
            NormalUvScaleOffset = normalUv,
            MaskUvScaleOffset = maskUv,
            EmissionUvScaleOffset = emissionUv,
            DetailUvScaleOffset = detailUv,
            HeightUvScaleOffset = heightUv,
            DetailAlbedoTextureAssetId = detailAlbedoTexId,
            DetailNormalTextureAssetId = detailNormalTexId,
            HeightTextureAssetId = heightTexId
        };
    }

    private static Dictionary<AssetRefKey, Sprite> ResolveSpritesEphemerally(
        AssetsManager mainAssetsManager,
        HashSet<AssetRefKey> spriteKeys,
        Func<string, string?> resolveDiskPathByFileName,
        CancellationToken cancellationToken,
        Scene3DEphemeralBundleScope? preopenedSceneScope = null)
    {
        var resolved = new Dictionary<AssetRefKey, Sprite>(
            spriteKeys.Count,
            AssetRefKeyComparer.Instance);
        if (spriteKeys.Count == 0)
        {
            return resolved;
        }

        string? preopenedNormPath = preopenedSceneScope != null && !string.IsNullOrWhiteSpace(preopenedSceneScope.DiskPath)
            ? NormalizeBundleDiskPath(preopenedSceneScope.DiskPath)
            : null;
        var byDiskPath = new Dictionary<string, List<AssetRefKey>>(StringComparer.OrdinalIgnoreCase);
        var noDiskKeys = new List<AssetRefKey>();
        foreach (var key in spriteKeys)
        {
            var diskPath = key.OriginalPath ?? resolveDiskPathByFileName(key.FileName);
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                if (!byDiskPath.TryGetValue(diskPath, out var keys))
                {
                    keys = new List<AssetRefKey>(4);
                    byDiskPath[diskPath] = keys;
                }
                keys.Add(key);
            }
            else
            {
                noDiskKeys.Add(key);
            }
        }

        foreach (var group in byDiskPath)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool reuseScene = preopenedSceneScope != null
                && preopenedNormPath != null
                && AreSameBundleDiskPath(NormalizeBundleDiskPath(group.Key), preopenedNormPath);
            var scope = reuseScene
                ? preopenedSceneScope
                : Scene3DEphemeralBundleReader.Open(
                    group.Key,
                    projectRoot: mainAssetsManager.ProjectRoot,
                    specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                    externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                    serializedFilesOnly: true,
                    lazyBlockDecompression: true,
                    lazyFallbackWhenPartialSkipped: true);
            if (scope == null)
            {
                continue;
            }

            try
            {
                var orderedSpriteKeys = OrderKeysByScopeOffset(scope, group.Value);
                for (int si = 0; si < orderedSpriteKeys.Count; si++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = orderedSpriteKeys[si];
                    var sprite = scope.MaterializeObject<Sprite>(
                        key.FileName,
                        key.PathId,
                        cacheInSerializedFile: false);
                    if (sprite != null)
                    {
                        resolved[key] = sprite;
                    }
                }
            }
            finally
            {
                if (!reuseScene)
                {
                    scope.Dispose();
                }
            }
        }

        foreach (var key in noDiskKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!mainAssetsManager.TryFindSerializedFile(
                    key.FileName,
                    key.OriginalPath,
                    out var serializedFile)
                || serializedFile == null)
            {
                continue;
            }

            Sprite? sprite = null;
            if (serializedFile.TryGetObject(key.PathId, out var existing)
                && existing is Sprite existingSprite)
            {
                sprite = existingSprite;
            }
            else if (serializedFile.reader != null
                && serializedFile.ObjectInfoDic != null
                && serializedFile.ObjectInfoDic.TryGetValue(key.PathId, out var info)
                && (ClassIDType)info.classID == ClassIDType.Sprite)
            {
                using var localReader = serializedFile.reader.Clone();
                sprite = AssetsManager.CreateObjectFromReader(
                    new ObjectReader(localReader, serializedFile, info)) as Sprite;
            }

            if (sprite != null)
            {
                resolved[key] = sprite;
            }
        }

        return resolved;
    }

    private static MeshMetaRecord? ExtractMeshMetaFromHeader(Mesh mesh, bool allowVertexFallback)
    {
        int subCount = mesh.m_SubMeshes is { Length: > 0 } ? mesh.m_SubMeshes.Length : 1;
        var subBounds = new (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)[subCount];
        var fullMin = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        var fullMax = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        bool anyValidAabb = false;

        if (mesh.m_SubMeshes is { Length: > 0 })
        {
            for (int s = 0; s < mesh.m_SubMeshes.Length; s++)
            {
                var sm = mesh.m_SubMeshes[s];
                if (sm?.localAABB != null)
                {
                    var c = new System.Numerics.Vector3(-sm.localAABB.m_Center.X, sm.localAABB.m_Center.Y, sm.localAABB.m_Center.Z);
                    var e = new System.Numerics.Vector3(
                        MathF.Abs(sm.localAABB.m_Extent.X),
                        MathF.Abs(sm.localAABB.m_Extent.Y),
                        MathF.Abs(sm.localAABB.m_Extent.Z));
                    if (float.IsFinite(c.X) && float.IsFinite(e.X) && e.LengthSquared() > 1e-8f)
                    {
                        var min = c - e;
                        var max = c + e;
                        subBounds[s] = (min, max);
                        Scene3DSceneBuilder.ExpandSceneBounds(min, max, ref fullMin, ref fullMax, ref anyValidAabb);
                    }
                }
            }
        }

        if (!anyValidAabb)
        {
            if (!allowVertexFallback)
            {
                return null;
            }

            mesh.EnsureProcessed();
            if (mesh.m_VertexCount <= 0 || mesh.m_Vertices is not { Length: >= 3 })
            {
                return null;
            }

            int posStride = mesh.m_Vertices.Length == mesh.m_VertexCount * 4 ? 4 : 3;
            int count = Math.Min(mesh.m_VertexCount, mesh.m_Vertices.Length / posStride);
            for (int i = 0; i < count; i++)
            {
                int po = i * posStride;
                float x = -mesh.m_Vertices[po + 0];
                float y = mesh.m_Vertices[po + 1];
                float z = mesh.m_Vertices[po + 2];
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
                var p = new System.Numerics.Vector3(x, y, z);
                Scene3DSceneBuilder.ExpandSceneBounds(p, p, ref fullMin, ref fullMax, ref anyValidAabb);
            }

            if (!anyValidAabb)
            {
                return null;
            }
        }

        // Fill any individual empty submesh AABBs with the full mesh bounds
        for (int s = 0; s < subBounds.Length; s++)
        {
            if ((subBounds[s].Max - subBounds[s].Min).LengthSquared() <= 1e-8f)
            {
                subBounds[s] = (fullMin, fullMax);
            }
        }

        return new MeshMetaRecord
        {
            Name = mesh.m_Name ?? string.Empty,
            SubMeshCount = subCount,
            SubMeshBounds = subBounds,
            FullMin = fullMin,
            FullMax = fullMax,
            HasValidFullBounds = anyValidAabb
        };
    }

    private static Scene3DPreviewSnapshot AssembleSnapshotFromResolvedRecords(
        AssetsManager mainAssetsManager,
        string sceneTitle,
        List<PendingRendererRecord> pendingRenderers,
        List<Scene3DTerrainPlacement> terrains,
        List<TerrainTileBuildMeta> terrainTileMetas,
        List<PendingTerrainColliderRecord> pendingTerrainColliders,
        Func<string, string?> resolveDiskPathByFileName,
        List<PendingPrimitiveColliderRecord> pendingPrimitiveColliders,
        List<PendingMeshColliderRecord> pendingMeshColliders,
        List<Scene3DLightInfo> collectedLights,
        List<Scene3DReflectionProbeInfo> collectedProbes,
        List<Scene3DAssetRef> collectedParticleSystems,
        List<Scene3DAssetRef> collectedTrailAndLines,
        List<Scene3DAssetRef> collectedCanvases,
        List<Scene3DAssetRef> collectedUiDocuments,
        IReadOnlyList<Scene3DLodGroupInfo>? lodGroups,
        Scene3DEnvironmentInfo? environment,
        List<Scene3DLightmapEntry> lightmaps,
        SceneSortingLayerRegistry sortingLayers,
        Dictionary<AssetRefKey, Scene3DResolvedSurface> resolvedSurfaces,
        Dictionary<AssetRefKey, MeshMetaRecord> meshMetaByKey,
        Dictionary<AssetRefKey, ColliderMeshGeometry> meshColliderGeomByKey,
        Scene3DStringPool stringPool,
        int skippedLodCount,
        int skippedAuxCount,
        int unassignedMeshRenderers,
        CancellationToken cancellationToken,
        string? sceneSourcePath = null)
    {
        var uniqueMeshes = new List<Scene3DUniqueMesh>(256);
        var uniqueMeshKeyToIndex = new Dictionary<(AssetRefKey Ref, int FirstSub, int SubCount), int>();
        var uniqueTextures = new List<Scene3DTextureRef>(128);
        var textureKeyToIndex = new Dictionary<(string AssetId, bool PreserveAlpha, bool IsNormalMap, bool IsObjectSpaceNormal), int>();
        var items = new List<Scene3DRenderItem>(pendingRenderers.Count + pendingPrimitiveColliders.Count + pendingMeshColliders.Count);
        var layerCounts = new int[32];

        System.Numerics.Vector3 sceneMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        System.Numerics.Vector3 sceneMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        bool hasBounds = false;
        int rendererCount = 0;
        int colliderCount = 0;


        int InternTexture(
            string? assetUniqueId,
            bool preserveAlpha,
            bool isNormalMap = false,
            MaterialSamplerSettings? sampler = null,
            NormalMapDescriptor? normalDescriptor = null)
        {
            if (string.IsNullOrWhiteSpace(assetUniqueId)) return -1;
            bool isObjectSpaceNormal = isNormalMap && normalDescriptor?.Space == NormalMapSpace.ObjectSpace;
            var key = (assetUniqueId!, preserveAlpha, isNormalMap, isObjectSpaceNormal);
            if (!textureKeyToIndex.TryGetValue(key, out int texIdx))
            {
                texIdx = uniqueTextures.Count;
                uniqueTextures.Add(new Scene3DTextureRef(texIdx, assetUniqueId!, preserveAlpha, isNormalMap)
                {
                    Sampler = sampler,
                    NormalDescriptor = normalDescriptor
                });
                textureKeyToIndex[key] = texIdx;
            }
            return texIdx;
        }

        var defaultSurface = new Scene3DResolvedSurface(
            BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
            TextureAssetId: string.Empty,
            UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
            PreserveAlpha: false,
            MaterialName: string.Empty,
            ShadingMode: Scene3DShadingMode.BasicFallback);
        var unresolvedFallbackMetaCache = new Dictionary<AssetRefKey, (string MaterialName, string SourceFileName, string MaterialAssetId)>(AssetRefKeyComparer.Instance);

        (string MaterialName, string SourceFileName, string MaterialAssetId) ResolveUnresolvedMaterialMetadata(AssetRefKey matRef)
        {
            if (unresolvedFallbackMetaCache.TryGetValue(matRef, out var cached))
            {
                return cached;
            }

            string normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(matRef.FileName);
            string effectiveFileName = stringPool.Intern(!string.IsNullOrWhiteSpace(normalizedFileName) ? normalizedFileName : matRef.FileName);
            string indexedMaterialName = string.Empty;
            string materialAssetId = string.Empty;

            if (matRef.OriginalPath != null)
            {
                string id = AssetHandle.BuildUniqueID(effectiveFileName, matRef.OriginalPath, matRef.PathId);
                materialAssetId = stringPool.Intern(id);
                if (mainAssetsManager.ProjectIndex.GetHandle(id) is { Type: ClassIDType.Material } material)
                    indexedMaterialName = stringPool.Intern(material.Name);
            }
            else if (mainAssetsManager.TryFindIndexedAssetForReference(
                sceneSourcePath,
                null,
                effectiveFileName,
                matRef.PathId,
                out _,
                out var indexedType,
                out var indexedUid,
                out var indexedOrigin))
            {
                if (!string.IsNullOrWhiteSpace(indexedOrigin.SerializedFileName))
                {
                    effectiveFileName = stringPool.Intern(indexedOrigin.SerializedFileName);
                }
                if (indexedType == ClassIDType.Material || indexedType == ClassIDType.UnknownType)
                {
                    var handleName = mainAssetsManager.ProjectIndex?.GetHandle(indexedUid)?.Name;
                    if (!string.IsNullOrWhiteSpace(handleName))
                    {
                        indexedMaterialName = stringPool.Intern(handleName.Trim());
                    }
                }
            }

            var meta = (indexedMaterialName, effectiveFileName, materialAssetId);
            unresolvedFallbackMetaCache[matRef] = meta;
            return meta;
        }

        // Pre-intern repeated strings on resolved surfaces once (O(uniqueMaterials) instead of O(items)).
        var internedSurfaceStrings = new Dictionary<Scene3DResolvedSurface, (string MatName, string ShaderName, string MatSourceFile, string MatAssetId)>(
            resolvedSurfaces.Count + 1, ReferenceEqualityComparer.Instance);
        (string MatName, string ShaderName, string MatSourceFile, string MatAssetId) GetInternedSurfaceStrings(Scene3DResolvedSurface s)
        {
            if (!internedSurfaceStrings.TryGetValue(s, out var entry))
            {
                entry = (
                    stringPool.Intern(s.MaterialName),
                    stringPool.Intern(s.ShaderName),
                    stringPool.Intern(s.MaterialSourceFileName),
                    stringPool.Intern(s.MaterialAssetId));
                internedSurfaceStrings[s] = entry;
            }
            return entry;
        }

        for (int i = 0; i < pendingRenderers.Count; i++)
        {
            if ((i & 511) == 0) cancellationToken.ThrowIfCancellationRequested();
            var rec = pendingRenderers[i];
            if (rec.IsSprite && rec.SpriteGeometry is { IsValid: true } spriteGeometry)
            {
                var vertices = spriteGeometry.InterleavedPosNormUv;
                var localMin = new System.Numerics.Vector3(vertices[0], vertices[1], vertices[2]);
                var localMax = localMin;
                for (int v = Scene3DMeshGeometryPayload.VertexFloatStride; v < vertices.Length; v += Scene3DMeshGeometryPayload.VertexFloatStride)
                {
                    var point = new System.Numerics.Vector3(vertices[v], vertices[v + 1], vertices[v + 2]);
                    localMin = System.Numerics.Vector3.Min(localMin, point);
                    localMax = System.Numerics.Vector3.Max(localMax, point);
                }

                int uniqueIdx = uniqueMeshes.Count;
                uniqueMeshes.Add(new Scene3DUniqueMesh
                {
                    MeshIndex = uniqueIdx,
                    Name = string.IsNullOrWhiteSpace(rec.Name) ? $"Sprite_{uniqueIdx}" : rec.Name,
                    PreparedGeometry = spriteGeometry,
                    LocalMin = localMin,
                    LocalMax = localMax
                });
                Scene3DSceneBuilder.TransformAabb(localMin, localMax, rec.WorldMatrix, out var spriteMin, out var spriteMax);
                bool isAuxiliary = !rec.RendererEnabled;
                if (isAuxiliary) skippedAuxCount++;
                bool itemActive = rec.EffectiveActive && !isAuxiliary;
                int texIdx = InternTexture(rec.SpriteTextureAssetId, preserveAlpha: true);
                items.Add(new Scene3DRenderItem
                {
                    Index = items.Count,
                    MeshIndex = uniqueIdx,
                    TextureIndex = texIdx,
                    Name = string.IsNullOrWhiteSpace(rec.Name) ? "Sprite" : rec.Name,
                    HierarchyPath = rec.HierarchyPath,
                    Layer = rec.Layer,
                    LayerName = Scene3DSceneBuilder.GetUnityLayerName(rec.Layer),
                    IsActive = itemActive,
                    IsCollider = false,
                    PreserveAlpha = true,
                    AlphaMode = 2,
                    IsUnlit = true,
                    IsDoubleSided = true,
                    ShadingMode = Scene3DShadingMode.Unlit,
                    MaterialName = "Sprite",
                    WorldMatrix = rec.WorldMatrix,
                    WorldMin = spriteMin,
                    WorldMax = spriteMax,
                    Tint = itemActive ? rec.SpriteTint : new System.Numerics.Vector4(0.55f, 0.62f, 0.78f, 0.40f),
                    UvScaleOffset = new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                    CastShadows = rec.CastShadows,
                    ReceiveShadows = rec.ReceiveShadows,
                    LightmapIndex = rec.LightmapIndex,
                    LightmapScaleOffset = rec.LightmapScaleOffset,
                    DynamicLightmapIndex = rec.DynamicLightmapIndex,
                    DynamicLightmapScaleOffset = rec.DynamicLightmapScaleOffset,
                    ReflectionProbeUsage = rec.ReflectionProbeUsage,
                    LightProbeUsage = rec.LightProbeUsage,
                    StaticShadowCaster = rec.StaticShadowCaster,
                    HasProbeAnchor = rec.HasProbeAnchor,
                    ProbeAnchorWorldPos = rec.ProbeAnchorWorldPos,
                    LightProbeVolumeOverride = rec.LightProbeVolumeOverride,
                    RenderingLayerMask = rec.RenderingLayerMask,
                    SortingLayerID = rec.SortingLayerID,
                    SortingLayer = rec.SortingLayer,
                    SortingOrder = rec.SortingOrder,
                    RendererPriority = rec.RendererPriority,
                    SortingFudge = rec.SortingFudge,
                    LodGroupIndex = rec.LodGroupIndex,
                    LodMask = rec.LodMask,
                    GameObjectPathId = rec.GameObjectPathId,
                    SourceFileName = rec.SourceFileName
                });
                if (rec.CastShadows != Renderer.ShadowCastingModeShadowsOnly)
                {
                    Scene3DSceneBuilder.ExpandSceneBounds(spriteMin, spriteMax, ref sceneMin, ref sceneMax, ref hasBounds);
                }
                layerCounts[rec.Layer]++;
                rendererCount++;
                continue;
            }
            if (!meshMetaByKey.TryGetValue(rec.MeshRef, out var meta) || !meta.HasValidFullBounds)
            {
                continue;
            }

            int meshSubMeshTotal = Math.Max(1, meta.SubMeshCount);
            int baseSubMesh = 0;
            int sliceCount;
            if (rec.IsStaticBatched && rec.StaticBatchSubMeshCount > 0)
            {
                baseSubMesh = rec.StaticBatchFirstSubMesh;
                sliceCount = Math.Min(rec.StaticBatchSubMeshCount, Math.Max(1, meshSubMeshTotal - rec.StaticBatchFirstSubMesh));
            }
            else if (rec.IsStaticBatched && rec.SubsetIndices is { Length: > 0 })
            {
                sliceCount = rec.SubsetIndices.Length;
            }
            else
            {
                sliceCount = meshSubMeshTotal;
            }

            bool rendererCounted = false;
            string layerName = Scene3DSceneBuilder.GetUnityLayerName(rec.Layer);

            for (int slice = 0; slice < sliceCount; slice++)
            {
                int subIdx = rec.SubsetIndices != null ? (int)rec.SubsetIndices[slice] : (baseSubMesh + slice);
                if (subIdx < 0 || subIdx >= meshSubMeshTotal) continue;

                int uniqueFirstSub = meshSubMeshTotal > 1 ? subIdx : 0;
                int uniqueSubCount = meshSubMeshTotal > 1 ? 1 : 0;
                var uKey = (rec.MeshRef, uniqueFirstSub, uniqueSubCount);
                if (!uniqueMeshKeyToIndex.TryGetValue(uKey, out int uniqueIdx))
                {
                    var (lMin, lMax) = (uniqueSubCount > 0 && subIdx < meta.SubMeshBounds.Length)
                        ? meta.SubMeshBounds[subIdx]
                        : (meta.FullMin, meta.FullMax);
                    uniqueIdx = uniqueMeshes.Count;
                    uniqueMeshes.Add(new Scene3DUniqueMesh
                    {
                        MeshIndex = uniqueIdx,
                        Name = stringPool.Intern(string.IsNullOrWhiteSpace(meta.Name) ? $"Mesh_{uniqueIdx}" : meta.Name),
                        SourceMesh = null,
                        MeshSourceFileName = stringPool.Intern(rec.MeshRef.FileName),
                        MeshOriginalPath = stringPool.InternNullable(rec.MeshRef.OriginalPath),
                        MeshPathId = rec.MeshRef.PathId,
                        FirstSubMesh = uniqueFirstSub,
                        SubMeshCount = uniqueSubCount,
                        LocalMin = lMin,
                        LocalMax = lMax
                    });
                    uniqueMeshKeyToIndex[uKey] = uniqueIdx;
                }

                var uMesh = uniqueMeshes[uniqueIdx];
                Scene3DSceneBuilder.TransformAabb(uMesh.LocalMin, uMesh.LocalMax, rec.WorldMatrix, out var wMin, out var wMax);

                Scene3DResolvedSurface surface = defaultSurface;
                AssetRefKey unresolvedMatRef = default;
                if (rec.MaterialRefs.Length > 0)
                {
                    int matSlot = Renderer.GetMaterialSlotForSubMesh(
                        subIdx,
                        rec.StaticBatchFirstSubMesh,
                        rec.StaticBatchSubMeshCount,
                        rec.SubsetIndices);
                    if (matSlot >= 0)
                    {
                        int matIdx = matSlot < rec.MaterialRefs.Length
                            ? matSlot
                            : Math.Clamp(matSlot, 0, rec.MaterialRefs.Length - 1);

                        var matRef = rec.MaterialRefs[matIdx];
                        if (matRef.IsValid)
                        {
                            if (resolvedSurfaces.TryGetValue(matRef, out var foundSurface))
                            {
                                surface = foundSurface;
                            }
                            else
                            {
                                unresolvedMatRef = matRef;
                            }
                        }
                    }
                }

                var surfStrings = GetInternedSurfaceStrings(surface);
                string effectiveMaterialName = surfStrings.MatName;
                string effectiveMaterialSourceFileName = surfStrings.MatSourceFile;
                string effectiveMaterialAssetId = surfStrings.MatAssetId;
                long effectiveMaterialPathId = surface.MaterialPathId;
                if (unresolvedMatRef.IsValid)
                {
                    var fallbackMeta = ResolveUnresolvedMaterialMetadata(unresolvedMatRef);
                    if (string.IsNullOrWhiteSpace(effectiveMaterialName))
                    {
                        effectiveMaterialName = fallbackMeta.MaterialName;
                    }
                    effectiveMaterialSourceFileName = fallbackMeta.SourceFileName;
                    if (unresolvedMatRef.OriginalPath != null)
                    {
                        effectiveMaterialAssetId = fallbackMeta.MaterialAssetId;
                    }
                    effectiveMaterialPathId = unresolvedMatRef.PathId;
                }

                bool isShadowsOnly = rec.CastShadows == Renderer.ShadowCastingModeShadowsOnly;
                bool isAuxiliary = !rec.RendererEnabled || (!isShadowsOnly && Scene3DSceneBuilder.IsLikelyAuxiliaryHelper(rec.Name, rec.HierarchyPath, effectiveMaterialName));
                if ((isAuxiliary || isShadowsOnly) && !rendererCounted) skippedAuxCount++;

                bool itemActive = rec.EffectiveActive && !isAuxiliary;
                var instanceOverrides = surface.InstanceOverrides ?? (
                    rec.LightmapIndex >= 0 || rec.HasAdditionalVertexStreams || rec.RenderingLayerMask != 1u
                        ? new MaterialInstanceOverrides
                        {
                            LightmapIndex = rec.LightmapIndex >= 0 ? rec.LightmapIndex : null,
                            LightmapScaleOffset = rec.LightmapIndex >= 0 ? rec.LightmapScaleOffset : null,
                            RenderingLayerMask = rec.RenderingLayerMask,
                            HasAdditionalVertexStreams = rec.HasAdditionalVertexStreams,
                            SourceDescription = "StreamingRenderer"
                        }
                        : null);
                int texIdx = InternTexture(surface.TextureAssetId, surface.PreserveAlpha, isNormalMap: false, surface.BaseSampler);
                int normalTexIdx = InternTexture(surface.NormalTextureAssetId, preserveAlpha: true, isNormalMap: true, surface.NormalSampler, surface.NormalMapDescriptor);
                int maskTexIdx = InternTexture(surface.MaskTextureAssetId, preserveAlpha: true, isNormalMap: false, surface.MaskSampler);
                int emissionTexIdx = InternTexture(surface.EmissionTextureAssetId, preserveAlpha: false, isNormalMap: false, surface.EmissionSampler);
                int detailAlbedoTexIdx = InternTexture(surface.DetailAlbedoTextureAssetId, preserveAlpha: false, isNormalMap: false, surface.DetailAlbedoSampler);
                int detailNormalTexIdx = InternTexture(surface.DetailNormalTextureAssetId, preserveAlpha: true, isNormalMap: true, surface.DetailNormalSampler, surface.DetailNormalMapDescriptor);
                int heightTexIdx = InternTexture(surface.HeightTextureAssetId, preserveAlpha: false, isNormalMap: false, surface.HeightSampler);
                var tint = itemActive
                    ? surface.BaseColor
                    : new System.Numerics.Vector4(0.55f, 0.62f, 0.78f, 0.40f);
                if (itemActive && texIdx >= 0 && tint.X < 0.08f && tint.Y < 0.08f && tint.Z < 0.08f)
                {
                    tint = new System.Numerics.Vector4(1f, 1f, 1f, tint.W);
                }

                var shadingMode = surface.IsUnlit
                    ? Scene3DShadingMode.Unlit
                    : (surface.IsToon ? Scene3DShadingMode.ToonApproximation : surface.ShadingMode);

                items.Add(new Scene3DRenderItem
                {
                    Index = items.Count,
                    MeshIndex = uniqueIdx,
                    TextureIndex = texIdx,
                    NormalTextureIndex = normalTexIdx,
                    NormalScale = float.IsFinite(surface.NormalScale) ? Math.Clamp(surface.NormalScale, 0f, 4f) : 1f,
                    OcclusionStrength = surface.OcclusionStrength,
                    MaskTextureIndex = maskTexIdx,
                    MaskPackingKind = maskTexIdx >= 0 ? surface.MaskPackingKind : 0,
                    HdrpLit = surface.HdrpLit?.ResolveMaps(map => map with
                    {
                        TextureIndex = InternTexture(map.AssetId, preserveAlpha: true)
                    }),
                    ReconstructedMaterial = surface.ReconstructedMaterial,
                    EmissionTextureIndex = emissionTexIdx,
                    DetailAlbedoTextureIndex = detailAlbedoTexIdx,
                    DetailNormalTextureIndex = detailNormalTexIdx,
                    HeightTextureIndex = heightTexIdx,
                    BaseSampler = surface.BaseSampler,
                    NormalSampler = surface.NormalSampler,
                    MaskSampler = surface.MaskSampler,
                    EmissionSampler = surface.EmissionSampler,
                    DetailAlbedoSampler = surface.DetailAlbedoSampler,
                    DetailNormalSampler = surface.DetailNormalSampler,
                    HeightSampler = surface.HeightSampler,
                    NormalMapDescriptor = surface.NormalMapDescriptor,
                    DetailNormalMapDescriptor = surface.DetailNormalMapDescriptor,
                    MaskPackedLayout = surface.MaskPackedLayout,
                    NormalUvScaleOffset = surface.NormalUvScaleOffset,
                    MaskUvScaleOffset = surface.MaskUvScaleOffset,
                    EmissionUvScaleOffset = surface.EmissionUvScaleOffset,
                    DetailUvScaleOffset = surface.DetailUvScaleOffset,
                    HeightUvScaleOffset = surface.HeightUvScaleOffset,
                    BaseUvChannel = surface.BaseUvChannel,
                    DetailUvChannel = surface.DetailUvChannel,
                    SmoothnessFromAlbedoAlpha = surface.SmoothnessFromAlbedoAlpha,
                    MetallicRemap = surface.MetallicRemap,
                    AoRemap = surface.AoRemap,
                    SmoothnessRemap = surface.SmoothnessRemap,
                    IsSpecularWorkflow = surface.IsSpecularWorkflow,
                    SpecularColor = surface.SpecularColor,
                    DetailAlbedoScale = surface.DetailAlbedoScale,
                    DetailNormalScale = surface.DetailNormalScale,
                    HeightScale = surface.HeightScale,
                    ParallaxScale = surface.ParallaxScale,
                    ClearCoat = surface.ClearCoat,
                    ClearCoatRoughness = surface.ClearCoatRoughness,
                    Anisotropy = surface.Anisotropy,
                    Transmission = surface.Transmission,
                    Ior = surface.Ior,
                    SubsurfaceMask = surface.SubsurfaceMask,
                    SubsurfaceColor = surface.SubsurfaceColor,
                    InstanceOverrides = instanceOverrides,
                    Name = string.IsNullOrWhiteSpace(rec.Name) ? stringPool.Intern(meta.Name) : rec.Name,
                    HierarchyPath = rec.HierarchyPath,
                    Layer = rec.Layer,
                    LayerName = layerName,
                    IsActive = itemActive,
                    IsCollider = false,
                    PreserveAlpha = surface.PreserveAlpha,
                    Metallic = surface.Metallic,
                    Roughness = surface.Roughness,
                    AlphaCutoff = surface.AlphaCutoff,
                    AlphaMode = surface.AlphaMode,
                    IsUnlit = surface.IsUnlit,
                    IsDoubleSided = surface.IsDoubleSided,
                    IsToon = surface.IsToon,
                    ShadingMode = shadingMode,
                    EmissionColor = surface.EmissionColor,
                    MaterialName = effectiveMaterialName,
                    ShaderName = surfStrings.ShaderName,
                    MaterialSourceFileName = effectiveMaterialSourceFileName,
                    MaterialAssetId = effectiveMaterialAssetId,
                    MaterialPathId = effectiveMaterialPathId,
                    MeshSourceFileName = uMesh.MeshSourceFileName,
                    MeshPathId = uMesh.MeshPathId,
                    SourceMesh = null,
                    WorldMatrix = rec.WorldMatrix,
                    WorldMin = wMin,
                    WorldMax = wMax,
                    Tint = tint,
                    UvScaleOffset = surface.UvScaleOffset,
                    CastShadows = rec.CastShadows,
                    ReceiveShadows = rec.ReceiveShadows,
                    LightmapIndex = rec.LightmapIndex,
                    LightmapScaleOffset = rec.LightmapScaleOffset,
                    DynamicLightmapIndex = rec.DynamicLightmapIndex,
                    DynamicLightmapScaleOffset = rec.DynamicLightmapScaleOffset,
                    ReflectionProbeUsage = rec.ReflectionProbeUsage,
                    LightProbeUsage = rec.LightProbeUsage,
                    StaticShadowCaster = rec.StaticShadowCaster,
                    HasProbeAnchor = rec.HasProbeAnchor,
                    ProbeAnchorWorldPos = rec.ProbeAnchorWorldPos,
                    LightProbeVolumeOverride = rec.LightProbeVolumeOverride,
                    RenderingLayerMask = rec.RenderingLayerMask,
                    SortingLayerID = rec.SortingLayerID,
                    SortingLayer = rec.SortingLayer,
                    SortingOrder = rec.SortingOrder,
                    RendererPriority = rec.RendererPriority,
                    SortingFudge = rec.SortingFudge,
                    IsVertexColorMaterial = surface.IsVertexColorMaterial,
                    LodGroupIndex = rec.LodGroupIndex,
                    LodMask = rec.LodMask,
                    GameObjectPathId = rec.GameObjectPathId,
                    SourceFileName = rec.SourceFileName
                });
                if (!isShadowsOnly)
                {
                    Scene3DSceneBuilder.ExpandSceneBounds(wMin, wMax, ref sceneMin, ref sceneMax, ref hasBounds);
                }
                layerCounts[rec.Layer]++;
                rendererCount++;
                rendererCounted = true;
            }
        }

        var terrainColliderInfos = pendingTerrainColliders.Count > 0
            ? new List<Scene3DTerrainColliderInfo>(pendingTerrainColliders.Count)
            : null;
        if (terrains.Count > 0 || pendingTerrainColliders.Count > 0)
        {
            using var assets = new Scene3DShaderAssetSession(mainAssetsManager, resolveDiskPathByFileName);
            using var terrainScope = assets.BeginTerrainDataCacheScope();
            var terrainGeometry = new Scene3DTerrainGeometry();
            var terrainDatas = new TerrainData?[terrains.Count];
            var tileNodes = new TerrainTileNode[terrains.Count];
            for (int ti = 0; ti < terrains.Count; ti++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tile = terrains[ti];
                TerrainData? data = null;
                try
                {
                    data = assets.ReadTerrainData(tile.Data.FileName, tile.Data.OriginalPath, tile.Data.PathId, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Skipped terrain '{tile.Path}' ({tile.Data.FileName}#{tile.Data.PathId}): {ex.Message}");
                }

                terrainDatas[ti] = data;
                var meta = ti < terrainTileMetas.Count
                    ? terrainTileMetas[ti]
                    : new TerrainTileBuildMeta(0, true, 5f, 0, 0, true, 1f, 80f, 5000f);
                if (data != null)
                {
                    tileNodes[ti] = new TerrainTileNode(
                        ti,
                        data,
                        tile.World,
                        meta.GroupingId,
                        meta.AllowAutoConnect,
                        meta.HeightmapPixelError,
                        meta.HeightmapMinimumLodSimplification,
                        meta.HeightmapMaximumLod);
                }
            }

            var neighborGraph = terrains.Count > 0
                ? Scene3DTerrainNeighborGraph.Build(tileNodes, isRightHandedWorld: true)
                : null;
            var foliageMeshCache = new Dictionary<(SerializedFile? File, long PathId, int SubMesh), int>();
            for (int ti = 0; ti < terrains.Count; ti++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tile = terrains[ti];
                var data = terrainDatas[ti];
                if (data == null)
                {
                    continue;
                }

                var surface = tile.Material.IsValid ? resolvedSurfaces.GetValueOrDefault(tile.Material) : null;
                var neighborLinks = neighborGraph?.GetNeighbors(ti).HasAnyNeighbor == true
                    ? neighborGraph.GetNeighborHeightmaps(ti, alignBoundaryHeights: true)
                    : null;
                try
                {
                    int added = terrainGeometry.Append(
                        tile,
                        data,
                        surface,
                        false,
                        uniqueMeshes,
                        items,
                        uniqueTextures,
                        (id, alpha, _, normal) => InternTexture(id, alpha, normal),
                        ref sceneMin,
                        ref sceneMax,
                        ref hasBounds,
                        cancellationToken,
                        neighbors: neighborLinks,
                        lodSpec: default);
                    layerCounts[tile.Layer] += added;
                    rendererCount += added;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Skipped terrain geometry '{tile.Path}' ({tile.Data.FileName}#{tile.Data.PathId}): {ex.Message}");
                    continue;
                }

                var meta = ti < terrainTileMetas.Count
                    ? terrainTileMetas[ti]
                    : new TerrainTileBuildMeta(0, true, 5f, 0, 0, true, 1f, 80f, 5000f);
                if (meta.DrawTreesAndFoliage && data.m_DetailDatabase != null)
                {
                    int foliageItemStart = items.Count;
                    var foliageMinStart = sceneMin;
                    var foliageMaxStart = sceneMax;
                    bool foliageHasBoundsStart = hasBounds;
                    try
                    {
                        int foliageAdded = Scene3DTerrainFoliageAppendHelper.AppendTerrainFoliage(
                            tile,
                            data,
                            meta.DrawTreesAndFoliage,
                            meta.DetailObjectDensity,
                            meta.DetailObjectDistance,
                            meta.TreeDistance,
                            uniqueMeshes,
                            items,
                            uniqueTextures,
                            (id, alpha, normal) => InternTexture(id, alpha, normal),
                            foliageMeshCache,
                            ref sceneMin,
                            ref sceneMax,
                            ref hasBounds,
                            cancellationToken);
                        layerCounts[tile.Layer] += foliageAdded;
                        rendererCount += foliageAdded;
                    }
                    catch (OperationCanceledException)
                    {
                        if (items.Count > foliageItemStart)
                            items.RemoveRange(foliageItemStart, items.Count - foliageItemStart);
                        sceneMin = foliageMinStart;
                        sceneMax = foliageMaxStart;
                        hasBounds = foliageHasBoundsStart;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (items.Count > foliageItemStart)
                            items.RemoveRange(foliageItemStart, items.Count - foliageItemStart);
                        sceneMin = foliageMinStart;
                        sceneMax = foliageMaxStart;
                        hasBounds = foliageHasBoundsStart;
                        Logger.Warning($"Skipped terrain foliage '{tile.Path}' ({tile.Data.FileName}#{tile.Data.PathId}): {ex.Message}");
                    }
                }
            }

            for (int tci = 0; tci < pendingTerrainColliders.Count; tci++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tc = pendingTerrainColliders[tci];
                try
                {
                    var data = assets.TryReadTerrainDataEphemeral(
                        tc.TerrainDataRef.FileName,
                        tc.TerrainDataRef.OriginalPath,
                        tc.TerrainDataRef.PathId,
                        cancellationToken);
                    var info = BuildTerrainColliderInfo(
                        tc.Name,
                        tc.HierarchyPath,
                        tc.SourceFileName,
                        tc.GameObjectPathId,
                        tc.Layer,
                        tc.EffectiveActive,
                        tc.Enabled,
                        tc.IsTrigger,
                        tc.EnableTreeColliders,
                        tc.WorldMatrix,
                        tc.TerrainDataRef.FileName,
                        tc.TerrainDataRef.OriginalPath,
                        tc.TerrainDataRef.PathId,
                        data);
                    terrainColliderInfos!.Add(info);
                    if (info.IsActive && info.IsEnabled && !info.IsTrigger && info.WorldMin != info.WorldMax)
                    {
                        Scene3DSceneBuilder.ExpandSceneBounds(info.WorldMin, info.WorldMax, ref sceneMin, ref sceneMax, ref hasBounds);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Skipped TerrainCollider on '{tc.HierarchyPath}' ({tc.TerrainDataRef.FileName}#{tc.TerrainDataRef.PathId}): {ex.Message}");
                }
            }
        }

        // Primitive colliders
        for (int i = 0; i < pendingPrimitiveColliders.Count; i++)
        {
            var col = pendingPrimitiveColliders[i];
            Scene3DSceneBuilder.ComputeLocalBoundsFromPoints(col.Geometry.Positions, out var clMin, out var clMax);
            int colMeshIdx = uniqueMeshes.Count;
            uniqueMeshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = colMeshIdx,
                Name = $"{col.Name}_{col.Geometry.ColliderKind}",
                ColliderGeometry = col.Geometry,
                LocalMin = clMin,
                LocalMax = clMax
            });

            Scene3DSceneBuilder.TransformAabb(clMin, clMax, col.WorldMatrix, out var cMin, out var cMax);
            var colTint = col.Geometry.IsTrigger
                ? new System.Numerics.Vector4(1.0f, 0.68f, 0.15f, 0.42f)
                : new System.Numerics.Vector4(0.18f, 0.92f, 0.35f, 0.42f);

            items.Add(new Scene3DRenderItem
            {
                Index = items.Count,
                MeshIndex = colMeshIdx,
                Name = $"{(string.IsNullOrWhiteSpace(col.Name) ? "Collider" : col.Name)} [{col.Geometry.ColliderKind}]",
                HierarchyPath = col.HierarchyPath,
                Layer = col.Layer,
                LayerName = Scene3DSceneBuilder.GetUnityLayerName(col.Layer),
                IsActive = col.EffectiveActive,
                IsCollider = true,
                ColliderKind = col.Geometry.ColliderKind,
                IsTrigger = col.Geometry.IsTrigger,
                ColliderGeometry = col.Geometry,
                WorldMatrix = col.WorldMatrix,
                WorldMin = cMin,
                WorldMax = cMax,
                Tint = colTint,
                GameObjectPathId = col.GameObjectPathId,
                SourceFileName = col.SourceFileName
            });
            Scene3DSceneBuilder.ExpandSceneBounds(cMin, cMax, ref sceneMin, ref sceneMax, ref hasBounds);
            layerCounts[col.Layer]++;
            colliderCount++;
        }

        // Mesh colliders (deduplicated per collider mesh!)
        var meshColliderUniqueIdx = new Dictionary<AssetRefKey, int>(AssetRefKeyComparer.Instance);
        for (int i = 0; i < pendingMeshColliders.Count; i++)
        {
            var mc = pendingMeshColliders[i];
            if (!meshColliderGeomByKey.TryGetValue(mc.MeshRef, out var baseGeom)) continue;

            if (!meshColliderUniqueIdx.TryGetValue(mc.MeshRef, out int colMeshIdx))
            {
                Scene3DSceneBuilder.ComputeLocalBoundsFromPoints(baseGeom.Positions, out var clMin, out var clMax);
                colMeshIdx = uniqueMeshes.Count;
                uniqueMeshes.Add(new Scene3DUniqueMesh
                {
                    MeshIndex = colMeshIdx,
                    Name = $"{mc.Name}_{ColliderKind.Mesh}",
                    ColliderGeometry = baseGeom,
                    LocalMin = clMin,
                    LocalMax = clMax
                });
                meshColliderUniqueIdx[mc.MeshRef] = colMeshIdx;
            }

            var uMesh = uniqueMeshes[colMeshIdx];
            Scene3DSceneBuilder.TransformAabb(uMesh.LocalMin, uMesh.LocalMax, mc.WorldMatrix, out var cMin, out var cMax);
            var colTint = mc.IsTrigger
                ? new System.Numerics.Vector4(1.0f, 0.68f, 0.15f, 0.42f)
                : new System.Numerics.Vector4(0.18f, 0.92f, 0.35f, 0.42f);

            items.Add(new Scene3DRenderItem
            {
                Index = items.Count,
                MeshIndex = colMeshIdx,
                Name = $"{(string.IsNullOrWhiteSpace(mc.Name) ? "Collider" : mc.Name)} [Mesh]",
                HierarchyPath = mc.HierarchyPath,
                Layer = mc.Layer,
                LayerName = Scene3DSceneBuilder.GetUnityLayerName(mc.Layer),
                IsActive = mc.EffectiveActive,
                IsCollider = true,
                ColliderKind = ColliderKind.Mesh,
                IsTrigger = mc.IsTrigger,
                ColliderGeometry = baseGeom,
                WorldMatrix = mc.WorldMatrix,
                WorldMin = cMin,
                WorldMax = cMax,
                Tint = colTint,
                GameObjectPathId = mc.GameObjectPathId,
                SourceFileName = mc.SourceFileName
            });
            Scene3DSceneBuilder.ExpandSceneBounds(cMin, cMax, ref sceneMin, ref sceneMax, ref hasBounds);
            layerCounts[mc.Layer]++;
            colliderCount++;
        }

        if (!hasBounds)
        {
            sceneMin = new System.Numerics.Vector3(-1f, -1f, -1f);
            sceneMax = new System.Numerics.Vector3(1f, 1f, 1f);
        }

        Scene3DSceneBuilder.ComputeRobustFocusBounds(items, sceneMin, sceneMax, out var focusMin, out var focusMax);

        var layers = new List<SceneLayerSummary>();
        for (int l = 0; l < 32; l++)
        {
            if (layerCounts[l] > 0)
            {
                layers.Add(new SceneLayerSummary(l, Scene3DSceneBuilder.GetUnityLayerName(l), layerCounts[l]));
            }
        }

        var sortingLayerModels = sortingLayers.Count > 0
            ? sortingLayers.Entries.Select(e => new Scene3DSortingLayerEntry(e.UniqueId, e.Name, e.Order, e.Locked)).ToArray()
            : Array.Empty<Scene3DSortingLayerEntry>();

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = string.IsNullOrWhiteSpace(sceneTitle) ? "Scene 3D Preview" : sceneTitle,
            UniqueMeshes = uniqueMeshes,
            UniqueTextures = uniqueTextures,
            DirectTexturesByIndex = null,
            Items = items,
            Layers = layers,
            SortingLayers = sortingLayerModels,
            SceneLights = Scene3DSceneBuilder.FinalizeSceneLights(collectedLights, environment),
            Environment = environment,
            Lightmaps = lightmaps,
            ReflectionProbes = collectedProbes,
            LodGroups = lodGroups is { Count: > 0 } ? lodGroups : null,
            TerrainColliders = terrainColliderInfos is { Count: > 0 } ? terrainColliderInfos : Array.Empty<Scene3DTerrainColliderInfo>(),
            ParticleSystems = collectedParticleSystems.Count > 0 ? collectedParticleSystems : Array.Empty<Scene3DAssetRef>(),
            TrailAndLineRenderers = collectedTrailAndLines.Count > 0 ? collectedTrailAndLines : Array.Empty<Scene3DAssetRef>(),
            Canvases = collectedCanvases.Count > 0 ? collectedCanvases : Array.Empty<Scene3DAssetRef>(),
            UiDocuments = collectedUiDocuments.Count > 0 ? collectedUiDocuments : Array.Empty<Scene3DAssetRef>(),
            BoundsMin = sceneMin,
            BoundsMax = sceneMax,
            FocusBoundsMin = focusMin,
            FocusBoundsMax = focusMax,
            RendererItemCount = rendererCount,
            ColliderItemCount = colliderCount,
            SkippedLodRendererCount = skippedLodCount,
            UnassignedMeshRendererCount = unassignedMeshRenderers,
            SkippedAuxiliaryRendererCount = skippedAuxCount
        };
    }

    private static AssetRefKey ResolveRendererMeshRefCached(
        GameObject go,
        Renderer renderer,
        Func<SerializedFile?, int, long, ClassIDType, AssetRefKey> resolvePPtr)
    {
        if (renderer is SkinnedMeshRenderer smr && smr.m_Mesh != null && !smr.m_Mesh.IsNull)
        {
            return resolvePPtr(smr.assetsFile, smr.m_Mesh.m_FileID, smr.m_Mesh.m_PathID, ClassIDType.Mesh);
        }

        if (go.m_MeshFilter != null && go.m_MeshFilter.m_Mesh != null && !go.m_MeshFilter.m_Mesh.IsNull)
        {
            return resolvePPtr(go.m_MeshFilter.assetsFile, go.m_MeshFilter.m_Mesh.m_FileID, go.m_MeshFilter.m_Mesh.m_PathID, ClassIDType.Mesh);
        }

        if (go.m_Components != null)
        {
            for (int c = 0; c < go.m_Components.Length; c++)
            {
                if (go.m_Components[c].TryGet(out var comp) && comp is MeshFilter mf && mf.m_Mesh != null && !mf.m_Mesh.IsNull)
                {
                    return resolvePPtr(mf.assetsFile, mf.m_Mesh.m_FileID, mf.m_Mesh.m_PathID, ClassIDType.Mesh);
                }
            }
        }

        return default;
    }

    private static AssetRefKey[] ResolveRendererMaterialRefsCached(
        Renderer renderer,
        Func<SerializedFile?, int, long, ClassIDType, AssetRefKey> resolvePPtr,
        Dictionary<AssetRefKey, AssetRefKey[]> singleMaterialArrayCache)
    {
        var mats = renderer.m_Materials;
        if (mats == null || mats.Length == 0)
        {
            return Array.Empty<AssetRefKey>();
        }

        if (mats.Length == 1)
        {
            var ptr = mats[0];
            if (ptr == null || ptr.IsNull)
            {
                return Array.Empty<AssetRefKey>();
            }

            var resolved = resolvePPtr(renderer.assetsFile, ptr.m_FileID, ptr.m_PathID, ClassIDType.Material);
            if (!resolved.IsValid)
            {
                return Array.Empty<AssetRefKey>();
            }

            if (!singleMaterialArrayCache.TryGetValue(resolved, out var singleArray))
            {
                singleArray = new[] { resolved };
                singleMaterialArrayCache[resolved] = singleArray;
            }
            return singleArray;
        }

        var result = new AssetRefKey[mats.Length];
        for (int i = 0; i < mats.Length; i++)
        {
            var ptr = mats[i];
            if (ptr != null && !ptr.IsNull)
            {
                result[i] = resolvePPtr(renderer.assetsFile, ptr.m_FileID, ptr.m_PathID, ClassIDType.Material);
            }
        }
        return result;
    }

    internal static AssetRefKey ResolvePPtrRef(
        SerializedFile? ownerSf,
        int fileId,
        long pathId,
        AssetsManager mainAssetsManager,
        ClassIDType expectedType)
    {
        if (ownerSf == null || pathId == 0)
        {
            return default;
        }

        if (fileId == 0)
        {
            var normalizedOwner = AssetIndexArena.NormalizeSerializedFileName(ownerSf.fileName);
            return new AssetRefKey(string.IsNullOrWhiteSpace(normalizedOwner) ? ownerSf.fileName : normalizedOwner,
                pathId, UnityPlayerScope.HasPlayer(ownerSf.originalPath) ? ownerSf.originalPath : ownerSf.GetStandaloneSiblingPath(ownerSf.fileName));
        }

        if (fileId > 0 && ownerSf.m_Externals != null && fileId - 1 < ownerSf.m_Externals.Count)
        {
            var ext = ownerSf.m_Externals[fileId - 1];
            if (ext == null) return default;

            if (ownerSf.GetStandaloneExternalPath(ext) is { } sibling)
                return new AssetRefKey(Path.GetFileName(sibling), pathId, sibling);

            var normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(ext.fileName);
            if (!string.IsNullOrWhiteSpace(normalizedFileName)
                && mainAssetsManager.TryFindIndexedAssetForReference(ownerSf.originalPath, ext.pathName, normalizedFileName, pathId, out _, out var type1, out _, out var origin1)
                && (expectedType == ClassIDType.UnknownType || type1 == expectedType))
            {
                return new AssetRefKey(origin1.SerializedFileName, pathId, origin1.OriginalPath);
            }

            var normalizedPathFileName = AssetIndexArena.NormalizeSerializedFileName(ext.pathName);
            if (!string.IsNullOrWhiteSpace(normalizedPathFileName)
                && !string.Equals(normalizedPathFileName, normalizedFileName, StringComparison.OrdinalIgnoreCase)
                && mainAssetsManager.TryFindIndexedAssetForReference(ownerSf.originalPath, ext.pathName, normalizedPathFileName, pathId, out _, out var type2, out _, out var origin2)
                && (expectedType == ClassIDType.UnknownType || type2 == expectedType))
            {
                return new AssetRefKey(origin2.SerializedFileName, pathId, origin2.OriginalPath);
            }

            if (UnityPlayerScope.HasPlayer(ownerSf.originalPath)) return default;
            var resolvedName = !string.IsNullOrWhiteSpace(normalizedFileName)
                ? normalizedFileName
                : normalizedPathFileName;
            if (!string.IsNullOrWhiteSpace(resolvedName))
            {
                return new AssetRefKey(resolvedName, pathId);
            }
        }

        return default;
    }

    internal static string ResolveTextureUniqueId(
        SerializedFile? ownerSf,
        int fileId,
        long pathId,
        AssetsManager mainAssetsManager)
    {
        if (ownerSf == null || pathId == 0) return string.Empty;
        if (fileId == 0)
            return AssetHandle.BuildUniqueID(ownerSf, pathId);

        var texRef = ResolvePPtrRef(ownerSf, fileId, pathId, mainAssetsManager, ClassIDType.UnknownType);
        if (!texRef.IsValid) return string.Empty;
        if (texRef.OriginalPath != null)
            return AssetHandle.BuildUniqueID(texRef.FileName, texRef.OriginalPath, pathId);

        var normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(texRef.FileName);
        var effectiveFileName = !string.IsNullOrWhiteSpace(normalizedFileName) ? normalizedFileName : texRef.FileName;
        string? extPath = fileId > 0 && ownerSf.m_Externals != null && fileId - 1 < ownerSf.m_Externals.Count
            ? ownerSf.m_Externals[fileId - 1]?.pathName
            : null;
        if (mainAssetsManager.TryFindIndexedAssetForReference(ownerSf.originalPath, extPath, effectiveFileName, texRef.PathId, out _, out _, out var uniqueId, out _)
            && !string.IsNullOrWhiteSpace(uniqueId))
        {
            return uniqueId;
        }

        return $"{effectiveFileName}#{texRef.PathId}";
    }

    internal static List<SerializedFile> SelectTargetSceneFiles(
        IReadOnlyList<SerializedFile> scopeFiles,
        SerializedFile? preferredSf)
    {
        if (scopeFiles == null || scopeFiles.Count == 0)
        {
            return preferredSf != null ? new List<SerializedFile> { preferredSf } : new List<SerializedFile>();
        }

        if (preferredSf != null)
        {
            bool preferredIsSharedCompanion = ProjectLoadingService.IsSharedAssetsCompanionName(preferredSf.fileName);
            bool preferredHasGameObjects = SerializedFileContainsGameObjects(preferredSf);

            if (!preferredIsSharedCompanion && preferredHasGameObjects)
            {
                return new List<SerializedFile> { preferredSf };
            }

            var eligibleSiblings = new List<SerializedFile>();
            for (int i = 0; i < scopeFiles.Count; i++)
            {
                var candidate = scopeFiles[i];
                if (candidate == null
                    || ReferenceEquals(candidate, preferredSf)
                    || IsNonSceneLibraryOrSharedFileName(candidate.fileName)
                    || IsLevelSceneFileName(candidate.fileName))
                {
                    continue;
                }

                eligibleSiblings.Add(candidate);
            }

            var rsGoSiblings = new List<SerializedFile>();
            var rsSiblings = new List<SerializedFile>();
            var goSiblings = new List<SerializedFile>();
            for (int i = 0; i < eligibleSiblings.Count; i++)
            {
                var sibling = eligibleSiblings[i];
                bool hasRs = SerializedFileContainsRenderSettings(sibling);
                bool hasGo = SerializedFileContainsGameObjects(sibling);
                if (hasRs && hasGo)
                {
                    rsGoSiblings.Add(sibling);
                }

                if (hasRs)
                {
                    rsSiblings.Add(sibling);
                }

                if (hasGo)
                {
                    goSiblings.Add(sibling);
                }
            }

            List<SerializedFile> companions;
            if (rsGoSiblings.Count > 0)
            {
                companions = rsGoSiblings;
            }
            else if (goSiblings.Count > 0)
            {
                companions = new List<SerializedFile>(rsSiblings.Count + goSiblings.Count);
                for (int i = 0; i < rsSiblings.Count; i++)
                {
                    companions.Add(rsSiblings[i]);
                }

                for (int i = 0; i < goSiblings.Count; i++)
                {
                    if (!companions.Contains(goSiblings[i]))
                    {
                        companions.Add(goSiblings[i]);
                    }
                }
            }
            else
            {
                companions = rsSiblings;
            }

            if (companions.Count > 0)
            {
                if (preferredIsSharedCompanion)
                {
                    return companions;
                }

                var combined = new List<SerializedFile>(1 + companions.Count) { preferredSf };
                for (int i = 0; i < companions.Count; i++)
                {
                    combined.Add(companions[i]);
                }

                return combined;
            }

            return new List<SerializedFile> { preferredSf };
        }

        var nonLibrary = new List<SerializedFile>(scopeFiles.Count);
        for (int i = 0; i < scopeFiles.Count; i++)
        {
            var sf = scopeFiles[i];
            if (sf != null && !IsNonSceneLibraryOrSharedFileName(sf.fileName))
            {
                nonLibrary.Add(sf);
            }
        }

        var withRs = new List<SerializedFile>();
        var withGo = new List<SerializedFile>();
        for (int i = 0; i < nonLibrary.Count; i++)
        {
            var sf = nonLibrary[i];
            if (SerializedFileContainsRenderSettings(sf))
            {
                withRs.Add(sf);
            }

            if (SerializedFileContainsGameObjects(sf))
            {
                withGo.Add(sf);
            }
        }

        if (withRs.Count > 0)
        {
            return withRs;
        }

        if (withGo.Count > 0)
        {
            return withGo;
        }

        var fallback = new List<SerializedFile>(scopeFiles.Count);
        for (int i = 0; i < scopeFiles.Count; i++)
        {
            if (scopeFiles[i] != null)
            {
                fallback.Add(scopeFiles[i]);
            }
        }

        return fallback;
    }

    internal static bool IsNonSceneLibraryOrSharedFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var name = fileName.Trim();
        if (ProjectLoadingService.IsSharedAssetsCompanionName(name))
        {
            return true;
        }

        return string.Equals(name, "resources.assets", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("globalgamemanagers", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "unity_builtin_extra", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "unity default resources", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsLevelSceneFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var name = fileName.Trim();
        if (!name.StartsWith("level", StringComparison.OrdinalIgnoreCase) || name.Length <= 5)
        {
            return false;
        }

        for (int i = 5; i < name.Length; i++)
        {
            if (!char.IsAsciiDigit(name[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SerializedFileContainsGameObjects(SerializedFile? sf)
    {
        if (sf == null)
        {
            return false;
        }

        if (sf.m_Objects != null)
        {
            for (int i = 0; i < sf.m_Objects.Count; i++)
            {
                var info = sf.m_Objects[i];
                if (info != null && info.classID == (int)ClassIDType.GameObject)
                {
                    return true;
                }
            }
        }

        return sf.Objects != null && sf.Objects.Any(static o => o is GameObject);
    }

    private static bool SerializedFileContainsRenderSettings(SerializedFile? sf)
    {
        if (sf == null)
        {
            return false;
        }

        if (sf.m_Objects != null)
        {
            for (int i = 0; i < sf.m_Objects.Count; i++)
            {
                var info = sf.m_Objects[i];
                if (info != null && info.classID == (int)ClassIDType.RenderSettings)
                {
                    return true;
                }
            }
        }

        return sf.Objects != null && sf.Objects.Any(static o => o is RenderSettings);
    }

    private static IReadOnlyList<AssetRefKey> OrderKeysByScopeOffset(
        Scene3DEphemeralBundleScope scope,
        IReadOnlyList<AssetRefKey> keys)
    {
        int count = keys.Count;
        if (count <= 1)
        {
            return keys;
        }

        var entries = new (AssetRefKey Key, int FileOrder, long ByteStart)[count];
        bool alreadySorted = true;
        int prevOrder = int.MinValue;
        long prevOffset = long.MinValue;
        for (int i = 0; i < count; i++)
        {
            var key = keys[i];
            scope.TryGetObjectSortKey(key.FileName, key.PathId, out int fileOrder, out long byteStart);
            entries[i] = (key, fileOrder, byteStart);
            if (fileOrder < prevOrder || (fileOrder == prevOrder && byteStart < prevOffset))
            {
                alreadySorted = false;
            }
            prevOrder = fileOrder;
            prevOffset = byteStart;
        }

        if (alreadySorted)
        {
            return keys;
        }

        Array.Sort(entries, static (a, b) =>
        {
            int cmp = a.FileOrder.CompareTo(b.FileOrder);
            return cmp != 0 ? cmp : a.ByteStart.CompareTo(b.ByteStart);
        });

        var sorted = new AssetRefKey[count];
        for (int i = 0; i < count; i++)
        {
            sorted[i] = entries[i].Key;
        }
        return sorted;
    }

    private static HashSet<SerializedFile> CollectSortingLayerCandidateFiles(
        IEnumerable<SerializedFile> sceneFiles,
        AssetsManager mainAssetsManager)
    {
        var result = new HashSet<SerializedFile>(sceneFiles, ReferenceEqualityComparer.Instance);
        string? sourcePath = null;
        foreach (var sf in result)
        {
            sourcePath = sf.originalPath;
            break;
        }
        lock (mainAssetsManager.loadLock)
        {
            if (mainAssetsManager.assetsFileList != null)
            {
                for (int i = 0; i < mainAssetsManager.assetsFileList.Count; i++)
                {
                    var loaded = mainAssetsManager.assetsFileList[i];
                    if (loaded != null && UnityPlayerScope.IsSamePlayer(sourcePath, loaded.originalPath))
                    {
                        result.Add(loaded);
                    }
                }
            }
        }
        return result;
    }

    private static string? ResolveExistingDiskPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }
}

internal static class Scene3DTerrainFoliageAppendHelper
{
    internal static int AppendTerrainFoliage(
        Scene3DTerrainPlacement tile,
        TerrainData data,
        bool drawTreesAndFoliage,
        float detailObjectDensity,
        float detailObjectDistance,
        float treeDistance,
        List<Scene3DUniqueMesh> uniqueMeshes,
        List<Scene3DRenderItem> items,
        List<Scene3DTextureRef> uniqueTextures,
        Func<string, bool, bool, int> internTexture,
        Dictionary<(SerializedFile? File, long PathId, int SubMesh), int> foliageMeshCache,
        ref System.Numerics.Vector3 sceneMin,
        ref System.Numerics.Vector3 sceneMax,
        ref bool hasBounds,
        CancellationToken cancellationToken,
        Func<string, bool, Texture2D?, bool, int>? internDirectTexture = null)
    {
        if (!drawTreesAndFoliage || data?.m_DetailDatabase == null || !data.HasValidHeightmap)
        {
            return 0;
        }

        Scene3DTerrainFoliageBatchSet foliage;
        try
        {
            var opts = new TerrainFoliageBuildOptions
            {
                DrawTreesAndFoliage = true,
                DetailObjectDensity = float.IsFinite(detailObjectDensity) ? Math.Clamp(detailObjectDensity, 0f, 1f) : 1f,
                DetailObjectDistance = float.IsFinite(detailObjectDistance) ? MathF.Max(0f, detailObjectDistance) : 0f,
                TreeDistance = float.IsFinite(treeDistance) ? MathF.Max(0f, treeDistance) : 0f,
                EnableLod = false
            };
            var terrainWorld = tile.World;
            foliage = Scene3DTerrainFoliageBuilder.BuildFoliage(
                data,
                in terrainWorld,
                opts,
                resolveTreePrototype: prefabPtr =>
                {
                    try
                    {
                        return Scene3DTerrainFoliageBuilder.ResolvePrototypeAssets(prefabPtr);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Skipped terrain tree prototype ({prefabPtr.m_PathID}) on '{tile.Path}': {ex.Message}");
                        return null;
                    }
                },
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Skipped terrain foliage on '{tile.Path}': {ex.Message}");
            return 0;
        }

        int added = 0;
        int InternTex(string assetId, bool preserveAlpha, Texture2D? direct, bool isNormal) =>
            internDirectTexture != null
                ? internDirectTexture(assetId, preserveAlpha, direct, isNormal)
                : internTexture(assetId, preserveAlpha, isNormal);

        for (int b = 0; b < foliage.TreeBatches.Count; b++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = foliage.TreeBatches[b];
            var assets = batch.Assets;
            if (assets == null || assets.SubMeshes.Count == 0 || batch.Instances.Count == 0)
            {
                continue;
            }

            added += AppendPrototypeSubMeshes(
                tile,
                assets.SubMeshes,
                batch.Instances.Count,
                idx => batch.Instances[idx].WorldMatrix,
                idx => batch.Instances[idx].Color,
                "Tree",
                uniqueMeshes,
                items,
                InternTex,
                foliageMeshCache,
                ref sceneMin,
                ref sceneMax,
                ref hasBounds,
                cancellationToken);
        }

        for (int b = 0; b < foliage.DetailMeshBatches.Count; b++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = foliage.DetailMeshBatches[b];
            if (batch.Prefab == null || batch.Prefab.IsNull || batch.Instances.Count == 0)
            {
                continue;
            }

            TerrainTreePrototypeAssets? assets;
            try
            {
                assets = Scene3DTerrainFoliageBuilder.ResolvePrototypeAssets(batch.Prefab);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Skipped terrain detail mesh prototype ({batch.Prefab.m_PathID}) on '{tile.Path}': {ex.Message}");
                continue;
            }

            if (assets == null || assets.SubMeshes.Count == 0)
            {
                continue;
            }

            added += AppendPrototypeSubMeshes(
                tile,
                assets.SubMeshes,
                batch.Instances.Count,
                idx => batch.Instances[idx].WorldMatrix,
                idx => batch.Instances[idx].Color,
                "DetailMesh",
                uniqueMeshes,
                items,
                InternTex,
                foliageMeshCache,
                ref sceneMin,
                ref sceneMax,
                ref hasBounds,
                cancellationToken);
        }

        for (int g = 0; g < foliage.GrassCardBatches.Count; g++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var grass = foliage.GrassCardBatches[g];
            if (grass.Vertices.Length == 0 || grass.Indices.Length < 3)
            {
                continue;
            }

            var interleaved = new float[grass.Vertices.Length * Scene3DMeshGeometryPayload.VertexFloatStride];
            var lMin = grass.Vertices[0].Position;
            var lMax = lMin;
            double rSum = 0, gSum = 0, bSum = 0, aSum = 0;
            for (int v = 0; v < grass.Vertices.Length; v++)
            {
                var gv = grass.Vertices[v];
                int o = v * Scene3DMeshGeometryPayload.VertexFloatStride;
                interleaved[o] = gv.Position.X;
                interleaved[o + 1] = gv.Position.Y;
                interleaved[o + 2] = gv.Position.Z;
                interleaved[o + 3] = gv.Normal.X;
                interleaved[o + 4] = gv.Normal.Y;
                interleaved[o + 5] = gv.Normal.Z;
                interleaved[o + 6] = gv.Uv0.X;
                interleaved[o + 7] = gv.Uv0.Y;
                lMin = System.Numerics.Vector3.Min(lMin, gv.Position);
                lMax = System.Numerics.Vector3.Max(lMax, gv.Position);
                rSum += gv.Color.X;
                gSum += gv.Color.Y;
                bSum += gv.Color.Z;
                aSum += gv.Color.W;
            }

            var payload = new Scene3DMeshGeometryPayload
            {
                InterleavedPosNormUv = interleaved,
                Indices = grass.Indices,
                OccluderMesh = null
            };
            int meshIdx = uniqueMeshes.Count;
            uniqueMeshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = meshIdx,
                Name = $"{tile.Name}_Grass_{grass.PrototypeIndex}",
                PreparedGeometry = payload,
                LocalMin = lMin,
                LocalMax = lMax
            });

            int texIdx = -1;
            if (grass.Texture != null && !grass.Texture.IsNull && grass.Texture.TryGet(out var grassTex) && grassTex != null)
            {
                string texId = AssetHandle.BuildUniqueID(grassTex.assetsFile, grassTex.m_PathID);
                texIdx = InternTex(texId, preserveAlpha: true, grassTex, isNormal: false);
            }

            float invCount = 1f / grass.Vertices.Length;
            var tint = new System.Numerics.Vector4(
                (float)(rSum * invCount),
                (float)(gSum * invCount),
                (float)(bSum * invCount),
                (float)Math.Clamp(aSum * invCount, 0.0, 1.0));
            if (tint.W <= 0.001f)
            {
                tint = new System.Numerics.Vector4(1f, 1f, 1f, 1f);
            }

            items.Add(new Scene3DRenderItem
            {
                Index = items.Count,
                MeshIndex = meshIdx,
                TextureIndex = texIdx,
                Name = $"{tile.Name}_Grass_{grass.PrototypeIndex}",
                HierarchyPath = $"{tile.Path}/Grass_{grass.PrototypeIndex}",
                SourceFileName = tile.SourceFile,
                GameObjectPathId = tile.GameObjectId,
                Layer = tile.Layer,
                LayerName = Scene3DSceneBuilder.GetUnityLayerName(tile.Layer),
                IsActive = tile.Active,
                WorldMatrix = System.Numerics.Matrix4x4.Identity,
                WorldMin = lMin,
                WorldMax = lMax,
                Tint = tint,
                PreserveAlpha = true,
                AlphaMode = 1,
                AlphaCutoff = 0.35f,
                IsDoubleSided = true,
                CastShadows = 0,
                ReceiveShadows = 1,
                ReflectionProbeUsage = tile.ProbeUsage
            });
            Scene3DSceneBuilder.ExpandSceneBounds(lMin, lMax, ref sceneMin, ref sceneMax, ref hasBounds);
            added++;
        }

        _ = uniqueTextures;
        return added;
    }

    private static int AppendPrototypeSubMeshes(
        Scene3DTerrainPlacement tile,
        IReadOnlyList<TerrainTreePrototypeSubMesh> subMeshes,
        int instanceCount,
        Func<int, System.Numerics.Matrix4x4> getWorldMatrix,
        Func<int, System.Numerics.Vector4> getColor,
        string kindLabel,
        List<Scene3DUniqueMesh> uniqueMeshes,
        List<Scene3DRenderItem> items,
        Func<string, bool, Texture2D?, bool, int> internTex,
        Dictionary<(SerializedFile? File, long PathId, int SubMesh), int> foliageMeshCache,
        ref System.Numerics.Vector3 sceneMin,
        ref System.Numerics.Vector3 sceneMax,
        ref bool hasBounds,
        CancellationToken cancellationToken)
    {
        int added = 0;
        for (int smIdx = 0; smIdx < subMeshes.Count; smIdx++)
        {
            var sm = subMeshes[smIdx];
            Mesh? mesh = sm.Mesh;
            if (mesh == null && sm.MeshPtr != null && !sm.MeshPtr.IsNull)
            {
                try
                {
                    sm.MeshPtr.TryGet(out mesh);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Skipped terrain {kindLabel} mesh ({sm.MeshPtr.m_PathID}) on '{tile.Path}': {ex.Message}");
                    continue;
                }
            }

            if (mesh == null)
            {
                continue;
            }

            int subMeshCount = Math.Max(1, mesh.m_SubMeshes?.Length ?? 1);
            for (int subIdx = 0; subIdx < subMeshCount; subIdx++)
            {
                var cacheKey = (mesh.assetsFile, mesh.m_PathID, subIdx);
                if (!foliageMeshCache.TryGetValue(cacheKey, out int uniqueIdx))
                {
                    Scene3DMeshGeometryPayload payload;
                    try
                    {
                        payload = Scene3DMeshGeometryBuilder.BuildFromMesh(
                            mesh,
                            subMeshCount > 1 ? subIdx : 0,
                            subMeshCount > 1 ? 1 : 0);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Skipped terrain {kindLabel} geometry '{mesh.m_Name}' on '{tile.Path}': {ex.Message}");
                        foliageMeshCache[cacheKey] = -1;
                        continue;
                    }

                    if (!payload.IsValid)
                    {
                        foliageMeshCache[cacheKey] = -1;
                        continue;
                    }

                    var verts = payload.InterleavedPosNormUv;
                    var lMin = new System.Numerics.Vector3(verts[0], verts[1], verts[2]);
                    var lMax = lMin;
                    for (int v = Scene3DMeshGeometryPayload.VertexFloatStride; v < verts.Length; v += Scene3DMeshGeometryPayload.VertexFloatStride)
                    {
                        var p = new System.Numerics.Vector3(verts[v], verts[v + 1], verts[v + 2]);
                        lMin = System.Numerics.Vector3.Min(lMin, p);
                        lMax = System.Numerics.Vector3.Max(lMax, p);
                    }

                    uniqueIdx = uniqueMeshes.Count;
                    uniqueMeshes.Add(new Scene3DUniqueMesh
                    {
                        MeshIndex = uniqueIdx,
                        Name = string.IsNullOrWhiteSpace(mesh.m_Name) ? $"{kindLabel}_{uniqueIdx}" : mesh.m_Name,
                        PreparedGeometry = payload,
                        MeshSourceFileName = mesh.assetsFile?.fileName ?? string.Empty,
                        MeshOriginalPath = mesh.assetsFile?.originalPath,
                        MeshPathId = mesh.m_PathID,
                        FirstSubMesh = subMeshCount > 1 ? subIdx : 0,
                        SubMeshCount = subMeshCount > 1 ? 1 : 0,
                        LocalMin = lMin,
                        LocalMax = lMax
                    });
                    foliageMeshCache[cacheKey] = uniqueIdx;
                }

                if (uniqueIdx < 0)
                {
                    continue;
                }

                Scene3DResolvedSurface? surface = null;
                if (sm.Materials.Count > 0)
                {
                    var matPtr = subIdx < sm.Materials.Count ? sm.Materials[subIdx] : sm.Materials[0];
                    if (matPtr != null && !matPtr.IsNull)
                    {
                        try
                        {
                            if (matPtr.TryGet(out var mat) && mat != null)
                            {
                                surface = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(mat);
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"Skipped terrain {kindLabel} material ({matPtr.m_PathID}) on '{tile.Path}': {ex.Message}");
                        }
                    }
                }

                int texIdx = surface != null ? internTex(surface.TextureAssetId, surface.PreserveAlpha, surface.DirectTexture, false) : -1;
                int normalIdx = surface != null ? internTex(surface.NormalTextureAssetId, true, surface.DirectNormalTexture, true) : -1;
                int maskIdx = surface != null ? internTex(surface.MaskTextureAssetId, true, surface.DirectMaskTexture, false) : -1;
                var baseColor = surface?.BaseColor ?? System.Numerics.Vector4.One;
                var uMesh = uniqueMeshes[uniqueIdx];

                for (int i = 0; i < instanceCount; i++)
                {
                    if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var world = sm.LocalTransform * getWorldMatrix(i);
                    Scene3DSceneBuilder.TransformAabb(uMesh.LocalMin, uMesh.LocalMax, world, out var wMin, out var wMax);
                    var instColor = getColor(i);
                    var tint = new System.Numerics.Vector4(
                        baseColor.X * instColor.X,
                        baseColor.Y * instColor.Y,
                        baseColor.Z * instColor.Z,
                        baseColor.W * (instColor.W > 0f ? instColor.W : 1f));
                    items.Add(new Scene3DRenderItem
                    {
                        Index = items.Count,
                        MeshIndex = uniqueIdx,
                        TextureIndex = texIdx,
                        NormalTextureIndex = normalIdx,
                        MaskTextureIndex = maskIdx,
                        MaskPackingKind = maskIdx >= 0 ? (surface?.MaskPackingKind ?? 0) : 0,
                        NormalScale = surface?.NormalScale ?? 1f,
                        Metallic = surface?.Metallic ?? 0f,
                        Roughness = surface?.Roughness ?? 0.85f,
                        AlphaMode = surface?.AlphaMode ?? 0,
                        AlphaCutoff = surface?.AlphaCutoff ?? 0.5f,
                        PreserveAlpha = surface?.PreserveAlpha ?? false,
                        IsDoubleSided = surface?.IsDoubleSided ?? false,
                        IsUnlit = surface?.IsUnlit ?? false,
                        MaterialName = surface?.MaterialName ?? string.Empty,
                        ShaderName = surface?.ShaderName ?? string.Empty,
                        MaterialAssetId = surface?.MaterialAssetId ?? string.Empty,
                        MaterialSourceFileName = surface?.MaterialSourceFileName ?? string.Empty,
                        MaterialPathId = surface?.MaterialPathId ?? 0,
                        UvScaleOffset = surface?.UvScaleOffset ?? new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                        Name = $"{tile.Name}_{kindLabel}_{i}",
                        HierarchyPath = $"{tile.Path}/{kindLabel}_{i}",
                        SourceFileName = tile.SourceFile,
                        GameObjectPathId = tile.GameObjectId,
                        Layer = tile.Layer,
                        LayerName = Scene3DSceneBuilder.GetUnityLayerName(tile.Layer),
                        IsActive = tile.Active,
                        WorldMatrix = world,
                        WorldMin = wMin,
                        WorldMax = wMax,
                        Tint = tint,
                        CastShadows = kindLabel == "Tree" ? tile.Shadows : (byte)0,
                        ReceiveShadows = 1,
                        ReflectionProbeUsage = tile.ProbeUsage
                    });
                    Scene3DSceneBuilder.ExpandSceneBounds(wMin, wMax, ref sceneMin, ref sceneMax, ref hasBounds);
                    added++;
                }
            }
        }

        return added;
    }
}
