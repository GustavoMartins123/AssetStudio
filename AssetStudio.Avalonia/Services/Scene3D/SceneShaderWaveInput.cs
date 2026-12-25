#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

internal sealed record SceneShaderWaveInput(
    Scene3DPreviewSnapshot Snapshot,
    Lazy<IReadOnlyList<Scene3DRenderItem>> PreparationOrder,
    IReadOnlyList<Scene3DShaderViewItem> CurrentVisibleItems,
    Scene3DShaderMaterialMeshIndex? ExistingMaterialMeshIndex,
    int StartIndex,
    bool ShowInactiveObjects,
    HashSet<int> KnownMaterialKeys,
    HashSet<int> ReadyMaterialKeys,
    HashSet<int> MaterialsRequiringFullMesh,
    Dictionary<int, Scene3DShaderMeshTier> MeshTiersSnapshot,
    IReadOnlySet<int> UrgentFullMeshUpgrades,
    FrozenDictionary<int, Scene3DLightmapEntry> DeclaredLightmaps,
    bool Uses2DRenderer,
    int EffectiveFogMode,
    bool RetainCpuOccluders,
    int Generation,
    bool MeshStreamingActive,
    bool AssetStreamingActive,
    SceneMaterialVariants Variants,
    Scene3DCameraInfo? ActiveCamera = null,
    SceneMaterialVariants.EffectiveVariantPipelineOptions PipelineOptions = default);

internal sealed class SceneShaderWaveResults(Scene3DShaderMaterialMeshIndex? initialIndex, int startIndex)
{
    public ConcurrentBag<Scene3DShaderMaterialPrepOutcome> MaterialOutcomes { get; } = new();
    public ConcurrentBag<(int MeshIndex, Scene3DShaderMeshTier Tier)> MeshOutcomes { get; } = new();
    public ConcurrentBag<(int MeshIndex, Scene3DOccluderMesh Occluder)> Occluders { get; } = new();
    public ConcurrentBag<int> UnavailableMeshes { get; } = new();
    public List<int>? ConsumedUrgentUpgrades { get; set; }
    public Scene3DShaderMaterialMeshIndex? BuiltMaterialMeshIndex { get; set; } = initialIndex;
    public int HasMoreAfterWave;
    public int NextIndex { get; set; } = startIndex;
    public string? FatalDeviceError;
}
