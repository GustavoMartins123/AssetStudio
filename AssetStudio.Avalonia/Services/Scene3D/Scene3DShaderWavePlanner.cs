#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal static class Scene3DShaderWavePlanner
{
    public static int ResolvePrepConcurrency(bool isAssetStreamingActive, int processorCount)
    {
        int cores = Math.Max(1, processorCount);
        return isAssetStreamingActive
            ? (cores <= 1 ? 1 : Math.Max(2, cores / 2))
            : cores;
    }

    public static bool ShouldUpgradeMeshInPrepWave(
        Scene3DShaderMeshTier currentTier,
        bool itemHasReadyMaterialRequiringFullMesh,
        bool isMeshStreamingActive = false)
    {
        return currentTier switch
        {
            Scene3DShaderMeshTier.None => itemHasReadyMaterialRequiringFullMesh || !isMeshStreamingActive,
            Scene3DShaderMeshTier.FastUploaded => itemHasReadyMaterialRequiringFullMesh,
            _ => false
        };
    }

    public static bool ShouldDeferDrawForFullMeshUpgrade(
        int meshKey,
        int itemMeshIndex,
        bool materialRequiresFullMesh,
        Scene3DShaderMeshTier meshTier,
        bool allowTemporaryRender = false)
    {
        if (allowTemporaryRender)
        {
            return false;
        }
        return meshKey == itemMeshIndex
            && materialRequiresFullMesh
            && meshTier == Scene3DShaderMeshTier.FastUploaded;
    }

    public static bool ShouldDeferDrawForPendingLightmap(
        bool isFallbackPbr,
        int itemLightmapIndex,
        IReadOnlySet<int> validLightmaps,
        IReadOnlyDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        IReadOnlySet<int> failedLightmaps,
        bool environmentLoadCompleted)
    {
        if (isFallbackPbr || itemLightmapIndex < 0)
        {
            return false;
        }

        if (validLightmaps.Contains(itemLightmapIndex))
        {
            return false;
        }

        if (environmentLoadCompleted || failedLightmaps.Contains(itemLightmapIndex))
        {
            return false;
        }

        return declaredLightmaps.ContainsKey(itemLightmapIndex);
    }

    public static bool ShouldScheduleRender(
        bool isStreamingActive,
        bool isImmediateUserOrCameraInput,
        bool hasRenderedUnifiedFrame,
        bool workerRenderBusy,
        double elapsedSinceLastStreamingRenderMs,
        int streamingRedrawIntervalMs = Scene3DShaderViewSessionState.StreamingRedrawIntervalMs)
    {
        if (isImmediateUserOrCameraInput || !hasRenderedUnifiedFrame || !isStreamingActive)
        {
            return true;
        }

        if (workerRenderBusy)
        {
            return false;
        }

        return elapsedSinceLastStreamingRenderMs >= streamingRedrawIntervalMs;
    }

    public static List<List<T>> PartitionBundleWorkGroups<T>(
        IReadOnlyList<List<T>> bundleGroups,
        int maxParallelTasks,
        int minSliceSize = 2)
    {
        var result = new List<List<T>>();
        if (bundleGroups == null || bundleGroups.Count == 0)
        {
            return result;
        }

        int targetTasks = Math.Max(1, maxParallelTasks);
        int minChunk = Math.Max(1, minSliceSize);

        var nonEmpty = new List<List<T>>(bundleGroups.Count);
        for (int i = 0; i < bundleGroups.Count; i++)
        {
            if (bundleGroups[i] is { Count: > 0 } group)
            {
                nonEmpty.Add(group);
            }
        }

        if (nonEmpty.Count == 0)
        {
            return result;
        }

        if (nonEmpty.Count >= targetTasks || targetTasks == 1)
        {
            result.AddRange(nonEmpty);
            return result;
        }

        var slicesPerGroup = ComputeGroupSliceCounts(nonEmpty, targetTasks, minChunk);
        for (int i = 0; i < nonEmpty.Count; i++)
        {
            AppendPartitionedGroup(result, nonEmpty[i], slicesPerGroup[i]);
        }

        return result;
    }

    private static int[] ComputeGroupSliceCounts<T>(List<List<T>> nonEmpty, int targetTasks, int minChunk)
    {
        var slicesPerGroup = new int[nonEmpty.Count];
        Array.Fill(slicesPerGroup, 1);

        int totalSlices = nonEmpty.Count;
        while (totalSlices < targetTasks)
        {
            int bestGroup = -1;
            double bestLoad = 0.0;
            for (int i = 0; i < nonEmpty.Count; i++)
            {
                int nextSliceCount = slicesPerGroup[i] + 1;
                int count = nonEmpty[i].Count;
                if (count < nextSliceCount * minChunk)
                {
                    continue;
                }

                double load = (double)count / slicesPerGroup[i];
                if (load > bestLoad)
                {
                    bestLoad = load;
                    bestGroup = i;
                }
            }

            if (bestGroup < 0)
            {
                break;
            }

            slicesPerGroup[bestGroup]++;
            totalSlices++;
        }

        return slicesPerGroup;
    }

    private static void AppendPartitionedGroup<T>(List<List<T>> result, List<T> group, int slices)
    {
        if (slices <= 1)
        {
            result.Add(group);
            return;
        }

        int baseSize = group.Count / slices;
        int remainder = group.Count % slices;
        int offset = 0;
        for (int s = 0; s < slices; s++)
        {
            int sliceLen = baseSize + (s < remainder ? 1 : 0);
            if (sliceLen <= 0)
            {
                continue;
            }

            var slice = new List<T>(sliceLen);
            for (int k = 0; k < sliceLen; k++)
            {
                slice.Add(group[offset + k]);
            }
            result.Add(slice);
            offset += sliceLen;
        }
    }

    public static T[] FlattenBundleWorkGroups<T>(IReadOnlyList<List<T>> bundleGroups)
    {
        if (bundleGroups == null || bundleGroups.Count == 0)
        {
            return Array.Empty<T>();
        }

        int total = 0;
        for (int i = 0; i < bundleGroups.Count; i++)
        {
            if (bundleGroups[i] != null)
            {
                total += bundleGroups[i].Count;
            }
        }

        if (total == 0)
        {
            return Array.Empty<T>();
        }

        var flattened = new T[total];
        int offset = 0;
        for (int i = 0; i < bundleGroups.Count; i++)
        {
            var group = bundleGroups[i];
            if (group == null || group.Count == 0)
            {
                continue;
            }

            group.CopyTo(flattened, offset);
            offset += group.Count;
        }

        return flattened;
    }

    public static IReadOnlyList<Scene3DShaderViewItem> OrderVisibleShaderItems(
        IReadOnlyList<Scene3DShaderViewItem>? visibleItems)
    {
        if (visibleItems == null || visibleItems.Count == 0)
        {
            return Array.Empty<Scene3DShaderViewItem>();
        }

        if (visibleItems.Count == 1)
        {
            return visibleItems;
        }

        var ordered = new Scene3DShaderViewItem[visibleItems.Count];
        for (int i = 0; i < visibleItems.Count; i++)
        {
            ordered[i] = visibleItems[i];
        }

        Array.Sort(ordered, static (a, b) =>
        {
            int shadowCmp = a.IsShadowOnlyCapture.CompareTo(b.IsShadowOnlyCapture);
            if (shadowCmp != 0)
            {
                return shadowCmp;
            }

            bool aActive = a.Item?.IsActive == true;
            bool bActive = b.Item?.IsActive == true;
            int activeCmp = bActive.CompareTo(aActive);
            if (activeCmp != 0)
            {
                return activeCmp;
            }

            int depth = a.ViewDepth.CompareTo(b.ViewDepth);
            return depth != 0 ? depth : (a.Item?.Index ?? -1).CompareTo(b.Item?.Index ?? -1);
        });
        return ordered;
    }

    public static IReadOnlyList<Scene3DRenderItem> BuildPreparationOrder(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Scene3DShaderViewItem> initialView,
        bool includeInactive = true)
    {
        var order = new List<Scene3DRenderItem>(snapshot.Items.Count);
        var prioritized = new HashSet<int>();
        var orderedInitialView = OrderVisibleShaderItems(initialView);

        for (int i = 0; i < orderedInitialView.Count; i++)
        {
            var item = orderedInitialView[i].Item;
            if (item != null && !item.IsCollider && item.IsActive && prioritized.Add(item.Index))
            {
                order.Add(item);
            }
        }

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            if (item != null && !item.IsCollider && item.IsActive && prioritized.Add(item.Index))
            {
                order.Add(item);
            }
        }

        if (includeInactive)
        {
            for (int i = 0; i < orderedInitialView.Count; i++)
            {
                var item = orderedInitialView[i].Item;
                if (item != null && !item.IsCollider && !item.IsActive && prioritized.Add(item.Index))
                {
                    order.Add(item);
                }
            }

            for (int i = 0; i < snapshot.Items.Count; i++)
            {
                var item = snapshot.Items[i];
                if (item != null && !item.IsCollider && !item.IsActive && prioritized.Add(item.Index))
                {
                    order.Add(item);
                }
            }
        }

        return order;
    }

    public static Scene3DSourceMeshGroupKey CreateSourceMeshGroupKey(Scene3DUniqueMesh uniqueMesh)
    {
        string raw = uniqueMesh.MeshSourceFileName ?? string.Empty;
        string leaf = string.IsNullOrEmpty(raw) ? string.Empty : Path.GetFileName(raw).ToUpperInvariant();
        return new Scene3DSourceMeshGroupKey(leaf, uniqueMesh.MeshPathId);
    }

    public static Dictionary<Scene3DSourceMeshGroupKey, int[]> BuildSourceMeshSliceIndex(Scene3DPreviewSnapshot snapshot)
    {
        var grouped = new Dictionary<Scene3DSourceMeshGroupKey, List<int>>();
        var meshes = snapshot.UniqueMeshes;
        for (int i = 0; i < meshes.Count; i++)
        {
            var um = meshes[i];
            if (um == null || um.MeshPathId == 0 || um.TerrainPatch.HasValue)
            {
                continue;
            }
            var key = CreateSourceMeshGroupKey(um);
            if (!grouped.TryGetValue(key, out var list))
            {
                list = new List<int>(2);
                grouped[key] = list;
            }
            list.Add(i);
        }

        var frozen = new Dictionary<Scene3DSourceMeshGroupKey, int[]>(grouped.Count);
        foreach (var kvp in grouped)
        {
            frozen[kvp.Key] = kvp.Value.ToArray();
        }
        return frozen;
    }

    public static Scene3DShaderMaterialMeshIndex BuildMaterialMeshIndex(
        IReadOnlyList<Scene3DRenderItem> orderedItems,
        int uniqueMeshCount,
        Func<Scene3DRenderItem, (bool HasKey, int MaterialKey)> resolveMaterialKey,
        Scene3DPreviewSnapshot? snapshot = null)
    {
        var activeByMat = new Dictionary<int, HashSet<int>>();
        var allByMat = new Dictionary<int, HashSet<int>>();
        var matsByMesh = new Dictionary<int, HashSet<int>>();
        var activeMeshes = new HashSet<int>();

        for (int i = 0; i < orderedItems.Count; i++)
        {
            var item = orderedItems[i];
            if (item == null || item.IsCollider || (uint)item.MeshIndex >= (uint)uniqueMeshCount)
            {
                continue;
            }

            if (item.IsActive)
            {
                activeMeshes.Add(item.MeshIndex);
            }

            var (hasKey, matKey) = resolveMaterialKey(item);
            if (!hasKey || matKey == 0)
            {
                continue;
            }

            AddToIndexSet(allByMat, matKey, item.MeshIndex);
            if (item.IsActive)
            {
                AddToIndexSet(activeByMat, matKey, item.MeshIndex);
            }
            AddToIndexSet(matsByMesh, item.MeshIndex, matKey);
        }

        return new Scene3DShaderMaterialMeshIndex(
            FreezeSetMap(activeByMat),
            FreezeSetMap(allByMat),
            FreezeSetMap(matsByMesh),
            activeMeshes,
            snapshot != null ? BuildSourceMeshSliceIndex(snapshot) : null);
    }

    private static void AddToIndexSet(Dictionary<int, HashSet<int>> map, int key, int value)
    {
        if (!map.TryGetValue(key, out var set))
        {
            set = new HashSet<int>();
            map[key] = set;
        }
        set.Add(value);
    }

    private static Dictionary<int, int[]> FreezeSetMap(Dictionary<int, HashSet<int>> src)
    {
        var frozen = new Dictionary<int, int[]>(src.Count);
        foreach (var kvp in src)
        {
            var arr = new int[kvp.Value.Count];
            kvp.Value.CopyTo(arr);
            frozen[kvp.Key] = arr;
        }
        return frozen;
    }

    public static int QueueUrgentFullMeshUpgradesForMaterials(
        IEnumerable<int> materialKeysRequiringFullMesh,
        Scene3DShaderMaterialMeshIndex? materialMeshIndex,
        IReadOnlyDictionary<int, Scene3DShaderMeshTier> meshTiers,
        ISet<int> urgentFullMeshUpgrades,
        bool includeInactive)
    {
        if (materialMeshIndex == null)
        {
            return 0;
        }

        var lookup = includeInactive
            ? materialMeshIndex.AllMeshesByMaterialKey
            : materialMeshIndex.ActiveMeshesByMaterialKey;
        int added = 0;
        foreach (int matKey in materialKeysRequiringFullMesh)
        {
            if (!lookup.TryGetValue(matKey, out var meshIndices))
            {
                continue;
            }

            for (int i = 0; i < meshIndices.Length; i++)
            {
                int meshIdx = meshIndices[i];
                var tier = meshTiers.GetValueOrDefault(meshIdx, Scene3DShaderMeshTier.None);
                if (tier is Scene3DShaderMeshTier.None or Scene3DShaderMeshTier.FastUploaded
                    && urgentFullMeshUpgrades.Add(meshIdx))
                {
                    added++;
                }
            }
        }

        return added;
    }

    public static Scene3DShaderWaveSelectionResult SelectPrepWave(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Scene3DRenderItem> orderedItems,
        IReadOnlyList<Scene3DShaderViewItem>? currentVisibleItems,
        int startIndex,
        bool includeInactive,
        bool meshStreamingActive,
        HashSet<int> knownMaterialKeys,
        HashSet<int> readyMaterialKeys,
        HashSet<int> materialsRequiringFullMesh,
        IReadOnlyDictionary<int, Scene3DShaderMeshTier> meshTiers,
        IReadOnlySet<int> urgentFullMeshUpgrades,
        Func<Scene3DRenderItem, (bool HasKey, int MaterialKey, bool IsLightmapped, bool HasDirLightmap, bool HasShadowMask)> resolveMaterialKey,
        Func<int, Scene3DMeshGeometryPayload?> resolveFallbackPayload,
        int effectiveFogMode,
        bool uses2DRenderer,
        int materialWaveLimit = Scene3DShaderViewSessionState.PrepWaveLimit,
        int meshWaveLimit = Scene3DShaderViewSessionState.MeshWaveLimit,
        CancellationToken prepToken = default,
        Scene3DShaderMaterialMeshIndex? materialMeshIndex = null,
        SceneStreamingPriorityController? priorityController = null)
    {
        var context = new WaveSelectionContext(
            snapshot,
            orderedItems,
            includeInactive,
            meshStreamingActive,
            knownMaterialKeys,
            readyMaterialKeys,
            materialsRequiringFullMesh,
            meshTiers,
            urgentFullMeshUpgrades,
            resolveMaterialKey,
            resolveFallbackPayload,
            effectiveFogMode,
            uses2DRenderer,
            materialWaveLimit,
            meshWaveLimit,
            startIndex,
            prepToken,
            materialMeshIndex,
            priorityController);

        var orderedVisible = priorityController != null
            ? priorityController.OrderVisibleShaderItems(currentVisibleItems)
            : OrderVisibleShaderItems(currentVisibleItems);
        context.SelectUrgentUpgrades(orderedVisible);
        context.SelectVisibleItems(orderedVisible);
        int nextIndex = context.SelectOrderedItems(startIndex);

        return new Scene3DShaderWaveSelectionResult(
            context.WaveMaterials,
            context.WaveMeshes,
            context.ConsumedUrgent,
            nextIndex,
            context.HasMore);
    }

    public static async Task RunPrepWaveWithGuaranteedCompletionAsync(
        Func<Task> waveWork,
        Action<bool, Exception?> postCompletion)
    {
        bool canceled = false;
        Exception? unhandledError = null;
        try
        {
            await waveWork().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            unhandledError = ex;
        }
        finally
        {
            postCompletion(canceled, unhandledError);
        }
    }

    public static string ResolveMaterialWaveBundleKey(Scene3DShaderAssetSession session, Scene3DRenderItem item)
    {
        string? primary = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        if (string.IsNullOrWhiteSpace(primary))
        {
            return string.Empty;
        }

        return session.ResolveDiskPathCached(primary) ?? primary;
    }

    public static string ResolveMeshWaveBundleKey(Scene3DShaderAssetSession session, string? meshSourceFileName)
    {
        if (string.IsNullOrWhiteSpace(meshSourceFileName))
        {
            return string.Empty;
        }

        return session.ResolveDiskPathCached(meshSourceFileName) ?? meshSourceFileName;
    }

    internal static int CountSceneAdditionalLights(IReadOnlyList<Scene3DLightInfo>? lights)
    {
        if (lights == null || lights.Count == 0)
        {
            return 0;
        }

        int enabledTotal = 0;
        bool hasDirectional = false;
        for (int i = 0; i < lights.Count; i++)
        {
            var l = lights[i];
            if (l == null || !l.IsEnabled)
            {
                continue;
            }
            enabledTotal++;
            if (l.Kind == LightType.Directional)
            {
                hasDirectional = true;
            }
        }

        return hasDirectional ? Math.Max(0, enabledTotal - 1) : enabledTotal;
    }

    internal static bool HasShadowCastingSceneLight(IReadOnlyList<Scene3DLightInfo>? lights)
    {
        if (lights == null || lights.Count == 0)
        {
            return true;
        }

        bool anyEnabled = false;
        for (int i = 0; i < lights.Count; i++)
        {
            var l = lights[i];
            if (l == null || !l.IsEnabled)
            {
                continue;
            }
            anyEnabled = true;
            if (l.Kind == LightType.Directional && l.ShadowType != 0)
            {
                return true;
            }
        }

        // When no declared light is enabled, the renderer synthesizes a default directional sun light.
        return !anyEnabled;
    }

    internal static int CountEnabledReflectionProbes(IReadOnlyList<Scene3DReflectionProbeInfo>? probes)
    {
        if (probes == null || probes.Count == 0)
        {
            return 0;
        }

        int count = 0;
        for (int i = 0; i < probes.Count; i++)
        {
            var p = probes[i];
            if (p != null && p.IsEnabled && p.EffectiveTexture.IsValid)
            {
                count++;
            }
        }
        return count;
    }

    private sealed class WaveSelectionContext
    {
        private readonly Scene3DPreviewSnapshot _snapshot;
        private readonly IReadOnlyList<Scene3DRenderItem> _orderedItems;
        private readonly bool _includeInactive;
        private readonly bool _meshStreamingActive;
        private readonly HashSet<int> _knownMaterialKeys;
        private readonly HashSet<int> _readyMaterialKeys;
        private readonly HashSet<int> _materialsRequiringFullMesh;
        private readonly IReadOnlyDictionary<int, Scene3DShaderMeshTier> _meshTiers;
        private readonly IReadOnlySet<int> _urgentFullMeshUpgrades;
        private readonly Func<Scene3DRenderItem, (bool HasKey, int MaterialKey, bool IsLightmapped, bool HasDirLightmap, bool HasShadowMask)> _resolveMaterialKey;
        private readonly Func<int, Scene3DMeshGeometryPayload?> _resolveFallbackPayload;
        private readonly int _effectiveFogMode;
        private readonly bool _uses2DRenderer;
        private readonly CancellationToken _prepToken;
        private readonly Scene3DShaderMaterialMeshIndex? _materialMeshIndex;
        private readonly Action<List<int>, Scene3DPreviewSnapshot>? _sortUrgentMeshIndices;
        private readonly bool _firstPair;
        private readonly int _materialLimit;
        private readonly int _meshLimit;
        private readonly int _maxMultiSliceGroupsPerWave;
        private readonly int _softSliceBudget;
        private readonly bool _enableShadows;
        private readonly int _additionalLightCount;
        private readonly int _reflectionProbeCount;
        private readonly HashSet<int> _waveMaterialKeys = new();
        private readonly HashSet<int> _waveMeshIndices = new();

        private Dictionary<Scene3DSourceMeshGroupKey, int[]>? _slicesBySourceMesh;
        private HashSet<int>? _activeMeshSet;
        private int _multiSliceSourceGroupsAdded;

        public List<Scene3DShaderMaterialPrepWork> WaveMaterials { get; }
        public List<Scene3DShaderMeshPrepWork> WaveMeshes { get; }
        public List<int> ConsumedUrgent { get; } = new();
        public bool HasMore { get; private set; }

        public WaveSelectionContext(
            Scene3DPreviewSnapshot snapshot,
            IReadOnlyList<Scene3DRenderItem> orderedItems,
            bool includeInactive,
            bool meshStreamingActive,
            HashSet<int> knownMaterialKeys,
            HashSet<int> readyMaterialKeys,
            HashSet<int> materialsRequiringFullMesh,
            IReadOnlyDictionary<int, Scene3DShaderMeshTier> meshTiers,
            IReadOnlySet<int> urgentFullMeshUpgrades,
            Func<Scene3DRenderItem, (bool HasKey, int MaterialKey, bool IsLightmapped, bool HasDirLightmap, bool HasShadowMask)> resolveMaterialKey,
            Func<int, Scene3DMeshGeometryPayload?> resolveFallbackPayload,
            int effectiveFogMode,
            bool uses2DRenderer,
            int materialWaveLimit,
            int meshWaveLimit,
            int startIndex,
            CancellationToken prepToken,
            Scene3DShaderMaterialMeshIndex? materialMeshIndex,
            SceneStreamingPriorityController? priorityController)
        {
            _snapshot = snapshot;
            _orderedItems = orderedItems;
            _includeInactive = includeInactive;
            _meshStreamingActive = meshStreamingActive;
            _knownMaterialKeys = knownMaterialKeys;
            _readyMaterialKeys = readyMaterialKeys;
            _materialsRequiringFullMesh = materialsRequiringFullMesh;
            _meshTiers = meshTiers;
            _urgentFullMeshUpgrades = urgentFullMeshUpgrades;
            _resolveMaterialKey = resolveMaterialKey;
            _resolveFallbackPayload = resolveFallbackPayload;
            _effectiveFogMode = effectiveFogMode;
            _uses2DRenderer = uses2DRenderer;
            _prepToken = prepToken;
            _materialMeshIndex = materialMeshIndex;
            _sortUrgentMeshIndices = priorityController != null ? priorityController.SortMeshIndicesByPriority : null;
            _slicesBySourceMesh = materialMeshIndex?.SlicesBySourceMesh;
            _activeMeshSet = materialMeshIndex?.ActiveMeshIndices;

            _firstPair = knownMaterialKeys.Count == 0 && startIndex == 0 && urgentFullMeshUpgrades.Count == 0;
            _materialLimit = _firstPair ? 1 : Math.Max(1, materialWaveLimit);
            _meshLimit = _firstPair ? 1 : Math.Max(1, meshWaveLimit);
            _maxMultiSliceGroupsPerWave = Math.Max(1, Math.Min(Scene3DShaderViewSessionState.MaxMultiSliceSourceMeshesPerWave, _meshLimit));
            _softSliceBudget = Math.Max(_meshLimit, Scene3DShaderViewSessionState.WaveSoftSliceBudget);
            _enableShadows = HasShadowCastingSceneLight(snapshot.SceneLights);
            _additionalLightCount = CountSceneAdditionalLights(snapshot.SceneLights);
            _reflectionProbeCount = CountEnabledReflectionProbes(snapshot.ReflectionProbes);

            WaveMaterials = new List<Scene3DShaderMaterialPrepWork>(_materialLimit);
            WaveMeshes = new List<Scene3DShaderMeshPrepWork>(_meshLimit);
        }

        private bool IsMeshWaveSaturated =>
            WaveMeshes.Count >= _softSliceBudget
            || WaveMeshes.Count >= _meshLimit
            || _multiSliceSourceGroupsAdded >= _maxMultiSliceGroupsPerWave;

        public void SelectUrgentUpgrades(IReadOnlyList<Scene3DShaderViewItem> orderedVisible)
        {
            if (_firstPair || _urgentFullMeshUpgrades.Count == 0)
            {
                return;
            }

            for (int i = 0; i < orderedVisible.Count; i++)
            {
                _prepToken.ThrowIfCancellationRequested();
                var item = orderedVisible[i].Item;
                if (item == null || item.IsCollider || !_urgentFullMeshUpgrades.Contains(item.MeshIndex))
                {
                    continue;
                }

                if (!TryScheduleUrgentMesh(item.MeshIndex, item.Name))
                {
                    break;
                }
            }

            _prepToken.ThrowIfCancellationRequested();
            if (IsMeshWaveSaturated)
            {
                HasMore |= ConsumedUrgent.Count < _urgentFullMeshUpgrades.Count;
                return;
            }

            // Order urgent mesh upgrades using live priority signals (Walk-protected, visible, selected, near/look-ahead, coarse-first).
            var urgentCandidates = new List<int>(_urgentFullMeshUpgrades.Count);
            foreach (int meshIdx in _urgentFullMeshUpgrades)
            {
                if (!_waveMeshIndices.Contains(meshIdx))
                {
                    urgentCandidates.Add(meshIdx);
                }
            }
            if (urgentCandidates.Count > 1)
            {
                if (_sortUrgentMeshIndices != null)
                {
                    _sortUrgentMeshIndices(urgentCandidates, _snapshot);
                }
                else
                {
                    urgentCandidates.Sort();
                }
            }
            for (int i = 0; i < urgentCandidates.Count; i++)
            {
                _prepToken.ThrowIfCancellationRequested();
                if (!TryScheduleUrgentMesh(urgentCandidates[i], $"Mesh#{urgentCandidates[i]}"))
                {
                    break;
                }
            }
        }

        private bool TryScheduleUrgentMesh(int meshIndex, string itemName)
        {
            if ((uint)meshIndex >= (uint)_snapshot.UniqueMeshes.Count)
            {
                ConsumedUrgent.Add(meshIndex);
                return true;
            }

            var currentTier = _meshTiers.GetValueOrDefault(meshIndex, Scene3DShaderMeshTier.None);
            if (currentTier is Scene3DShaderMeshTier.FullReady or Scene3DShaderMeshTier.CompactOnly or Scene3DShaderMeshTier.Unsupported)
            {
                ConsumedUrgent.Add(meshIndex);
                return true;
            }

            if (TryAddMeshWithAtomicSourceGroup(meshIndex, itemName, needsFullUpgrade: true) < 0)
            {
                HasMore = true;
                return false;
            }

            return true;
        }

        public void SelectVisibleItems(IReadOnlyList<Scene3DShaderViewItem> orderedVisible)
        {
            for (int i = 0; i < orderedVisible.Count; i++)
            {
                _prepToken.ThrowIfCancellationRequested();
                var item = orderedVisible[i].Item;
                if (item == null || item.IsCollider)
                {
                    continue;
                }

                var (hasKey, matKey, isLm, hasDirLm, hasMask) = _resolveMaterialKey(item);
                if (TryAddMaterial(item, hasKey, matKey, isLm, hasDirLm, hasMask) < 0)
                {
                    HasMore = true;
                }

                bool initialMesh = _firstPair && WaveMaterials.Count > 0 && ReferenceEquals(WaveMaterials[0].Item, item);
                if (TryAddMesh(item, hasKey, matKey, forceFullUpgrade: initialMesh) < 0)
                {
                    HasMore = true;
                }

                if (WaveMaterials.Count >= _materialLimit && IsMeshWaveSaturated)
                {
                    if (i + 1 < orderedVisible.Count || _orderedItems.Count > 0)
                    {
                        HasMore = true;
                    }
                    break;
                }
            }
        }

        public int SelectOrderedItems(int startIndex)
        {
            int clampedStart = Math.Clamp(startIndex, 0, _orderedItems.Count);
            int firstSkippedIndex = -1;
            bool reachedEndOfEligible = false;

            if (!(_firstPair && (WaveMaterials.Count > 0 || WaveMeshes.Count > 0))
                && (WaveMaterials.Count < _materialLimit || !IsMeshWaveSaturated))
            {
                int i = clampedStart;
                for (; i < _orderedItems.Count; i++)
                {
                    _prepToken.ThrowIfCancellationRequested();
                    var item = _orderedItems[i];
                    if (item == null || item.IsCollider)
                    {
                        continue;
                    }

                    if (!_includeInactive && !item.IsActive)
                    {
                        reachedEndOfEligible = true;
                        break;
                    }

                    var (hasKey, matKey, isLm, hasDirLm, hasMask) = _resolveMaterialKey(item);
                    if (TryAddMaterial(item, hasKey, matKey, isLm, hasDirLm, hasMask) < 0)
                    {
                        if (firstSkippedIndex < 0) firstSkippedIndex = i;
                        HasMore = true;
                    }

                    bool initialMesh = _firstPair && WaveMaterials.Count > 0 && ReferenceEquals(WaveMaterials[0].Item, item);
                    if (TryAddMesh(item, hasKey, matKey, forceFullUpgrade: initialMesh) < 0)
                    {
                        if (firstSkippedIndex < 0) firstSkippedIndex = i;
                        HasMore = true;
                    }

                    if (WaveMaterials.Count >= _materialLimit && IsMeshWaveSaturated)
                    {
                        if (firstSkippedIndex < 0 && i + 1 < _orderedItems.Count
                            && (_includeInactive || _orderedItems[i + 1].IsActive))
                        {
                            firstSkippedIndex = i + 1;
                            HasMore = true;
                        }
                        break;
                    }
                }

                if (i >= _orderedItems.Count)
                {
                    reachedEndOfEligible = true;
                }
            }
            else if (_firstPair)
            {
                firstSkippedIndex = 0;
                HasMore = true;
            }
            else
            {
                firstSkippedIndex = clampedStart;
                HasMore = true;
            }

            int nextIndex = firstSkippedIndex >= 0 ? firstSkippedIndex : 0;
            if (reachedEndOfEligible && firstSkippedIndex < 0 && clampedStart > 0)
            {
                HasMore = true;
            }

            return nextIndex;
        }

        private int TryAddMaterial(
            Scene3DRenderItem item,
            bool hasRealMaterialKey,
            int materialKey,
            bool isLightmapped,
            bool hasDirLightmap,
            bool hasShadowMask)
        {
            if (!hasRealMaterialKey
                || _knownMaterialKeys.Contains(materialKey)
                || _waveMaterialKeys.Contains(materialKey))
            {
                return 0;
            }

            if (WaveMaterials.Count < _materialLimit)
            {
                _waveMaterialKeys.Add(materialKey);
                var prepareOptions = new Scene3DShaderPrepareOptions(
                    EnableShadows: _enableShadows,
                    EnableAdditionalLights: _additionalLightCount > 0,
                    EnableLightmap: isLightmapped,
                    EnableDirLightmap: hasDirLightmap,
                    EnableShadowmask: hasShadowMask,
                    FogMode: _effectiveFogMode)
                {
                    Use2DRenderer = _uses2DRenderer,
                    AdditionalLightCount = _additionalLightCount,
                    ReflectionProbeCount = _reflectionProbeCount
                };
                WaveMaterials.Add(new Scene3DShaderMaterialPrepWork(materialKey, item, prepareOptions));
                return 1;
            }

            return -1;
        }

        private int TryAddMesh(Scene3DRenderItem item, bool hasRealMaterialKey, int materialKey, bool forceFullUpgrade)
        {
            bool needsFullUpgrade = forceFullUpgrade
                || (hasRealMaterialKey && _readyMaterialKeys.Contains(materialKey) && _materialsRequiringFullMesh.Contains(materialKey));
            return TryAddMeshWithAtomicSourceGroup(item.MeshIndex, item.Name, needsFullUpgrade);
        }

        private int TryAddMeshWithAtomicSourceGroup(int meshIndex, string itemName, bool needsFullUpgrade)
        {
            if ((uint)meshIndex >= (uint)_snapshot.UniqueMeshes.Count
                || _waveMeshIndices.Contains(meshIndex))
            {
                return 0;
            }

            var currentTier = _meshTiers.TryGetValue(meshIndex, out var tier)
                ? tier
                : Scene3DShaderMeshTier.None;
            if (!ShouldUpgradeMeshInPrepWave(currentTier, needsFullUpgrade, _meshStreamingActive))
            {
                return 0;
            }

            if (WaveMeshes.Count > 0 && IsMeshWaveSaturated)
            {
                return -1;
            }

            _waveMeshIndices.Add(meshIndex);
            WaveMeshes.Add(BuildMeshWork(meshIndex, itemName, needsFullUpgrade));
            if (_urgentFullMeshUpgrades.Contains(meshIndex))
            {
                ConsumedUrgent.Add(meshIndex);
            }

            if (!_firstPair)
            {
                PullEligibleSiblingSlices(meshIndex);
            }

            return 1;
        }

        private void PullEligibleSiblingSlices(int meshIndex)
        {
            var uniqueMesh = _snapshot.UniqueMeshes[meshIndex];
            if (uniqueMesh == null || uniqueMesh.MeshPathId == 0 || uniqueMesh.TerrainPatch.HasValue)
            {
                return;
            }

            var sourceKey = CreateSourceMeshGroupKey(uniqueMesh);
            _slicesBySourceMesh ??= BuildSourceMeshSliceIndex(_snapshot);
            if (!_slicesBySourceMesh.TryGetValue(sourceKey, out var siblings) || siblings.Length <= 1)
            {
                return;
            }

            _multiSliceSourceGroupsAdded++;
            var eligibleActive = GetActiveMeshSet();
            for (int s = 0; s < siblings.Length; s++)
            {
                int sibIdx = siblings[s];
                if (_waveMeshIndices.Contains(sibIdx)
                    || (eligibleActive != null && !eligibleActive.Contains(sibIdx)))
                {
                    continue;
                }

                bool sibUrgent = _urgentFullMeshUpgrades.Contains(sibIdx);
                bool sibNeedsFull = sibUrgent || SiblingMaterialRequiresFullMesh(sibIdx);
                var sibTier = _meshTiers.TryGetValue(sibIdx, out var st) ? st : Scene3DShaderMeshTier.None;
                if (!ShouldUpgradeMeshInPrepWave(sibTier, sibNeedsFull, _meshStreamingActive))
                {
                    if (sibUrgent && sibTier is Scene3DShaderMeshTier.FullReady or Scene3DShaderMeshTier.CompactOnly or Scene3DShaderMeshTier.Unsupported)
                    {
                        ConsumedUrgent.Add(sibIdx);
                    }
                    continue;
                }

                _waveMeshIndices.Add(sibIdx);
                var sibUm = _snapshot.UniqueMeshes[sibIdx];
                WaveMeshes.Add(BuildMeshWork(sibIdx, sibUm?.Name ?? $"Mesh#{sibIdx}", sibNeedsFull));
                if (sibUrgent)
                {
                    ConsumedUrgent.Add(sibIdx);
                }
            }
        }

        private bool SiblingMaterialRequiresFullMesh(int meshIndex)
        {
            if (_materialMeshIndex == null || !_materialMeshIndex.MaterialsByMeshIndex.TryGetValue(meshIndex, out var sibMats))
            {
                return false;
            }

            for (int m = 0; m < sibMats.Length; m++)
            {
                int mk = sibMats[m];
                if (_readyMaterialKeys.Contains(mk) && _materialsRequiringFullMesh.Contains(mk))
                {
                    return true;
                }
            }
            return false;
        }

        private HashSet<int>? GetActiveMeshSet()
        {
            if (_includeInactive)
            {
                return null;
            }
            if (_activeMeshSet != null)
            {
                return _activeMeshSet;
            }

            _activeMeshSet = new HashSet<int>();
            for (int idx = 0; idx < _orderedItems.Count; idx++)
            {
                var it = _orderedItems[idx];
                if (it != null && !it.IsCollider && it.IsActive && (uint)it.MeshIndex < (uint)_snapshot.UniqueMeshes.Count)
                {
                    _activeMeshSet.Add(it.MeshIndex);
                }
            }
            return _activeMeshSet;
        }

        private Scene3DShaderMeshPrepWork BuildMeshWork(int meshIndex, string itemName, bool requiresFull)
        {
            var uniqueMesh = _snapshot.UniqueMeshes[meshIndex];
            var fallbackPayload = uniqueMesh.PreparedGeometry ?? _resolveFallbackPayload(meshIndex);
            return new Scene3DShaderMeshPrepWork(
                meshIndex,
                itemName,
                uniqueMesh.MeshSourceFileName,
                fallbackPayload,
                RequiresFullAttributes: requiresFull);
        }
    }
}
