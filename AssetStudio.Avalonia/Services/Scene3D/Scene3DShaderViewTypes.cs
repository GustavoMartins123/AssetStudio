#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

internal enum Scene3DShaderAssetState { Pending, Ready, Unsupported, InvalidTexture }

internal enum Scene3DShaderMeshTier { None, FastUploaded, FullReady, Unsupported, CompactOnly }

internal enum Scene3DUiDispatchPriority
{
    Normal = 0,
    Render = 1,
    Background = 2,
    Input = 3
}

internal static class Scene3DShaderKeyCodec
{
    private const int MaxPartitionedMeshIndex = (int.MaxValue - 2) / 2;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SessionShaderMeshKey(int meshIndex)
    {
        if ((uint)meshIndex > (uint)MaxPartitionedMeshIndex)
        {
            throw new ArgumentOutOfRangeException(nameof(meshIndex), meshIndex, "Mesh index exceeds partitioned negative Int32 key space.");
        }
        return -((meshIndex << 1) + 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AnimatedShaderMeshKey(int itemIndex)
    {
        if ((uint)itemIndex > (uint)MaxPartitionedMeshIndex)
        {
            throw new ArgumentOutOfRangeException(nameof(itemIndex), itemIndex, "Item index exceeds partitioned negative Int32 key space.");
        }
        return -((itemIndex << 1) + 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSessionShaderMeshKey(int key) => key < 0 && ((-(long)key) & 1L) == 1L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAnimatedShaderMeshKey(int key) => key < 0 && ((-(long)key) & 1L) == 0L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryDecodeSessionShaderMeshKey(int key, out int meshIndex)
    {
        if (key < 0)
        {
            long mag = -(long)key;
            if ((mag & 1L) == 1L)
            {
                long decoded = (mag - 1L) >> 1;
                if (decoded <= MaxPartitionedMeshIndex)
                {
                    meshIndex = (int)decoded;
                    return true;
                }
            }
        }
        meshIndex = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryDecodeAnimatedShaderMeshKey(int key, out int itemIndex)
    {
        if (key < 0)
        {
            long mag = -(long)key;
            if ((mag & 1L) == 0L && mag >= 2L)
            {
                long decoded = (mag - 2L) >> 1;
                if (decoded <= MaxPartitionedMeshIndex)
                {
                    itemIndex = (int)decoded;
                    return true;
                }
            }
        }
        itemIndex = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LiveOverrideFallbackMaterialKey(int itemIndex) => -(itemIndex + 1);
}

internal sealed class Scene3DShaderDeviceInitializationException(string message, Exception innerException)
    : InvalidOperationException(message, innerException);

internal readonly record struct Scene3DReflectionProbeBounds(
    Vector3 BoxMinUnity,
    Vector3 BoxMaxUnity,
    Vector3 WorldPositionUnity,
    int Importance,
    Quaternion WorldToProbeRotationUnity = default,
    float BlendDistance = 1f);

internal readonly record struct Scene3DDualReflectionProbeSelection(
    int PrimaryIndex,
    int SecondaryIndex,
    float BlendWeight);

internal readonly record struct Scene3DFallbackTextureMetadata(
    int Width,
    int Height,
    bool HasTransparentPixels,
    bool PreserveAlpha,
    bool HasSrgbGpu,
    bool HasLinearGpu,
    int Version);

internal readonly record struct Scene3DFallbackMaterialTextureSignature(
    int BaseTexVersion,
    int NormalTexVersion,
    int MaskTexVersion,
    int EmissionTexVersion,
    int HdrpTexVersion,
    int DetailAlbedoTexVersion,
    int DetailNormalTexVersion,
    int HeightTexVersion);

internal sealed class Scene3DStreamTextureUsageMap(
    Scene3DPreviewSnapshot snapshot,
    HashSet<int> srgbIndices,
    HashSet<int> linearIndices,
    HashSet<int> baseMapIndices,
    HashSet<int> preserveAlphaIndices)
{
    public Scene3DPreviewSnapshot Snapshot { get; } = snapshot;
    public HashSet<int> SrgbIndices { get; } = srgbIndices;
    public HashSet<int> LinearIndices { get; } = linearIndices;
    public HashSet<int> BaseMapIndices { get; } = baseMapIndices;
    public HashSet<int> PreserveAlphaIndices { get; } = preserveAlphaIndices;
}

internal readonly record struct Scene3DRealMaterialVariantKey(
    Scene3DEditKey BaseKey,
    string TerrainDataId,
    bool Uses2DRenderer,
    bool IsLightmapped,
    bool HasDirLightmap,
    bool HasShadowMask,
    int RendererIndex = -1,
    RenderPathKind RenderingPath = RenderPathKind.Unknown,
    int QualityLevel = -1,
    BuildTarget Platform = BuildTarget.NoTarget,
    bool IsLwrp = false,
    int SupportedLitShaderMode = -1,
    string EffectivePipelineSignature = "");

internal readonly record struct Scene3DShaderMaterialPrepWork(
    int MaterialKey,
    Scene3DRenderItem Item,
    Scene3DShaderPrepareOptions PrepareOptions);

internal readonly record struct Scene3DShaderMeshPrepWork(
    int MeshIndex,
    string ItemName,
    string MeshSourceFileName,
    Scene3DMeshGeometryPayload? FallbackPayload,
    bool RequiresFullAttributes = false);

internal readonly record struct Scene3DShaderMaterialPrepOutcome(
    int MaterialKey,
    Scene3DShaderAssetState State,
    bool IsAnimated,
    bool RequiresFullMeshAttributes = false);

internal readonly record struct Scene3DSourceMeshGroupKey(string FileLeafUpper, long PathId);

internal sealed class Scene3DShaderMaterialMeshIndex(
    Dictionary<int, int[]> activeMeshesByMaterialKey,
    Dictionary<int, int[]> allMeshesByMaterialKey,
    Dictionary<int, int[]> materialsByMeshIndex,
    HashSet<int> activeMeshIndices,
    Dictionary<Scene3DSourceMeshGroupKey, int[]>? slicesBySourceMesh = null)
{
    public Dictionary<int, int[]> ActiveMeshesByMaterialKey { get; } = activeMeshesByMaterialKey;
    public Dictionary<int, int[]> AllMeshesByMaterialKey { get; } = allMeshesByMaterialKey;
    public Dictionary<int, int[]> MaterialsByMeshIndex { get; } = materialsByMeshIndex;
    public HashSet<int> ActiveMeshIndices { get; } = activeMeshIndices;
    public Dictionary<Scene3DSourceMeshGroupKey, int[]>? SlicesBySourceMesh { get; } = slicesBySourceMesh;
}

internal sealed class Scene3DShaderWaveSelectionResult(
    List<Scene3DShaderMaterialPrepWork> waveMaterials,
    List<Scene3DShaderMeshPrepWork> waveMeshes,
    List<int> consumedUrgentMeshUpgrades,
    int nextIndex,
    bool hasMore)
{
    public List<Scene3DShaderMaterialPrepWork> WaveMaterials { get; } = waveMaterials;
    public List<Scene3DShaderMeshPrepWork> WaveMeshes { get; } = waveMeshes;
    public List<int> ConsumedUrgentMeshUpgrades { get; } = consumedUrgentMeshUpgrades;
    public int NextIndex { get; } = nextIndex;
    public bool HasMore { get; } = hasMore;
}

internal sealed class Scene3DPagedTable<T>
{
    public const int PageSize = 16384;
    private const int PageShift = 14;
    private const int PageMask = PageSize - 1;

    private readonly object _allocLock = new();
    private readonly T _defaultValue;
    private readonly bool _hasNonDefaultFill;
    private T[]?[] _pages;

    public Scene3DPagedTable(int initialPageCapacity = 0, T defaultValue = default!, bool fillNewPages = false)
    {
        _defaultValue = defaultValue;
        _hasNonDefaultFill = fillNewPages;
        _pages = initialPageCapacity > 0 ? new T[]?[initialPageCapacity] : Array.Empty<T[]?>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get(int index)
    {
        if (index < 0)
        {
            return _defaultValue;
        }
        var pages = Volatile.Read(ref _pages);
        int pageIndex = index >> PageShift;
        if ((uint)pageIndex >= (uint)pages.Length)
        {
            return _defaultValue;
        }
        var page = Volatile.Read(ref pages[pageIndex]);
        return page != null ? page[index & PageMask] : _defaultValue;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(int index, T value)
    {
        if (index < 0)
        {
            return;
        }
        int pageIndex = index >> PageShift;
        var pages = Volatile.Read(ref _pages);
        T[]? page = (uint)pageIndex < (uint)pages.Length ? Volatile.Read(ref pages[pageIndex]) : null;
        if (page == null)
        {
            page = EnsurePage(pageIndex);
        }
        page[index & PageMask] = value;
    }

    private T[] EnsurePage(int pageIndex)
    {
        lock (_allocLock)
        {
            var pages = _pages;
            if (pageIndex >= pages.Length)
            {
                int nextSize = Math.Max(pageIndex + 1, pages.Length == 0 ? 4 : pages.Length * 2);
                var resized = new T[]?[nextSize];
                if (pages.Length > 0)
                {
                    Array.Copy(pages, resized, pages.Length);
                }
                pages = resized;
                Volatile.Write(ref _pages, resized);
            }

            var page = pages[pageIndex];
            if (page == null)
            {
                page = new T[PageSize];
                if (_hasNonDefaultFill)
                {
                    Array.Fill(page, _defaultValue);
                }
                Volatile.Write(ref pages[pageIndex], page);
            }
            return page;
        }
    }
}

internal sealed class Scene3DPagedByteFlags
{
    public const int PageSize = 16384;
    private const int PageShift = 14;
    private const int PageMask = PageSize - 1;

    private byte[]?[] _pages = Array.Empty<byte[]?>();

    public void OrFlag(int index, byte flag)
    {
        if (index < 0)
        {
            return;
        }
        int pageIndex = index >> PageShift;
        if (pageIndex >= _pages.Length)
        {
            int nextSize = Math.Max(pageIndex + 1, _pages.Length == 0 ? 4 : _pages.Length * 2);
            Array.Resize(ref _pages, nextSize);
        }
        var page = _pages[pageIndex];
        if (page == null)
        {
            page = new byte[PageSize];
            _pages[pageIndex] = page;
        }
        page[index & PageMask] |= flag;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Get(int index)
    {
        if (index < 0)
        {
            return 0;
        }
        var pages = _pages;
        int pageIndex = index >> PageShift;
        if ((uint)pageIndex >= (uint)pages.Length)
        {
            return 0;
        }
        var page = pages[pageIndex];
        return page != null ? page[index & PageMask] : (byte)0;
    }
}

internal sealed class Scene3DPagedBitSet
{
    public const int BitsPerPage = 16384;
    private const int PageShift = 14;
    private const int PageMask = BitsPerPage - 1;
    private const int WordsPerPage = BitsPerPage / 64;

    private ulong[]?[] _pages = Array.Empty<ulong[]?>();

    public void Set(int index)
    {
        if (index < 0)
        {
            return;
        }
        int pageIndex = index >> PageShift;
        if (pageIndex >= _pages.Length)
        {
            int nextSize = Math.Max(pageIndex + 1, _pages.Length == 0 ? 4 : _pages.Length * 2);
            Array.Resize(ref _pages, nextSize);
        }
        var page = _pages[pageIndex];
        if (page == null)
        {
            page = new ulong[WordsPerPage];
            _pages[pageIndex] = page;
        }
        int offset = index & PageMask;
        page[offset >> 6] |= 1UL << (offset & 63);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(int index)
    {
        if (index < 0)
        {
            return false;
        }
        var pages = _pages;
        int pageIndex = index >> PageShift;
        if ((uint)pageIndex >= (uint)pages.Length)
        {
            return false;
        }
        var page = pages[pageIndex];
        if (page == null)
        {
            return false;
        }
        int offset = index & PageMask;
        return (page[offset >> 6] & (1UL << (offset & 63))) != 0UL;
    }
}

internal sealed class Scene3DShaderItemDenseCache
{
    public const int UncachedProbe = -2;
    private const int ContiguousFlatArrayLimit = 1_048_576;
    private static readonly Scene3DDualReflectionProbeSelection UncachedSelection = new(UncachedProbe, -1, 1f);

    private readonly Scene3DPagedTable<int>? _pagedMaterialKeys;
    private readonly Scene3DPagedTable<Scene3DDualReflectionProbeSelection>? _pagedProbesNoRot;
    private readonly Scene3DPagedTable<Scene3DDualReflectionProbeSelection>? _pagedProbesWithRot;

    public Scene3DShaderItemDenseCache(
        Scene3DPreviewSnapshot snapshot,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        Scene3DReflectionProbeBounds[] reflectionProbes,
        SceneMaterialVariants variants,
        string effectivePipelineSignature = "")
    {
        Snapshot = snapshot;
        DeclaredLightmaps = declaredLightmaps;
        Uses2DRenderer = uses2DRenderer;
        ReflectionProbes = reflectionProbes;
        Variants = variants;
        EffectivePipelineSignature = effectivePipelineSignature ?? string.Empty;

        int maxIndex = -1;
        var snapshotItems = snapshot.Items;
        if (snapshot.Environment?.HighlightEffects is { Count: > 0 } effects)
            HighlightBindings = new SceneHighlightBindings(effects);
        for (int i = 0; i < snapshotItems.Count; i++)
        {
            var item = snapshotItems[i];
            if (item != null && HighlightBindings != null)
                HighlightBindings.Bind(item, snapshot.UniqueMeshes);
            if (item != null && item.Index > maxIndex)
            {
                maxIndex = item.Index;
            }
        }

        if (maxIndex >= 0 && maxIndex < ContiguousFlatArrayLimit)
        {
            int length = maxIndex + 1;
            RealMaterialKeys = new int[length];
            StaticDualProbesNoRot = new Scene3DDualReflectionProbeSelection[length];
            StaticDualProbesWithRot = new Scene3DDualReflectionProbeSelection[length];
            Array.Fill(StaticDualProbesNoRot, UncachedSelection);
            Array.Fill(StaticDualProbesWithRot, UncachedSelection);
        }
        else
        {
            RealMaterialKeys = Array.Empty<int>();
            StaticDualProbesNoRot = Array.Empty<Scene3DDualReflectionProbeSelection>();
            StaticDualProbesWithRot = Array.Empty<Scene3DDualReflectionProbeSelection>();
            _pagedMaterialKeys = new Scene3DPagedTable<int>();
            _pagedProbesNoRot = new Scene3DPagedTable<Scene3DDualReflectionProbeSelection>(defaultValue: UncachedSelection, fillNewPages: true);
            _pagedProbesWithRot = new Scene3DPagedTable<Scene3DDualReflectionProbeSelection>(defaultValue: UncachedSelection, fillNewPages: true);
        }
    }

    public Scene3DPreviewSnapshot Snapshot { get; }
    internal SceneHighlightBindings? HighlightBindings { get; }
    public FrozenDictionary<int, Scene3DLightmapEntry> DeclaredLightmaps { get; }
    public bool Uses2DRenderer { get; }
    public string EffectivePipelineSignature { get; }
    public Scene3DReflectionProbeBounds[] ReflectionProbes { get; }
    public SceneMaterialVariants Variants { get; }
    public int[] RealMaterialKeys { get; }
    public Scene3DDualReflectionProbeSelection[] StaticDualProbesNoRot { get; }
    public Scene3DDualReflectionProbeSelection[] StaticDualProbesWithRot { get; }
    public bool UsesPagedTables => _pagedMaterialKeys != null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetRealMaterialKey(int itemIndex)
    {
        if (itemIndex < 0)
        {
            return 0;
        }
        var flat = RealMaterialKeys;
        if ((uint)itemIndex < (uint)flat.Length)
        {
            return flat[itemIndex];
        }
        return _pagedMaterialKeys != null ? _pagedMaterialKeys.Get(itemIndex) : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetRealMaterialKey(int itemIndex, int materialKey)
    {
        if (itemIndex < 0)
        {
            return;
        }
        var flat = RealMaterialKeys;
        if ((uint)itemIndex < (uint)flat.Length)
        {
            flat[itemIndex] = materialKey;
            return;
        }
        _pagedMaterialKeys?.Set(itemIndex, materialKey);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Scene3DDualReflectionProbeSelection GetStaticDualProbe(int itemIndex, bool useProbeRotation)
    {
        if (itemIndex < 0)
        {
            return UncachedSelection;
        }
        var flat = useProbeRotation ? StaticDualProbesWithRot : StaticDualProbesNoRot;
        if ((uint)itemIndex < (uint)flat.Length)
        {
            return flat[itemIndex];
        }
        var paged = useProbeRotation ? _pagedProbesWithRot : _pagedProbesNoRot;
        return paged != null ? paged.Get(itemIndex) : UncachedSelection;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetStaticDualProbe(int itemIndex, bool useProbeRotation, Scene3DDualReflectionProbeSelection selection)
    {
        if (itemIndex < 0)
        {
            return;
        }
        var flat = useProbeRotation ? StaticDualProbesWithRot : StaticDualProbesNoRot;
        if ((uint)itemIndex < (uint)flat.Length)
        {
            flat[itemIndex] = selection;
            return;
        }
        var paged = useProbeRotation ? _pagedProbesWithRot : _pagedProbesNoRot;
        paged?.Set(itemIndex, selection);
    }
}

internal sealed class Scene3DShaderDrawStateSnapshot
{
    public const byte MaterialFlagReady = 1;
    public const byte MaterialFlagAnimated = 2;
    public const byte MaterialFlagFullMesh = 4;
    private const byte MeshFlagReady = 1;
    private const byte MeshFlagFastUploaded = 2;
    private const byte MeshFlagSessionUploaded = 4;

    public static readonly Scene3DShaderDrawStateSnapshot Empty = new(
        new Dictionary<int, Scene3DShaderAssetState>(),
        new HashSet<int>(),
        new HashSet<int>(),
        new HashSet<int>(),
        new HashSet<int>(),
        new HashSet<int>(),
        new HashSet<int>(),
        new HashSet<int>(),
        new HashSet<int>(),
        new HashSet<int>(),
        environmentLoadCompleted: false,
        FrozenDictionary<int, Scene3DLightmapEntry>.Empty,
        Array.Empty<Scene3DReflectionProbeBounds>());

    private readonly Scene3DPagedByteFlags _materialFlagsPaged;
    private readonly Scene3DPagedByteFlags _meshFlagsPaged;
    private readonly Scene3DPagedBitSet _uploadedAnimatedMeshesPaged;
    private readonly Scene3DPagedBitSet _validLightmapsPaged;

    public Scene3DShaderDrawStateSnapshot(
        Dictionary<int, Scene3DShaderAssetState> materialStates,
        HashSet<int> animatedMaterials,
        HashSet<int> fastUploadedMeshes,
        HashSet<int> fullMeshMaterials,
        HashSet<int> readyLiveOverrideMaterials,
        HashSet<int> readyMeshes,
        HashSet<int> uploadedSessionMeshes,
        HashSet<int> uploadedAnimatedMeshes,
        HashSet<int> validLightmaps,
        HashSet<int> failedLightmaps,
        bool environmentLoadCompleted,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        Scene3DReflectionProbeBounds[] reflectionProbes,
        SceneMaterialVariants? variants = null)
    {
        MaterialStates = materialStates;
        AnimatedMaterials = animatedMaterials;
        FastUploadedMeshes = fastUploadedMeshes;
        FullMeshMaterials = fullMeshMaterials;
        ReadyLiveOverrideMaterials = readyLiveOverrideMaterials;
        ReadyMeshes = readyMeshes;
        UploadedSessionMeshes = uploadedSessionMeshes;
        UploadedAnimatedMeshes = uploadedAnimatedMeshes;
        ValidLightmaps = validLightmaps;
        FailedLightmaps = failedLightmaps;
        EnvironmentLoadCompleted = environmentLoadCompleted;
        DeclaredLightmaps = declaredLightmaps;
        ReflectionProbes = reflectionProbes;
        Variants = variants ?? new SceneMaterialVariants();
        HasAnyRenderablePair = (materialStates.ContainsValue(Scene3DShaderAssetState.Ready)
            || readyLiveOverrideMaterials.Count > 0)
            && (readyMeshes.Count > 0 || uploadedSessionMeshes.Count > 0 || uploadedAnimatedMeshes.Count > 0);

        _materialFlagsPaged = BuildPagedMaterialFlags(materialStates, animatedMaterials, fullMeshMaterials);
        _meshFlagsPaged = BuildPagedMeshFlags(readyMeshes, fastUploadedMeshes, uploadedSessionMeshes);
        _uploadedAnimatedMeshesPaged = BuildPagedBitSet(uploadedAnimatedMeshes);
        _validLightmapsPaged = BuildPagedBitSet(validLightmaps);
    }

    private static Scene3DPagedByteFlags BuildPagedMaterialFlags(
        Dictionary<int, Scene3DShaderAssetState> materialStates,
        HashSet<int> animatedMaterials,
        HashSet<int> fullMeshMaterials)
    {
        var flags = new Scene3DPagedByteFlags();
        foreach (var kvp in materialStates)
        {
            if (kvp.Key >= 0 && kvp.Value == Scene3DShaderAssetState.Ready)
            {
                flags.OrFlag(kvp.Key, MaterialFlagReady);
            }
        }
        foreach (int key in animatedMaterials)
        {
            if (key >= 0)
            {
                flags.OrFlag(key, MaterialFlagAnimated);
            }
        }
        foreach (int key in fullMeshMaterials)
        {
            if (key >= 0)
            {
                flags.OrFlag(key, MaterialFlagFullMesh);
            }
        }
        return flags;
    }

    private static Scene3DPagedByteFlags BuildPagedMeshFlags(
        HashSet<int> readyMeshes,
        HashSet<int> fastUploadedMeshes,
        HashSet<int> uploadedSessionMeshes)
    {
        var meshFlags = new Scene3DPagedByteFlags();
        foreach (int key in readyMeshes)
        {
            if (key >= 0)
            {
                meshFlags.OrFlag(key, MeshFlagReady);
            }
        }
        foreach (int key in fastUploadedMeshes)
        {
            if (key >= 0)
            {
                meshFlags.OrFlag(key, MeshFlagFastUploaded);
            }
        }
        foreach (int key in uploadedSessionMeshes)
        {
            if (key >= 0)
            {
                meshFlags.OrFlag(key, MeshFlagSessionUploaded);
            }
        }
        return meshFlags;
    }

    private static Scene3DPagedBitSet BuildPagedBitSet(HashSet<int> indices)
    {
        var set = new Scene3DPagedBitSet();
        foreach (int idx in indices)
        {
            if (idx >= 0)
            {
                set.Set(idx);
            }
        }
        return set;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte GetMaterialFlags(int materialKey)
    {
        if (materialKey >= 0)
        {
            return _materialFlagsPaged.Get(materialKey);
        }
        byte flags = 0;
        if (MaterialStates.TryGetValue(materialKey, out var state) && state == Scene3DShaderAssetState.Ready)
        {
            flags |= MaterialFlagReady;
        }
        if (AnimatedMaterials.Contains(materialKey)) flags |= MaterialFlagAnimated;
        if (FullMeshMaterials.Contains(materialKey)) flags |= MaterialFlagFullMesh;
        return flags;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasUploadedAnimatedMesh(int itemIndex)
    {
        if (UploadedAnimatedMeshes.Count == 0) return false;
        return itemIndex >= 0
            ? _uploadedAnimatedMeshesPaged.Contains(itemIndex)
            : UploadedAnimatedMeshes.Contains(itemIndex);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryResolveMeshKey(int itemIndex, int meshIndex, out int meshKey)
    {
        if (HasUploadedAnimatedMesh(itemIndex))
        {
            meshKey = Scene3DShaderKeyCodec.AnimatedShaderMeshKey(itemIndex);
            return true;
        }
        if (meshIndex >= 0)
        {
            byte f = _meshFlagsPaged.Get(meshIndex);
            if ((f & MeshFlagSessionUploaded) != 0)
            {
                meshKey = Scene3DShaderKeyCodec.SessionShaderMeshKey(meshIndex);
                return true;
            }
            if ((f & MeshFlagReady) != 0)
            {
                meshKey = meshIndex;
                return true;
            }
            meshKey = 0;
            return false;
        }
        if (UploadedSessionMeshes.Count > 0 && UploadedSessionMeshes.Contains(meshIndex))
        {
            meshKey = Scene3DShaderKeyCodec.SessionShaderMeshKey(meshIndex);
            return true;
        }
        if (ReadyMeshes.Contains(meshIndex))
        {
            meshKey = meshIndex;
            return true;
        }
        meshKey = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsFastUploadedMesh(int meshKey)
    {
        if (FastUploadedMeshes.Count == 0) return false;
        return meshKey >= 0
            ? (_meshFlagsPaged.Get(meshKey) & MeshFlagFastUploaded) != 0
            : FastUploadedMeshes.Contains(meshKey);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsValidLightmap(int lightmapIndex)
    {
        if (lightmapIndex < 0 || ValidLightmaps.Count == 0) return false;
        return _validLightmapsPaged.Contains(lightmapIndex);
    }

    public Dictionary<int, Scene3DShaderAssetState> MaterialStates { get; }
    public HashSet<int> AnimatedMaterials { get; }
    public HashSet<int> FastUploadedMeshes { get; }
    public HashSet<int> FullMeshMaterials { get; }
    public HashSet<int> ReadyLiveOverrideMaterials { get; }
    public HashSet<int> ReadyMeshes { get; }
    public HashSet<int> UploadedSessionMeshes { get; }
    public HashSet<int> UploadedAnimatedMeshes { get; }
    public HashSet<int> ValidLightmaps { get; }
    public HashSet<int> FailedLightmaps { get; }
    public bool EnvironmentLoadCompleted { get; }
    public FrozenDictionary<int, Scene3DLightmapEntry> DeclaredLightmaps { get; }
    public Scene3DReflectionProbeBounds[] ReflectionProbes { get; }
    public SceneMaterialVariants Variants { get; }
    public bool HasAnyRenderablePair { get; }
}

internal readonly record struct Scene3DShaderRenderOutcome(
    bool Skipped,
    Scene3DShaderFrame? Frame,
    bool HasAnimatedDraw,
    int Signature,
    int RealDrawCount,
    int FallbackDrawCount,
    bool HasUnconvergedTemporalState = false)
{
    internal long RenderStartTimestamp { get; init; }
    internal long RenderEndTimestamp { get; init; }
    internal long CopyComposeStartTimestamp { get; init; }
    internal long CopyComposeEndTimestamp { get; init; }
    internal ulong GpuFrameId { get; init; }
    internal ulong GpuSubmission { get; init; }
}

internal sealed class Scene3DShaderTransitionGate
{
    private readonly object _sync = new();
    private readonly Action _requestLohCompaction;
    private Task _tailTask = Task.CompletedTask;

    public Scene3DShaderTransitionGate(Action? requestLohCompaction = null)
    {
        _requestLohCompaction = requestLohCompaction ?? RequestNonBlockingLohCompaction;
    }

    public Task CurrentTeardownTask
    {
        get
        {
            lock (_sync)
            {
                return _tailTask;
            }
        }
    }

    public Task EnqueueTeardown(
        Action? clearPending,
        Action? disposeResources,
        Func<Task>? awaitCompletion,
        bool requestLohCompaction)
    {
        if (clearPending != null)
        {
            try { clearPending(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warning($"Scene shader teardown clearPending failed: {ex.Message}");
            }
        }

        if (disposeResources == null && awaitCompletion == null && !requestLohCompaction)
        {
            return CurrentTeardownTask;
        }

        lock (_sync)
        {
            var previous = _tailTask;
            var next = Task.Run(() => RunSerializedTeardownAsync(previous, disposeResources, awaitCompletion, requestLohCompaction));
            _tailTask = next;
            return next;
        }
    }

    public Task ScheduleAfterTeardownAsync(
        Task? teardownTask,
        CancellationToken cancellationToken,
        Action onReady)
    {
        ArgumentNullException.ThrowIfNull(onReady);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        var waitTask = teardownTask ?? CurrentTeardownTask;
        if (waitTask.IsCompleted)
        {
            if (waitTask.IsFaulted && waitTask.Exception != null)
            {
                LogTeardownFault(waitTask.Exception, "Scene shader teardown wait failed");
            }
            if (!cancellationToken.IsCancellationRequested)
            {
                onReady();
            }
            return Task.CompletedTask;
        }

        return AwaitAfterTeardownAsync(waitTask, cancellationToken, onReady);
    }

    private static async Task AwaitAfterTeardownAsync(
        Task waitTask,
        CancellationToken cancellationToken,
        Action onReady)
    {
        try
        {
            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            Logger.Warning("Scene shader teardown wait was cancelled before completion.");
        }
        catch (Exception ex)
        {
            Logger.Warning($"Scene shader teardown wait failed: {ex.Message}");
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            onReady();
        }
    }

    public void DrainSynchronous(TimeSpan timeout)
    {
        var current = CurrentTeardownTask;
        if (current.IsCompleted)
        {
            if (current.IsFaulted && current.Exception != null)
            {
                LogTeardownFault(current.Exception, "Scene shader synchronous teardown drain failed");
            }
            return;
        }

        if (SynchronizationContext.Current != null)
        {
            AsyncTaskObserver.Observe(current, "SceneShaderTransitionGate.DeferredDrain");
            return;
        }

        try { current.Wait(timeout); }
        catch (AggregateException ex)
        {
            LogTeardownFault(ex, "Scene shader synchronous teardown drain failed");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning($"Scene shader synchronous teardown drain failed: {ex.Message}");
        }
    }

    private async Task RunSerializedTeardownAsync(
        Task previous,
        Action? disposeResources,
        Func<Task>? awaitCompletion,
        bool requestLohCompaction)
    {
        if (!previous.IsCompleted)
        {
            try { await previous.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warning($"Previous scene shader teardown failed: {ex.Message}");
            }
        }

        if (disposeResources != null)
        {
            try { disposeResources(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warning($"Scene shader teardown resource disposal failed: {ex.Message}");
            }
        }
        if (awaitCompletion != null)
        {
            try { await awaitCompletion().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warning($"Scene shader teardown completion await failed: {ex.Message}");
            }
        }
        if (requestLohCompaction)
        {
            try { _requestLohCompaction(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warning($"Scene shader teardown LOH compaction failed: {ex.Message}");
            }
        }
    }

    private static void LogTeardownFault(AggregateException aggregate, string context)
    {
        var flattened = aggregate.Flatten();
        for (int i = 0; i < flattened.InnerExceptions.Count; i++)
        {
            var inner = flattened.InnerExceptions[i];
            if (inner is not OperationCanceledException)
            {
                Logger.Warning($"{context}: {inner.Message}");
            }
        }
    }

    internal static void RequestNonBlockingLohCompaction()
    {
        BigArrayPool<byte>.TrimLargeBuffers();
        BigArrayPool<System.Numerics.Vector4>.TrimLargeBuffers();
        BigArrayPool<float>.TrimLargeBuffers();
        BigArrayPool<uint>.TrimLargeBuffers();
    }
}

internal sealed class Scene3DShaderResizeDebouncer
{
    public const double DefaultDebounceMs = 65.0;

    private readonly double _debounceMs;
    private int _lastRenderedWidth;
    private int _lastRenderedHeight;
    private int _lastObservedWidth;
    private int _lastObservedHeight;
    private double _lastSizeChangeTimeMs = double.NaN;
    private bool _continuousDragActive;

    public Scene3DShaderResizeDebouncer(double debounceMs = DefaultDebounceMs)
    {
        _debounceMs = double.IsFinite(debounceMs) && debounceMs >= 0.0 ? debounceMs : DefaultDebounceMs;
    }

    public bool IsResizePending => _continuousDragActive;

    public void Reset()
    {
        _lastRenderedWidth = 0;
        _lastRenderedHeight = 0;
        _lastObservedWidth = 0;
        _lastObservedHeight = 0;
        _lastSizeChangeTimeMs = double.NaN;
        _continuousDragActive = false;
    }

    public bool ShouldDeferResize(int pixelWidth, int pixelHeight, double nowMs)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            return false;
        }

        if (_lastRenderedWidth <= 0 || _lastRenderedHeight <= 0)
        {
            _lastObservedWidth = pixelWidth;
            _lastObservedHeight = pixelHeight;
            _continuousDragActive = false;
            return false;
        }

        bool matchesLastRendered = pixelWidth == _lastRenderedWidth && pixelHeight == _lastRenderedHeight;
        bool sizeChangedSinceLastObserved = pixelWidth != _lastObservedWidth || pixelHeight != _lastObservedHeight;

        if (sizeChangedSinceLastObserved)
        {
            bool changedWithinWindow = !double.IsNaN(_lastSizeChangeTimeMs)
                && (nowMs - _lastSizeChangeTimeMs) >= 0.0
                && (nowMs - _lastSizeChangeTimeMs) < _debounceMs;
            _lastObservedWidth = pixelWidth;
            _lastObservedHeight = pixelHeight;
            _lastSizeChangeTimeMs = nowMs;

            if (changedWithinWindow && !matchesLastRendered)
            {
                _continuousDragActive = true;
                return true;
            }

            _continuousDragActive = false;
            return false;
        }

        if (matchesLastRendered)
        {
            _continuousDragActive = false;
            return false;
        }

        if (_continuousDragActive)
        {
            double elapsed = double.IsNaN(_lastSizeChangeTimeMs)
                ? double.PositiveInfinity
                : (nowMs - _lastSizeChangeTimeMs);
            if (elapsed >= 0.0 && elapsed < _debounceMs)
            {
                return true;
            }

            _continuousDragActive = false;
        }

        return false;
    }

    public void MarkRenderScheduled(int pixelWidth, int pixelHeight, double nowMs)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            return;
        }

        if (_lastObservedWidth <= 0 || _lastObservedHeight <= 0)
        {
            _lastObservedWidth = pixelWidth;
            _lastObservedHeight = pixelHeight;
        }

        bool targetSizeChanged = _lastRenderedWidth > 0 && _lastRenderedHeight > 0
            && (pixelWidth != _lastRenderedWidth || pixelHeight != _lastRenderedHeight);
        if (targetSizeChanged && double.IsNaN(_lastSizeChangeTimeMs))
        {
            _lastSizeChangeTimeMs = nowMs;
        }

        _lastRenderedWidth = pixelWidth;
        _lastRenderedHeight = pixelHeight;
        if (pixelWidth == _lastObservedWidth && pixelHeight == _lastObservedHeight)
        {
            _continuousDragActive = false;
        }
    }
}

internal sealed class Scene3DShaderRecycleResetState(Scene3DShaderViewWorker worker)
{
    public Scene3DShaderViewWorker Worker { get; } = worker;
    public bool Canceled { get; set; }
    public Exception? Fault { get; set; }
}

internal sealed class Scene3DScopedLazyResolveSession : IDisposable
{
    private readonly AssetsManager _assetsManager;
    private readonly Func<string, string?> _resolveDiskPath;
    private readonly Func<Scene3DShaderAssetSession?> _getActiveAssetSession;
    private readonly Func<Scene3DUniqueMesh, Mesh?> _resolveMeshInMemory;
    private readonly Func<string, long, TerrainData?> _resolveTerrainInMemory;
    private readonly CancellationToken _cancellationToken;
    private readonly string? _referrerOriginalPath;
    private readonly object _sessionLock = new();
    private Scene3DShaderAssetSession? _ephemeralSession;
    private IDisposable? _terrainCacheScope;
    private int _disposed;

    public Scene3DScopedLazyResolveSession(
        AssetsManager assetsManager,
        Func<string, string?> resolveDiskPath,
        Func<Scene3DShaderAssetSession?> getActiveAssetSession,
        Func<Scene3DUniqueMesh, Mesh?> resolveMeshInMemory,
        Func<string, long, TerrainData?> resolveTerrainInMemory,
        CancellationToken cancellationToken,
        string? referrerOriginalPath = null)
    {
        _assetsManager = assetsManager;
        _resolveDiskPath = resolveDiskPath;
        _getActiveAssetSession = getActiveAssetSession;
        _resolveMeshInMemory = resolveMeshInMemory;
        _resolveTerrainInMemory = resolveTerrainInMemory;
        _cancellationToken = cancellationToken;
        _referrerOriginalPath = referrerOriginalPath;
    }

    public Mesh? ResolveMesh(Scene3DUniqueMesh unique)
    {
        if (unique == null || Volatile.Read(ref _disposed) != 0 || _cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        if (unique.SourceMesh != null)
        {
            return unique.SourceMesh;
        }

        if (unique.TerrainPatch != null || string.IsNullOrWhiteSpace(unique.MeshSourceFileName) || unique.MeshPathId == 0)
        {
            return null;
        }

        var activeSession = _getActiveAssetSession();
        if (activeSession != null && !activeSession.IsDisposed)
        {
            var resolved = activeSession.TryReadMeshEphemeral(unique, _cancellationToken);
            if (resolved != null)
            {
                return resolved;
            }
        }

        var inMemory = _resolveMeshInMemory(unique);
        if (inMemory != null)
        {
            return inMemory;
        }

        if (_cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        if ((activeSession == null || activeSession.IsDisposed) && _assetsManager.LazyLoading)
        {
            var scoped = GetOrCreateEphemeralSession(withTerrainCache: false);
            if (scoped != null)
            {
                return scoped.TryReadMeshEphemeral(unique, _cancellationToken);
            }
        }

        return null;
    }

    public TerrainData? ResolveTerrainData(string sourceFileName, long pathId) =>
        ResolveTerrainData(sourceFileName, originalPath: null, pathId);

    public TerrainData? ResolveTerrainData(string sourceFileName, string? originalPath, long pathId)
    {
        if (string.IsNullOrWhiteSpace(sourceFileName)
            || pathId == 0
            || Volatile.Read(ref _disposed) != 0
            || _cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var activeSession = _getActiveAssetSession();
        if (activeSession != null && !activeSession.IsDisposed)
        {
            var resolved = activeSession.TryReadTerrainDataEphemeral(sourceFileName, originalPath, pathId, _cancellationToken);
            if (resolved != null)
            {
                return resolved;
            }
        }

        var inMemory = _resolveTerrainInMemory(sourceFileName, pathId);
        if (inMemory != null)
        {
            return inMemory;
        }

        if (_cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        if ((activeSession == null || activeSession.IsDisposed) && _assetsManager.LazyLoading)
        {
            var scoped = GetOrCreateEphemeralSession(withTerrainCache: true);
            if (scoped != null)
            {
                return scoped.TryReadTerrainDataEphemeral(sourceFileName, originalPath, pathId, _cancellationToken);
            }
        }

        return null;
    }

    private Scene3DShaderAssetSession? GetOrCreateEphemeralSession(bool withTerrainCache)
    {
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            _ephemeralSession ??= new Scene3DShaderAssetSession(
                _assetsManager,
                _resolveDiskPath,
                maxOpenBundles: 4,
                maxOpenBundleBytes: 64L * 1024 * 1024)
            {
                ReferrerOriginalPath = _referrerOriginalPath
            };

            if (withTerrainCache && _terrainCacheScope == null)
            {
                _terrainCacheScope = _ephemeralSession.BeginTerrainDataCacheScope();
            }

            return _ephemeralSession;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IDisposable? terrainScope;
        Scene3DShaderAssetSession? session;
        lock (_sessionLock)
        {
            terrainScope = _terrainCacheScope;
            _terrainCacheScope = null;
            session = _ephemeralSession;
            _ephemeralSession = null;
        }

        terrainScope?.Dispose();
        session?.Dispose();
    }
}

internal interface ISceneRenderingHost
{
    bool IsClosingOrClosed { get; }
    bool IsWindowMinimized { get; }
    bool IsRenderingPaused { get; }
    bool IsViewportAvailable { get; }
    bool IsSceneModeActive { get; }
    bool IsShaderViewEnabled { get; }
    bool IsShaderViewAvailable { get; }
    bool IsMeshDebugModeActive { get; }
    bool ShowInactiveObjects { get; }
    bool Uses2DRenderer { get; }
    Scene3DCameraInfo? ActiveCameraInfo => null;
    string EffectivePipelineSignature => string.Empty;
    bool EnableShadows { get; }
    bool EnableSkybox { get; }
    bool EnableSceneFog { get; }
    bool IsWalkModeActive { get; }
    bool IsAssetStreamingActive { get; }
    bool IsMeshStreamingActive { get; }
    bool NativeScenePresentationActive { get; set; }
    bool IsGpuPreviewHostVisible { get; set; }
    Scene3DPreviewSnapshot? CurrentSnapshot { get; }
    AssetsManager AssetsManager { get; }
    OpenGlOffscreenContext.Viewport? SharedOpenGlViewport { get; }
    bool SupportsZeroCopyD3D11Interop { get; }
    long? PreferredD3D11AdapterLuid { get; }

    Scene3DDisplayMode GetActiveDisplayMode();
    bool IsCompositeAllowed(Scene3DDisplayMode mode);
    long GetDirtyVersion();
    (int Width, int Height) GetPendingTargetPixelSize();
    Scene3DShaderViewRequest? CaptureViewRequest();
    bool ShouldRetainCpuOccluderMeshes();
    bool IsRequestedVulkanSize(VulkanZeroCopyFramePacket packet);
    bool IsProjectScanComplete();
    string? ActiveSceneSourcePath => null;
    string? ResolveDiskPath(string serializedFileName);

    void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal);
    void StartFrameLoop();
    void EnsureFrameLoopRunning();
    void StopFrameLoop();
    bool IsContinuousNavigationActive => IsWalkModeActive;
    int GetNavigationFrameDelayMs() => IsContinuousNavigationActive ? 0 : -1;
    void ScheduleDeferredPresentRetry(int generation, int delayMs = 8) { }
    void CancelDeferredPresentRetry() { }
    void SetShaderFrame(Scene3DShaderFrame? frame, Matrix4x4? renderedViewProj = null);
    void SetOverlayHostVisible(bool visible);
    void SyncOverlayHostVisibility(bool allowOverlay, bool invalidate = true);
    void ClearVulkanZeroCopyCallbacks();
    void SetGpuHiZActive(bool active);
    void NotifyShaderOptionsChanged();
    void RequestDeferredGlFallbackSyncIfNeeded();
    void SuspendForHiddenTab();
    void ResumeAfterHiddenTab();
    void SetSceneShaderOccluders(Scene3DPreviewSnapshot snapshot, (int MeshIndex, Scene3DOccluderMesh Occluder)[] occluders);
    void SetShaderViewStatusText(string text);

    bool CanPreInitializeGpuSurface(ShaderPreviewBackendKind backend);
    bool IsGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend);
    long? GetGpuSurfaceAdapterLuid(ShaderPreviewBackendKind backend);
    Task<bool> TryPrepareGpuSurfaceAsync(ShaderPreviewBackendKind backend);
    void InvalidatePendingSurfacePresents();
    Task ResetGpuSurfaceImportsAsync();
    Task PrepareGraphicsChangeAsync(Scene3DShaderViewWorker? worker, CancellationToken token) => Task.CompletedTask;
    bool CanRetainViewportPixels => false;
    Scene3DShaderFrame? CaptureViewportSnapshot() => null;
    Task DrainVisibleSurfaceImportsAsync() => ResetGpuSurfaceImportsAsync();
    Task ResetGpuSurfaceAsync();
    Task PresentD3D11FrameAsync(Scene3DShaderFrame frame, long? rendererAdapterLuid, int generation, long presentSeq);
    Task PresentVulkanFrameAsync(VulkanZeroCopyFramePacket packet, Scene3DShaderViewWorker worker, int generation, long presentSeq);
    void StreamTexturesForFallbackEdits(
        Scene3DPreviewSnapshot snapshot,
        Func<bool> shouldCancel,
        Func<int, bool> textureIndexFilter,
        Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>> onTextureBatch,
        Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>> onHighPrecisionTextureBatch,
        CancellationToken cancellationToken);
}
