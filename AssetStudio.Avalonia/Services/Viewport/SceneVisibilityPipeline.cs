#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Viewport;

/// <summary>One scratch set per consumer. Shader capture and inspection rendering
/// can advance independently without overwriting the other pass' slot cache.</summary>
internal sealed class SceneVisibilityScratch
{
    internal readonly Scene3DFrustumEvaluationCache Frustum = new();
    internal readonly List<(int Slot, Scene3DLiveTransformOverride Override)> Overrides = new(16);
    internal readonly HashSet<int> OverriddenItemIndices = new();
    internal readonly List<int> LbvhSlots = new(512);
    internal ulong[] OverrideBits = Array.Empty<ulong>();
    internal uint[] LodMasks = Array.Empty<uint>();
    internal void Reset(bool releaseBuffer)
    {
        Frustum.ClearAndTrim();
        Overrides.Clear();
        OverriddenItemIndices.Clear();
        LbvhSlots.Clear();
        if (releaseBuffer)
        {
            OverrideBits = Array.Empty<ulong>();
            LodMasks = Array.Empty<uint>();
            OverriddenItemIndices.TrimExcess();
            LbvhSlots.TrimExcess();
        }
    }

    internal static ReadOnlySpan<uint> EvaluateSceneActiveLodMasks(
        Scene3DCullingAccelerator accelerator,
        in System.Numerics.Matrix4x4 projection,
        System.Numerics.Vector3 cameraPos,
        bool enableLodGroups,
        ref uint[] scratch,
        bool includeInactive = false)
    {
        int lodCount = accelerator.LodGroupCount;
        if (lodCount <= 0)
        {
            return ReadOnlySpan<uint>.Empty;
        }

        if (scratch.Length < lodCount)
        {
            scratch = new uint[Math.Max(lodCount, 64)];
        }

        Scene3DCullingAccelerator.ExtractLodProjectionParameters(in projection, out float fovYRad, out bool isOrtho, out float orthoSize);
        var span = scratch.AsSpan(0, lodCount);
        accelerator.EvaluateActiveLodMasks(cameraPos, fovYRad, isOrtho, orthoSize, enableLodGroups, lodBias: 1f, includeInactive, span);
        return span;
    }
}

internal sealed class SceneVisibilityPipeline
{
    private const int LbvhFrustumThreshold = 2048;

    private readonly SceneVisibilityScratch _scratch = new();
    private readonly Scene3DOcclusionCuller _culler = new();
    private Scene3DPreviewSnapshot? _lastSnapshot;
    private Scene3DLiveTransformOverride[]? _lastTransformOverrides;
    private Dictionary<long, List<Scene3DLiveTransformOverride>>? _fallbackOverridesByGoId;
    private readonly List<List<Scene3DLiveTransformOverride>> _overrideListPool = new();
    internal readonly List<Scene3DRenderItem> Visible = new(1024);
    internal readonly List<int> Occluded = new(512);

    internal void Reset(bool releaseBuffer)
    {
        _scratch.Reset(releaseBuffer);
        _lastSnapshot = null;
        _lastTransformOverrides = null;
        if (_fallbackOverridesByGoId != null)
        {
            if (!releaseBuffer)
            {
                foreach (var kvp in _fallbackOverridesByGoId)
                {
                    kvp.Value.Clear();
                    _overrideListPool.Add(kvp.Value);
                }
            }
            _fallbackOverridesByGoId.Clear();
        }
        Visible.Clear();
        Occluded.Clear();
        if (releaseBuffer)
        {
            _fallbackOverridesByGoId = null;
            _overrideListPool.Clear();
            _overrideListPool.TrimExcess();
            Visible.TrimExcess();
            Occluded.TrimExcess();
        }
    }

