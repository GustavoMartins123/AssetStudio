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
    internal ulong[] OverrideBits = Array.Empty<ulong>();
    internal uint[] LodMasks = Array.Empty<uint>();
    internal void Reset(bool releaseBuffer)
    {
        Frustum.ClearAndTrim();
        Overrides.Clear();
        if (releaseBuffer)
        {
            OverrideBits = Array.Empty<ulong>();
            LodMasks = Array.Empty<uint>();
        }
    }

    internal static ReadOnlySpan<uint> EvaluateSceneActiveLodMasks(
        Scene3DCullingAccelerator accelerator,
        in System.Numerics.Matrix4x4 projection,
        System.Numerics.Vector3 cameraPos,
        bool enableLodGroups,
        ref uint[] scratch)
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
        accelerator.EvaluateActiveLodMasks(cameraPos, fovYRad, isOrtho, orthoSize, enableLodGroups, lodBias: 1f, span);
        return span;
    }
}

internal sealed class SceneVisibilityPipeline
{
    private readonly SceneVisibilityScratch _scratch = new();
    private readonly Scene3DOcclusionCuller _culler = new();
    internal readonly List<Scene3DRenderItem> Visible = new(1024);
    internal readonly List<int> Occluded = new(512);

    internal void Reset(bool releaseBuffer)
    {
        _scratch.Reset(releaseBuffer);
        Visible.Clear();
        Occluded.Clear();
        if (releaseBuffer)
        {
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
        int culledFrustum = 0, culledFilter = 0, culledLod = 0;
        var items = snapshot.Items;
        int meshCount = gpuMeshes?.Length ?? 0;
        var activeLodMasks = SceneVisibilityScratch.EvaluateSceneActiveLodMasks(
            accelerator,
            in sysProj,
            activeCamPos,
            filters == null || filters.EnableLodGroups,
            ref _scratch.LodMasks);
        bool hasLodMasks = !activeLodMasks.IsEmpty;
        bool includeInactive = filters == null || filters.ShowInactiveObjects;
        int scanCount = includeInactive ? accelerator.TotalCount : accelerator.ActiveCount;
        bool useFrustum = frustum.HasValue;
        if (useFrustum)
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

        bool hasOutOfRangeLayers = false;
        ulong visibleLayerMask = filters != null
            ? Scene3DCullingAccelerator.BuildVisibleLayerMask(filters.VisibleLayers, out hasOutOfRangeLayers)
            : ulong.MaxValue;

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

        int write = 0;
        for (int i = 0; i < Visible.Count; i++)
        {
            var item = Visible[i];
            bool isShaderHandled = sceneShaderHandled != null && sceneShaderHandled.Contains(item.Index);
            if (runOcclusion)
            {
                var transformOverride = transformOverrides.Length > 0 ? SceneItemOverrides.FindTransformOverrideForItem(item, transformOverrides) : null;
                bool hasTransformOverride = transformOverride != null;
                int effectiveMeshIdx = animatedItemMeshIndices != null && animatedItemMeshIndices.TryGetValue(item.Index, out int animMeshIdx)
                    ? animMeshIdx
                    : item.MeshIndex;
                bool hasAnimatedMesh = effectiveMeshIdx != item.MeshIndex;
                if (!hasTransformOverride && !hasAnimatedMesh && _culler.IsOccluded(item, enableSmallFeatureCulling: true))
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
}