    internal (int Frustum, int Filter, int Lod) Cull(
        Scene3DPreviewSnapshot snapshot, Scene3DCullingAccelerator accelerator,
        in System.Numerics.Matrix4x4 sysProj, in System.Numerics.Matrix4x4 sysViewProj,
        System.Numerics.Vector3 activeCamPos, ViewFrustum? frustum, Scene3DFilterOptions? filters,
        bool waitingForShaderFrame, bool unifiedPresented, SceneUniqueGpuMesh[]? gpuMeshes,
        Scene3DLiveTransformOverride[] transformOverrides)
    {
        Visible.Clear();
        _scratch.OverriddenItemIndices.Clear();
        _lastSnapshot = snapshot;
        _lastTransformOverrides = transformOverrides;

        int culledFrustum = 0, culledFilter = 0, culledLod = 0;
        var items = snapshot.Items;
        int meshCount = gpuMeshes?.Length ?? 0;
        bool includeInactive = filters == null || filters.ShowInactiveObjects;
        var activeLodMasks = SceneVisibilityScratch.EvaluateSceneActiveLodMasks(
            accelerator,
            in sysProj,
            activeCamPos,
            filters == null || filters.EnableLodGroups,
            ref _scratch.LodMasks,
            includeInactive);
        bool hasLodMasks = !activeLodMasks.IsEmpty;
        int scanCount = includeInactive ? accelerator.TotalCount : accelerator.ActiveCount;
        bool hasOutOfRangeLayers = false;
        ulong visibleLayerMask = filters != null
            ? Scene3DCullingAccelerator.BuildVisibleLayerMask(filters.VisibleLayers, out hasOutOfRangeLayers)
            : ulong.MaxValue;

        bool hasLayerFilter = filters != null && filters.VisibleLayers != null;
        bool allUniqueMeshesLoaded = false;
        if (!unifiedPresented
            && (hasLodMasks || hasLayerFilter)
            && gpuMeshes != null
            && meshCount == accelerator.UniqueMeshCount)
        {
            allUniqueMeshesLoaded = true;
            int uCount = accelerator.UniqueMeshCount;
            for (int m = 0; m < uCount; m++)
            {
                if (gpuMeshes[m] == null)
                {
                    allUniqueMeshesLoaded = false;
                    break;
                }
            }
        }

        bool useFrustum = frustum.HasValue;
        bool useLbvhFrustum = useFrustum
            && !waitingForShaderFrame
            && scanCount >= LbvhFrustumThreshold
            && !hasOutOfRangeLayers
            && ((!hasLodMasks && !hasLayerFilter) || unifiedPresented || allUniqueMeshesLoaded);
        if (useFrustum && !useLbvhFrustum)
        {
            accelerator.EvaluateFrustumIntoCache(in sysViewProj, frustum!.Value, includeInactive, _scratch.Frustum);
        }

        bool hasTransformOverrides = transformOverrides.Length > 0;
        if (hasTransformOverrides)
        {
            accelerator.ResolveOverriddenSlots(transformOverrides, _scratch.Overrides, ref _scratch.OverrideBits);
        }
        else
        {
            _scratch.Overrides.Clear();
        }

        var origIndexSpan = accelerator.OriginalItemIndices;
        var meshIndexSpan = accelerator.MeshIndices;
        var flagsSpan = accelerator.PackedFlagsAndLayers;

        // Account for filtered inactive items in O(1)/O(UniqueMeshCount) without scanning [ActiveCount..TotalCount).
        if (!includeInactive && filters != null && accelerator.InactiveCount > 0)
        {
            if (waitingForShaderFrame)
            {
                if (gpuMeshes != null && accelerator.InactiveColliderTotalCount > 0)
                {
                    var colliderSlots = accelerator.ColliderSlots;
                    for (int ci = 0; ci < colliderSlots.Length; ci++)
                    {
                        int cSlot = colliderSlots[ci];
                        if (cSlot < accelerator.ActiveCount) continue;
                        int cMeshIdx = meshIndexSpan[cSlot];
                        if ((uint)cMeshIdx < (uint)meshCount && gpuMeshes[cMeshIdx] != null)
                        {
                            culledFilter++;
                        }
                    }
                }
            }
            else if (unifiedPresented)
            {
                culledFilter += accelerator.InactiveRendererTotalCount;
                if (gpuMeshes != null && accelerator.InactiveColliderTotalCount > 0)
                {
                    var colliderSlots = accelerator.ColliderSlots;
                    for (int ci = 0; ci < colliderSlots.Length; ci++)
                    {
                        int cSlot = colliderSlots[ci];
                        if (cSlot < accelerator.ActiveCount) continue;
                        int cMeshIdx = meshIndexSpan[cSlot];
                        if ((uint)cMeshIdx < (uint)meshCount && gpuMeshes[cMeshIdx] != null)
                        {
                            culledFilter++;
                        }
                    }
                }
            }
            else if (gpuMeshes != null && meshCount > 0)
            {
                var inactiveByMesh = accelerator.InactiveCountByMesh;
                int meshLimit = Math.Min(inactiveByMesh.Length, meshCount);
                for (int m = 0; m < meshLimit; m++)
                {
                    int c = inactiveByMesh[m];
                    if (c > 0 && gpuMeshes[m] != null)
                    {
                        culledFilter += c;
                    }
                }
            }
        }

        if (waitingForShaderFrame)
        {
            // While waiting for the first shader frame, only colliders are eligible.
            var colliderSlots = accelerator.ColliderSlots;
            for (int ci = 0; ci < colliderSlots.Length; ci++)
            {
                int slot = colliderSlots[ci];
                if (slot >= scanCount) continue;
                if (hasTransformOverrides && ((_scratch.OverrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                {
                    continue;
                }

                int meshIdx = meshIndexSpan[slot];
                if (gpuMeshes == null || (uint)meshIdx >= (uint)meshCount || gpuMeshes[meshIdx] == null)
                {
                    continue;
                }

                if (filters != null && !accelerator.PassesStaticFilter(slot, filters, visibleLayerMask, hasOutOfRangeLayers))
                {
                    culledFilter++;
                    continue;
                }

                if (useFrustum && !_scratch.Frustum.IsSlotInsideFrustum(slot))
                {
                    culledFrustum++;
                    continue;
                }

                Visible.Add(items[origIndexSpan[slot]]);
            }
        }
        else if (useLbvhFrustum)
        {
            bool includeRenderers = filters == null || filters.ShowRenderers;
            bool includeColliders = filters == null || filters.ShowColliders;
            bool includeTriggers = filters == null || filters.ShowTriggers;
            bool includeShadowsOnly = filters == null;
            int expectedEligible = 0;

            if (!hasLodMasks && !hasLayerFilter)
            {
                var counts = accelerator.GetOrBuildRendererTelemetryCounts();
                int nonShadowsRenderers = 0;
                int shadowsOnlyRenderers = 0;
                if (unifiedPresented)
                {
                    nonShadowsRenderers = includeInactive ? counts.TotalNonShadowsTotal : counts.ActiveNonShadowsTotal;
                    shadowsOnlyRenderers = includeInactive ? counts.TotalShadowsOnlyTotal : counts.ActiveShadowsOnlyTotal;
                }
                else if (gpuMeshes != null && meshCount > 0)
                {
                    var nonShadowsByMesh = includeInactive ? counts.TotalNonShadowsByMesh : counts.ActiveNonShadowsByMesh;
                    var shadowsByMesh = includeInactive ? counts.TotalShadowsOnlyByMesh : counts.ActiveShadowsOnlyByMesh;
                    int meshLimit = Math.Min(nonShadowsByMesh.Length, meshCount);
                    for (int m = 0; m < meshLimit; m++)
                    {
                        if (gpuMeshes[m] != null)
                        {
                            nonShadowsRenderers += nonShadowsByMesh[m];
                            shadowsOnlyRenderers += shadowsByMesh[m];
                        }
                    }
                }

                if (hasTransformOverrides)
                {
                    for (int m = 0; m < _scratch.Overrides.Count; m++)
                    {
                        int oSlot = _scratch.Overrides[m].Slot;
                        if (oSlot >= scanCount)
                        {
                            continue;
                        }

                        uint oFlags = flagsSpan[oSlot];
                        if ((oFlags & Scene3DCullingAccelerator.FlagIsCollider) != 0)
                        {
                            continue;
                        }

                        int oMeshIdx = meshIndexSpan[oSlot];
                        bool oHasGlMesh = gpuMeshes != null && (uint)oMeshIdx < (uint)meshCount && gpuMeshes[oMeshIdx] != null;
                        if (!oHasGlMesh && !unifiedPresented)
                        {
                            continue;
                        }

                        if ((oFlags & Scene3DCullingAccelerator.FlagIsShadowsOnly) != 0)
                        {
                            shadowsOnlyRenderers--;
                        }
                        else
                        {
                            nonShadowsRenderers--;
                        }
                    }
                }

                if (includeRenderers)
                {
                    if (includeShadowsOnly)
                    {
                        expectedEligible += nonShadowsRenderers + shadowsOnlyRenderers;
                    }
                    else
                    {
                        culledFilter += shadowsOnlyRenderers;
                        expectedEligible += nonShadowsRenderers;
                    }
                }
                else
                {
                    culledFilter += nonShadowsRenderers + shadowsOnlyRenderers;
                }
            }
            else
            {
                var telemetry = accelerator.GetOrBuildLayerAndLodTelemetry();
                var nonShByLayer = unifiedPresented
                    ? (includeInactive ? telemetry.TotalNonShadowsByLayer : telemetry.ActiveNonShadowsByLayer)
                    : (includeInactive ? telemetry.TotalNonShadowsValidMeshByLayer : telemetry.ActiveNonShadowsValidMeshByLayer);
                var shByLayer = unifiedPresented
                    ? (includeInactive ? telemetry.TotalShadowsOnlyByLayer : telemetry.ActiveShadowsOnlyByLayer)
                    : (includeInactive ? telemetry.TotalShadowsOnlyValidMeshByLayer : telemetry.ActiveShadowsOnlyValidMeshByLayer);

                for (int layer = 0; layer < 65; layer++)
                {
                    int nonSh = nonShByLayer[layer];
                    int sh = shByLayer[layer];
                    if ((nonSh | sh) == 0)
                    {
                        continue;
                    }

                    bool layerVisible = layer == 64 ? !hasLayerFilter : (((visibleLayerMask >> layer) & 1UL) != 0);
                    if (!layerVisible || !includeRenderers)
                    {
                        culledFilter += nonSh + sh;
                    }
                    else if (includeShadowsOnly)
                    {
                        expectedEligible += nonSh + sh;
                    }
                    else
                    {
                        culledFilter += sh;
                        expectedEligible += nonSh;
                    }
                }

                if (hasLodMasks && includeRenderers && telemetry.LodBuckets.Length > 0)
                {
                    var offsets = telemetry.LodGroupBucketOffsets;
                    var buckets = telemetry.LodBuckets;
                    int groupLimit = Math.Min(offsets.Length - 1, activeLodMasks.Length);
                    for (int g = 0; g < offsets.Length - 1; g++)
                    {
                        uint activeMask = g < groupLimit ? activeLodMasks[g] : 0u;
                        int start = offsets[g];
                        int end = offsets[g + 1];
                        for (int b = start; b < end; b++)
                        {
                            ref readonly var bucket = ref buckets[b];
                            bool bucketLayerVisible = bucket.Layer == 64
                                ? !hasLayerFilter
                                : (((visibleLayerMask >> bucket.Layer) & 1UL) != 0);
                            if (!bucketLayerVisible)
                            {
                                continue;
                            }
                            if (bucket.IsShadowsOnly && !includeShadowsOnly)
                            {
                                continue;
                            }
                            if ((bucket.LodMask & activeMask) != 0u)
                            {
                                continue;
                            }

                            int c = unifiedPresented
                                ? (includeInactive ? bucket.TotalAllCount : bucket.ActiveAllCount)
                                : (includeInactive ? bucket.TotalValidMeshCount : bucket.ActiveValidMeshCount);
                            culledLod += c;
                            expectedEligible -= c;
                        }
                    }
                }

                if (hasTransformOverrides)
                {
                    for (int m = 0; m < _scratch.Overrides.Count; m++)
                    {
                        int oSlot = _scratch.Overrides[m].Slot;
                        if (oSlot >= scanCount)
                        {
                            continue;
                        }

                        uint oFlags = flagsSpan[oSlot];
                        if ((oFlags & Scene3DCullingAccelerator.FlagIsCollider) != 0)
                        {
                            continue;
                        }

                        int oMeshIdx = meshIndexSpan[oSlot];
                        bool oHasGlMesh = gpuMeshes != null && (uint)oMeshIdx < (uint)meshCount && gpuMeshes[oMeshIdx] != null;
                        if (!oHasGlMesh && !unifiedPresented)
                        {
                            continue;
                        }

                        bool oOutOfRange = (oFlags & Scene3DCullingAccelerator.FlagOutOfRangeLayer) != 0;
                        bool oLayerVisible = oOutOfRange
                            ? !hasLayerFilter
                            : (((visibleLayerMask >> (int)(oFlags & Scene3DCullingAccelerator.LayerMask)) & 1UL) != 0);
                        bool oShadowsOnly = (oFlags & Scene3DCullingAccelerator.FlagIsShadowsOnly) != 0;
                        if (!oLayerVisible || !includeRenderers || (oShadowsOnly && !includeShadowsOnly))
                        {
                            culledFilter--;
                        }
                        else if (hasLodMasks && !accelerator.PassesLodMask(oSlot, activeLodMasks))
                        {
                            culledLod--;
                        }
                        else
                        {
                            expectedEligible--;
                        }
                    }
                }
            }

            var colliderSlots = accelerator.ColliderSlots;
            for (int ci = 0; ci < colliderSlots.Length; ci++)
            {
                int cSlot = colliderSlots[ci];
                if (cSlot >= scanCount)
                {
                    continue;
                }
                if (hasTransformOverrides && ((_scratch.OverrideBits[cSlot >> 6] >> (cSlot & 63)) & 1UL) != 0)
                {
                    continue;
                }

                int cMeshIdx = meshIndexSpan[cSlot];
                if (gpuMeshes == null || (uint)cMeshIdx >= (uint)meshCount || gpuMeshes[cMeshIdx] == null)
                {
                    continue;
                }

                uint cFlags = flagsSpan[cSlot];
                bool cOutOfRange = (cFlags & Scene3DCullingAccelerator.FlagOutOfRangeLayer) != 0;
                bool cLayerVisible = cOutOfRange
                    ? !hasLayerFilter
                    : (((visibleLayerMask >> (int)(cFlags & Scene3DCullingAccelerator.LayerMask)) & 1UL) != 0);
                if (filters != null
                    && ((cFlags & Scene3DCullingAccelerator.FlagIsShadowsOnly) != 0
                        || !includeColliders
                        || ((cFlags & Scene3DCullingAccelerator.FlagIsTrigger) != 0 && !includeTriggers)
                        || !cLayerVisible))
                {
                    culledFilter++;
                }
                else if (hasLodMasks && !accelerator.PassesLodMask(cSlot, activeLodMasks))
                {
                    culledLod++;
                }
                else
                {
                    expectedEligible++;
                }
            }

            int passedEligible = 0;
            if (expectedEligible > 0)
            {
                var lbvhSlots = _scratch.LbvhSlots;
                lbvhSlots.Clear();

                var frustumVal = frustum!.Value;
                accelerator.GetOrBuildLbvh(includeInactive).QueryFrustumSlots(
                    in frustumVal,
                    lbvhSlots,
                    includeRenderers: includeRenderers,
                    includeColliders: includeColliders,
                    includeTriggers: includeTriggers,
                    includeShadowsOnly: includeShadowsOnly,
                    visibleLayerMask: visibleLayerMask,
                    activeLodMasks: hasLodMasks ? activeLodMasks : default,
                    rejectOutOfRangeLayers: hasLayerFilter);

                for (int i = 0; i < lbvhSlots.Count; i++)
                {
                    int slot = lbvhSlots[i];
                    if (hasTransformOverrides && ((_scratch.OverrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                    {
                        continue;
                    }

                    uint flags = flagsSpan[slot];
                    bool isCollider = (flags & Scene3DCullingAccelerator.FlagIsCollider) != 0;
                    int meshIdx = meshIndexSpan[slot];
                    bool hasGlMesh = gpuMeshes != null && (uint)meshIdx < (uint)meshCount && gpuMeshes[meshIdx] != null;
                    if (!hasGlMesh && !(unifiedPresented && !isCollider))
                    {
                        continue;
                    }

                    Visible.Add(items[origIndexSpan[slot]]);
                    passedEligible++;
                }
            }

            culledFrustum += expectedEligible - passedEligible;
        }
        else
        {
            for (int slot = 0; slot < scanCount; slot++)
            {
                if (hasTransformOverrides && ((_scratch.OverrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                {
                    continue;
                }

                uint flags = flagsSpan[slot];
                bool isCollider = (flags & Scene3DCullingAccelerator.FlagIsCollider) != 0;
                int meshIdx = meshIndexSpan[slot];
                bool hasGlMesh = gpuMeshes != null && (uint)meshIdx < (uint)meshCount && gpuMeshes[meshIdx] != null;
                if (!hasGlMesh && !(unifiedPresented && !isCollider))
                {
                    continue;
                }

                if (filters != null && !accelerator.PassesStaticFilter(slot, filters, visibleLayerMask, hasOutOfRangeLayers))
                {
                    culledFilter++;
                    continue;
                }

                if (hasLodMasks && !accelerator.PassesLodMask(slot, activeLodMasks))
                {
                    culledLod++;
                    continue;
                }

                if (useFrustum && !_scratch.Frustum.IsSlotInsideFrustum(slot))
                {
                    culledFrustum++;
                    continue;
                }

                Visible.Add(items[origIndexSpan[slot]]);
            }
        }

        if (_scratch.Overrides.Count > 0)
        {
            for (int m = 0; m < _scratch.Overrides.Count; m++)
            {
                var (slot, transformOverride) = _scratch.Overrides[m];
                var item = items[origIndexSpan[slot]];
                _scratch.OverriddenItemIndices.Add(item.Index);
                if (waitingForShaderFrame && !item.IsCollider)
                {
                    continue;
                }

                int meshIdx = item.MeshIndex;
                bool hasGlMesh = gpuMeshes != null && (uint)meshIdx < (uint)meshCount && gpuMeshes[meshIdx] != null;
                if (!hasGlMesh && !(unifiedPresented && !item.IsCollider))
                {
                    continue;
                }

                if (!includeInactive && filters != null && slot >= accelerator.ActiveCount)
                {
                    culledFilter--;
                }

                SceneItemOverrides.ComputeEffectiveWorldBounds(item, snapshot, transformOverride, out _, out var effectiveMin, out var effectiveMax, out bool effectiveIsActive);
                if (filters != null && !SceneItemOverrides.PassesFilterWithOverride(item, filters, effectiveIsActive))
                {
                    culledFilter++;
                    continue;
                }

                if (hasLodMasks && !accelerator.PassesLodMask(slot, activeLodMasks))
                {
                    culledLod++;
                    continue;
                }

                if (frustum.HasValue && !frustum.Value.IntersectsAabb(effectiveMin, effectiveMax))
                {
                    culledFrustum++;
                    continue;
                }

                Visible.Add(item);
            }

            Scene3DCullingAccelerator.ClearOverrideBitset(_scratch.Overrides, _scratch.OverrideBits);
        }
        return (culledFrustum, culledFilter, culledLod);
    }

    /// <summary>Compact the candidate list in place. Unified frames retain only overlay
    /// colliders and GPU-shaded items must not be drawn a second time by inspection GL.</summary>
    internal (int Unified, int Culled) ResolvePresentation(
        bool runOcclusion, bool unifiedPresented, Scene3DShaderFrame? sceneShaderFrame,
        Scene3DFilterOptions? filters, Scene3DLiveTransformOverride[] transformOverrides,
        Dictionary<int, int>? animatedItemMeshIndices, Scene3DOccluderMesh?[]? occludersSnapshot,
        bool[]? gpuTexAlpha, in System.Numerics.Matrix4x4 sysViewProj, System.Numerics.Vector3 activeCamPos,
        float occlusionNear, float width, float height)
    {
        int visibleUnified = 0, culledOcclusion = 0;
        var sceneShaderHandled = unifiedPresented ? null : sceneShaderFrame?.RenderedItemIndices;
        Occluded.Clear();
        if (runOcclusion)
        {
            _culler.BeginFrame(sysViewProj, activeCamPos, occlusionNear, width, height);
            if (occludersSnapshot != null)
            {
                _culler.RasterizeOccluders(Visible, occludersSnapshot, gpuTexAlpha,
                    drawnItems: unifiedPresented ? sceneShaderFrame!.RenderedItemIndices : null);
            }
        }
        else if (!unifiedPresented && sceneShaderHandled == null)
        {
            return (0, 0);
        }

        bool canReuseOverrideSet = false;
        bool useFallbackOverrideMap = false;
        if (runOcclusion && transformOverrides.Length > 0)
        {
            if (ReferenceEquals(transformOverrides, _lastTransformOverrides))
            {
                canReuseOverrideSet = true;
            }
            else
            {
                BuildFallbackOverrideIndex(transformOverrides);
                useFallbackOverrideMap = true;
            }
        }

        var heightFog = _lastSnapshot?.Environment?.HeightFog;
        int write = 0;
        for (int i = 0; i < Visible.Count; i++)
        {
            var item = Visible[i];
            bool isShaderHandled = sceneShaderHandled != null && sceneShaderHandled.Contains(item.Index);
            if (runOcclusion)
            {
                bool hasTransformOverride = canReuseOverrideSet
                    ? _scratch.OverriddenItemIndices.Contains(item.Index)
                    : (useFallbackOverrideMap && HasFallbackTransformOverride(item));
                bool hasAnimatedMesh = animatedItemMeshIndices != null
                    && animatedItemMeshIndices.TryGetValue(item.Index, out int animMeshIdx)
                    && animMeshIdx != item.MeshIndex;
                if (!hasTransformOverride
                    && !hasAnimatedMesh
                    && !IsOcclusionExempt(item, heightFog)
                    && _culler.IsOccluded(item, enableSmallFeatureCulling: true))
                {
                    Occluded.Add(item.Index);
                    if (!isShaderHandled)
                    {
                        culledOcclusion++;
                    }
                    continue;
                }
            }

            if (unifiedPresented && !(item.IsCollider && filters is { ShowColliders: true }))
            {
                visibleUnified++;
                continue;
            }
            if (!isShaderHandled) Visible[write++] = item;
        }
        Visible.RemoveRange(write, Visible.Count - write);
        return (visibleUnified, culledOcclusion);
    }

    private void BuildFallbackOverrideIndex(Scene3DLiveTransformOverride[] overrides)
    {
        var map = _fallbackOverridesByGoId ??= new Dictionary<long, List<Scene3DLiveTransformOverride>>(overrides.Length);
        foreach (var kvp in map)
        {
            kvp.Value.Clear();
            _overrideListPool.Add(kvp.Value);
        }
        map.Clear();

        for (int i = 0; i < overrides.Length; i++)
        {
            var ov = overrides[i];
            if (ov == null || ov.GameObjectPathId == 0)
            {
                continue;
            }

            if (!map.TryGetValue(ov.GameObjectPathId, out var list))
            {
                if (_overrideListPool.Count > 0)
                {
                    list = _overrideListPool[^1];
                    _overrideListPool.RemoveAt(_overrideListPool.Count - 1);
                }
                else
                {
                    list = new List<Scene3DLiveTransformOverride>(2);
                }
                map[ov.GameObjectPathId] = list;
            }
            list.Add(ov);
        }
    }

    private bool HasFallbackTransformOverride(Scene3DRenderItem item)
    {
        if (item.GameObjectPathId == 0
            || _fallbackOverridesByGoId == null
            || !_fallbackOverridesByGoId.TryGetValue(item.GameObjectPathId, out var list))
        {
            return false;
        }

        for (int i = 0; i < list.Count; i++)
        {
            if (SceneItemOverrides.MatchesSceneItemTransformOverride(item, list[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsOcclusionExempt(Scene3DRenderItem item, Scene3DHeightFog? heightFog)
    {
        if (item.IsShadowsOnly || item.IsCollider || item.IsTrigger)
        {
            return true;
        }

        if (heightFog != null && heightFog.Owns(item))
        {
            return true;
        }

        string shader = item.ShaderName;
        if (!string.IsNullOrEmpty(shader))
        {
            if (shader.Contains("Volumetric", StringComparison.OrdinalIgnoreCase)
                || shader.Contains("HeightFog", StringComparison.OrdinalIgnoreCase)
                || shader.Contains("FogVolume", StringComparison.OrdinalIgnoreCase)
                || shader.StartsWith("UI/", StringComparison.OrdinalIgnoreCase)
                || shader.Contains("/UI/", StringComparison.OrdinalIgnoreCase)
                || shader.StartsWith("GUI/", StringComparison.OrdinalIgnoreCase)
                || shader.Contains("/GUI/", StringComparison.OrdinalIgnoreCase)
                || shader.Contains("TextMeshPro", StringComparison.OrdinalIgnoreCase)
                || shader.Contains("TMP_", StringComparison.OrdinalIgnoreCase)
                || shader.Contains("Canvas", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
