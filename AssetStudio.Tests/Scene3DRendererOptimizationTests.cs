#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Viewport;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NMatrix = System.Numerics.Matrix4x4;
using NVector2 = System.Numerics.Vector2;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class Scene3DRendererOptimizationTests(ITestOutputHelper output)
{
    private const int InstanceFloatStride = 32;
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void FlatLbvh_RefitSlot_MatchesRebuildAcrossFrustumOrthoAndSphereQueries()
    {
        var data = CreateDeterministicBoundsData(count: 256, seed: 4201, includeNonStandard: true);
        var refitTree = Scene3DFlatLbvh.BuildFromSoA(
            data.Count,
            (float[])data.MinX.Clone(),
            (float[])data.MinY.Clone(),
            (float[])data.MinZ.Clone(),
            (float[])data.MaxX.Clone(),
            (float[])data.MaxY.Clone(),
            (float[])data.MaxZ.Clone(),
            (uint[])data.Flags.Clone(),
            (int[])data.OriginalIndices.Clone(),
            leafSize: 4);

        var cam = new FreeFlyCameraState
        {
            Position = new NVector3(0f, 5f, -30f),
            YawRadians = 0f,
            PitchRadians = -0.1f,
            FovDegrees = 60f,
            NearPlane = 0.5f,
            FarPlane = 200f
        };
        var frustum = ViewFrustum.FromViewProjection(cam.ComputeViewProjectionMatrix(16f / 9f));

        // Move one standard item out of the frustum, one into the frustum, resize one, and adjust a non-standard item.
        ApplyMove(refitTree, data, index: 10, new NVector3(0f, 2f, 20f), new NVector3(2f, 4f, 22f));
        ApplyMove(refitTree, data, index: 25, new NVector3(0f, 2f, -120f), new NVector3(3f, 5f, -117f));
        ApplyMove(refitTree, data, index: 77, new NVector3(-18f, -4f, 10f), new NVector3(14f, 18f, 38f));
        Assert.True(refitTree.RefitSlot(data.Count - 1, new NVector3(20f, 20f, 20f), new NVector3(10f, 10f, 10f)));
        data.MinX[data.Count - 1] = 20f;
        data.MinY[data.Count - 1] = 20f;
        data.MinZ[data.Count - 1] = 20f;
        data.MaxX[data.Count - 1] = 10f;
        data.MaxY[data.Count - 1] = 10f;
        data.MaxZ[data.Count - 1] = 10f;

        var rebuilt = Scene3DFlatLbvh.BuildFromSoA(
            data.Count,
            data.MinX,
            data.MinY,
            data.MinZ,
            data.MaxX,
            data.MaxY,
            data.MaxZ,
            data.Flags,
            data.OriginalIndices,
            leafSize: 4);

        AssertQueryParity(refitTree, rebuilt, in frustum);
    }

    [Fact]
    public void FlatLbvh_RefitDirtySlots_MatchesRebuildAndReturnsFalseAtomicallyOnInvalidUpdates()
    {
        var emptyTree = new Scene3DFlatLbvh();
        Assert.False(emptyTree.RefitSlot(0, NVector3.Zero, NVector3.One));
        Assert.False(emptyTree.RefitDirtySlots([0], [NVector3.Zero], [NVector3.One]));

        var data = CreateDeterministicBoundsData(count: 256, seed: 9103, includeNonStandard: true);
        var tree = Scene3DFlatLbvh.BuildFromSoA(
            data.Count,
            (float[])data.MinX.Clone(),
            (float[])data.MinY.Clone(),
            (float[])data.MinZ.Clone(),
            (float[])data.MaxX.Clone(),
            (float[])data.MaxY.Clone(),
            (float[])data.MaxZ.Clone(),
            (uint[])data.Flags.Clone(),
            (int[])data.OriginalIndices.Clone(),
            leafSize: 4);

        var cam = new FreeFlyCameraState
        {
            Position = new NVector3(0f, 3f, -25f),
            YawRadians = 0f,
            PitchRadians = 0f,
            FovDegrees = 65f,
            NearPlane = 0.25f,
            FarPlane = 250f
        };
        var frustum = ViewFrustum.FromViewProjection(cam.ComputeViewProjectionMatrix(4f / 3f));

        Assert.True(tree.RefitDirtySlots(ReadOnlySpan<int>.Empty, ReadOnlySpan<NVector3>.Empty, ReadOnlySpan<NVector3>.Empty));
        Assert.False(tree.RefitDirtySlots([0, 1], [NVector3.Zero], [NVector3.One, NVector3.One]));
        Assert.False(tree.RefitDirtySlots([0, 1], [NVector3.Zero, NVector3.Zero], [NVector3.One]));

        // Single-slot batch refit parity.
        int[] singleIdx = [12];
        NVector3[] singleMin = [new(-2f, 1f, 15f)];
        NVector3[] singleMax = [new(2f, 5f, 19f)];
        Assert.True(tree.RefitDirtySlots(singleIdx, singleMin, singleMax));
        SetBounds(data, 12, singleMin[0], singleMax[0]);

        // Multi-slot batch refit across distant indices.
        const int batchCount = 24;
        var batchIndices = new int[batchCount];
        var batchMins = new NVector3[batchCount];
        var batchMaxs = new NVector3[batchCount];
        for (int i = 0; i < batchCount; i++)
        {
            int idx = i * 10;
            batchIndices[i] = idx;
            float z = (i % 2 == 0) ? 12f + i * 2f : -120f - i * 3f;
            float x = (i - batchCount / 2) * 3.5f;
            batchMins[i] = new NVector3(x - 1.5f, -1f, z - 1.5f);
            batchMaxs[i] = new NVector3(x + 1.5f, 4f, z + 1.5f);
        }

        Assert.True(tree.RefitDirtySlots(batchIndices, batchMins, batchMaxs));
        for (int i = 0; i < batchCount; i++)
        {
            SetBounds(data, batchIndices[i], batchMins[i], batchMaxs[i]);
        }

        var rebuilt = Scene3DFlatLbvh.BuildFromSoA(
            data.Count,
            data.MinX,
            data.MinY,
            data.MinZ,
            data.MaxX,
            data.MaxY,
            data.MaxZ,
            data.Flags,
            data.OriginalIndices,
            leafSize: 4);

        AssertQueryParity(tree, rebuilt, in frustum);

        // Snapshot current query outputs before testing invalid/atomic rejection cases.
        var beforeFrustum = QueryFrustumSorted(tree, in frustum, includeShadowsOnly: true);
        var beforeSphere = QuerySphereSorted(tree, new NVector3(0f, 0f, 15f), 25f);

        int nanIdx = data.Count - 2;
        int invertedIdx = data.Count - 1;
        Assert.False(tree.RefitSlot(-1, NVector3.Zero, NVector3.One));
        Assert.False(tree.RefitSlot(9999, NVector3.Zero, NVector3.One));
        Assert.False(tree.RefitSlot(5, new NVector3(float.NaN, 0f, 0f), NVector3.One));
        Assert.False(tree.RefitSlot(5, new NVector3(5f, 5f, 5f), new NVector3(1f, 1f, 1f)));
        Assert.False(tree.RefitSlot(nanIdx, NVector3.Zero, NVector3.One));
        Assert.False(tree.RefitSlot(invertedIdx, NVector3.Zero, NVector3.One));

        // Atomic failure: valid first item must remain untouched when a later item fails validation.
        Assert.False(tree.RefitDirtySlots(
            [12, 9999],
            [new NVector3(500f, 500f, 500f), NVector3.Zero],
            [new NVector3(502f, 502f, 502f), NVector3.One]));
        Assert.False(tree.RefitDirtySlots(
            [12, 5],
            [new NVector3(500f, 500f, 500f), new NVector3(float.NaN, 0f, 0f)],
            [new NVector3(502f, 502f, 502f), NVector3.One]));
        Assert.False(tree.RefitDirtySlots(
            [12, nanIdx],
            [new NVector3(500f, 500f, 500f), NVector3.Zero],
            [new NVector3(502f, 502f, 502f), NVector3.One]));

        Assert.Equal(beforeFrustum, QueryFrustumSorted(tree, in frustum, includeShadowsOnly: true));
        Assert.Equal(beforeSphere, QuerySphereSorted(tree, new NVector3(0f, 0f, 15f), 25f));
    }

    [Fact]
    public void FlatLbvh_CloneWithPrivateBounds_IsolatesMutationsFromOriginal()
    {
        var data = CreateDeterministicBoundsData(count: 128, seed: 5517, includeNonStandard: false);
        var original = Scene3DFlatLbvh.BuildFromSoA(
            data.Count,
            (float[])data.MinX.Clone(),
            (float[])data.MinY.Clone(),
            (float[])data.MinZ.Clone(),
            (float[])data.MaxX.Clone(),
            (float[])data.MaxY.Clone(),
            (float[])data.MaxZ.Clone(),
            (uint[])data.Flags.Clone(),
            (int[])data.OriginalIndices.Clone(),
            leafSize: 4);

        var cam = new FreeFlyCameraState
        {
            Position = new NVector3(0f, 0f, -20f),
            YawRadians = 0f,
            PitchRadians = 0f,
            FovDegrees = 60f,
            NearPlane = 0.5f,
            FarPlane = 120f
        };
        var frustum = ViewFrustum.FromViewProjection(cam.ComputeViewProjectionMatrix(16f / 9f));

        var originalFrustumBefore = QueryFrustumSorted(original, in frustum, includeShadowsOnly: true);
        var originalSphereBefore = QuerySphereSorted(original, new NVector3(0f, 0f, 10f), 12f);
        var originalOrthoBefore = QueryOrthoBoxSorted(original, out float originalMaxZBefore);

        var clone = original.CloneWithPrivateBounds();
        var movedMin = new NVector3(-1f, -1f, 8f);
        var movedMax = new NVector3(1f, 1f, 10f);
        Assert.True(clone.RefitSlot(0, movedMin, movedMax));
        SetBounds(data, 0, movedMin, movedMax);

        int[] batchIndices = [1, 2, 3, 4];
        NVector3[] batchMins =
        [
            new(-3f, -1f, 9f),
            new(2f, -1f, 9f),
            new(0f, -1f, -200f),
            new(0f, 3f, 11f)
        ];
        NVector3[] batchMaxs =
        [
            new(-1f, 1f, 11f),
            new(4f, 1f, 11f),
            new(2f, 1f, -198f),
            new(2f, 5f, 13f)
        ];
        Assert.True(clone.RefitDirtySlots(batchIndices, batchMins, batchMaxs));
        for (int i = 0; i < batchIndices.Length; i++)
        {
            SetBounds(data, batchIndices[i], batchMins[i], batchMaxs[i]);
        }

        // Original tree must remain completely unaffected.
        Assert.Equal(originalFrustumBefore, QueryFrustumSorted(original, in frustum, includeShadowsOnly: true));
        Assert.Equal(originalSphereBefore, QuerySphereSorted(original, new NVector3(0f, 0f, 10f), 12f));
        Assert.Equal(originalOrthoBefore, QueryOrthoBoxSorted(original, out float originalMaxZAfter));
        Assert.Equal(originalMaxZBefore, originalMaxZAfter);

        // Clone must match a fresh rebuild from the mutated bounds.
        var rebuilt = Scene3DFlatLbvh.BuildFromSoA(
            data.Count,
            data.MinX,
            data.MinY,
            data.MinZ,
            data.MaxX,
            data.MaxY,
            data.MaxZ,
            data.Flags,
            data.OriginalIndices,
            leafSize: 4);
        AssertQueryParity(clone, rebuilt, in frustum);
    }

    [Fact]
    public void CullingAccelerator_EvaluateFrustumIntoCache_RetainsOffFrustumAlphaBlendShadowCasters()
    {
        var items = new List<Scene3DRenderItem>
        {
            CreateRenderItem(0, meshIndex: 0, z: -50f, castShadows: Renderer.ShadowCastingModeOn, alphaMode: 0),
            CreateRenderItem(1, meshIndex: 0, z: -50f, castShadows: Renderer.ShadowCastingModeOn, alphaMode: 2),
            CreateRenderItem(2, meshIndex: 0, z: -50f, castShadows: Renderer.ShadowCastingModeOff, alphaMode: 2),
            CreateRenderItem(3, meshIndex: 0, z: -50f, castShadows: Renderer.ShadowCastingModeOn, alphaMode: 0, isCollider: true)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "OffFrustumAlphaBlendShadows",
            UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0, Name = "Box", LocalMin = -NVector3.One, LocalMax = NVector3.One }],
            Items = items,
            BoundsMin = new NVector3(-10f, -10f, -60f),
            BoundsMax = new NVector3(10f, 10f, 10f)
        };

        var accelerator = new Scene3DCullingAccelerator(snapshot);
        var cam = new FreeFlyCameraState
        {
            Position = NVector3.Zero,
            YawRadians = 0f,
            PitchRadians = 0f,
            FovDegrees = 60f,
            NearPlane = 0.5f,
            FarPlane = 100f
        };
        var vp = cam.ComputeViewProjectionMatrix(16f / 9f);
        var frustum = ViewFrustum.FromViewProjection(vp);

        var cache = new Scene3DFrustumEvaluationCache();
        accelerator.EvaluateFrustumIntoCache(in vp, in frustum, includeInactive: true, cache);

        Assert.Equal(0, cache.TotalPassedCount);
        Assert.Equal(2, cache.ActiveFailedShadowCount);
        Assert.Equal(2, cache.TotalFailedShadowCount);

        var origIndices = accelerator.OriginalItemIndices;
        var flags = accelerator.PackedFlagsAndLayers;
        var failedItemIndices = new HashSet<int>();
        for (int i = 0; i < cache.TotalFailedShadowCount; i++)
        {
            int slot = cache.FailedShadowEligibleSlots[i];
            int itemIdx = origIndices[slot];
            failedItemIndices.Add(itemIdx);
            if (itemIdx == 1)
            {
                const uint expected = Scene3DCullingAccelerator.FlagCastShadows | Scene3DCullingAccelerator.FlagIsAlphaBlend;
                Assert.Equal(expected, flags[slot] & expected);
            }
        }

        Assert.Contains(0, failedItemIndices);
        Assert.Contains(1, failedItemIndices);
        Assert.DoesNotContain(2, failedItemIndices);
        Assert.DoesNotContain(3, failedItemIndices);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SceneVisibilityPipeline_LbvhAndLinearPaths_MatchVisibilityAndTelemetryForNullAndNonNullFilters(bool unifiedPresented)
    {
        var snapshot = CreateVisibilityParitySnapshot(itemCount: 2240, meshCount: 8, seed: 7331);
        var accelerator = new Scene3DCullingAccelerator(snapshot);

        var gpuMeshes = new SceneUniqueGpuMesh[8];
        for (int m = 0; m < 7; m++)
        {
            gpuMeshes[m] = new SceneUniqueGpuMesh { IndexCount = 36 };
        }

        var cam = new FreeFlyCameraState
        {
            Position = new NVector3(0f, 8f, -40f),
            YawRadians = 0f,
            PitchRadians = -0.08f,
            FovDegrees = 60f,
            NearPlane = 0.5f,
            FarPlane = 200f
        };
        var proj = cam.ComputeProjectionMatrix(16f / 9f);
        var vp = cam.ComputeViewMatrix() * proj;
        var frustum = ViewFrustum.FromViewProjection(vp);

        var allLayers = new HashSet<int>(Enumerable.Range(0, 32));
        Scene3DFilterOptions[] filterCases =
        [
            new(ShowRenderers: true, ShowColliders: true, ShowTriggers: true, ShowInactiveObjects: true, EnableFrustumCulling: true, VisibleLayers: null, EnableOcclusionCulling: false, EnableLodGroups: false),
            new(ShowRenderers: true, ShowColliders: false, ShowTriggers: true, ShowInactiveObjects: true, EnableFrustumCulling: true, VisibleLayers: null, EnableOcclusionCulling: false, EnableLodGroups: false),
            new(ShowRenderers: true, ShowColliders: true, ShowTriggers: false, ShowInactiveObjects: false, EnableFrustumCulling: true, VisibleLayers: null, EnableOcclusionCulling: false, EnableLodGroups: false),
            new(ShowRenderers: false, ShowColliders: true, ShowTriggers: true, ShowInactiveObjects: false, EnableFrustumCulling: true, VisibleLayers: null, EnableOcclusionCulling: false, EnableLodGroups: false)
        ];

        var regularRenderer = snapshot.Items.First(it => it.IsActive && !it.IsCollider && !it.IsShadowsOnly && it.MeshIndex < 7);
        var shadowsOnlyRenderer = snapshot.Items.First(it => it.IsActive && !it.IsCollider && it.IsShadowsOnly && it.MeshIndex < 7);
        Scene3DLiveTransformOverride[] overrides =
        [
            new(regularRenderer.SourceFileName, regularRenderer.GameObjectPathId, NMatrix.CreateTranslation(0f, 4f, 15f), IsActive: true),
            new(shadowsOnlyRenderer.SourceFileName, shadowsOnlyRenderer.GameObjectPathId, NMatrix.CreateTranslation(2f, 4f, 15f), IsActive: true)
        ];

        var lbvhPipeline = new SceneVisibilityPipeline();
        var linearPipeline = new SceneVisibilityPipeline();

        foreach (var filters in filterCases)
        {
            var lbvhStats = lbvhPipeline.Cull(
                snapshot, accelerator, in proj, in vp, cam.Position, frustum,
                filters, waitingForShaderFrame: false, unifiedPresented, gpuMeshes, overrides);
            var lbvhVisible = lbvhPipeline.Visible.Select(static it => it.Index).Order().ToArray();

            var linearStats = linearPipeline.Cull(
                snapshot, accelerator, in proj, in vp, cam.Position, frustum,
                filters with { VisibleLayers = allLayers }, waitingForShaderFrame: false, unifiedPresented, gpuMeshes, overrides);
            var linearVisible = linearPipeline.Visible.Select(static it => it.Index).Order().ToArray();

            Assert.Equal(linearStats, lbvhStats);
            Assert.Equal(linearVisible, lbvhVisible);
            Assert.DoesNotContain(snapshot.Items.First(it => it.IsCollider && it.IsShadowsOnly).Index, lbvhVisible);
        }

        // Verify filters == null uses LBVH with includeShadowsOnly = true and preserves shadows-only items and colliders.
        var nullStats = lbvhPipeline.Cull(
            snapshot, accelerator, in proj, in vp, cam.Position, frustum,
            filters: null, waitingForShaderFrame: false, unifiedPresented, gpuMeshes, overrides);
        var nullVisible = lbvhPipeline.Visible.Select(static it => it.Index).Order().ToArray();

        var (expectedNullVisible, expectedNullFrustum, expectedNullFilter) = EvaluateNullFilterReference(
            snapshot, in frustum, unifiedPresented, gpuMeshes, overrides);
        Assert.Equal(expectedNullFilter, nullStats.Filter);
        Assert.Equal(expectedNullFrustum, nullStats.Frustum);
        Assert.Equal(0, nullStats.Lod);
        Assert.Equal(expectedNullVisible, nullVisible);

        var shadowsOnlyCollider = snapshot.Items.First(it => it.IsActive && it.IsCollider && it.IsShadowsOnly && it.MeshIndex < 7);
        Assert.Contains(shadowsOnlyCollider.Index, nullVisible);
        Assert.Contains(shadowsOnlyRenderer.Index, nullVisible);

        // Verify Reset(false) returns pooled override lists cleanly without corrupting subsequent queries.
        lbvhPipeline.Reset(releaseBuffer: false);
        var nullStatsAfterReset = lbvhPipeline.Cull(
            snapshot, accelerator, in proj, in vp, cam.Position, frustum,
            filters: null, waitingForShaderFrame: false, unifiedPresented, gpuMeshes, overrides);
        Assert.Equal(nullStats, nullStatsAfterReset);
        Assert.Equal(nullVisible, lbvhPipeline.Visible.Select(static it => it.Index).Order().ToArray());

        // Verify sub-threshold (< 2048) linear path keeps matching semantics.
        var smallSnapshot = CreateVisibilityParitySnapshot(itemCount: 512, meshCount: 8, seed: 3119);
        var smallAccel = new Scene3DCullingAccelerator(smallSnapshot);
        var smallStats = linearPipeline.Cull(
            smallSnapshot, smallAccel, in proj, in vp, cam.Position, frustum,
            filters: null, waitingForShaderFrame: false, unifiedPresented, gpuMeshes, Array.Empty<Scene3DLiveTransformOverride>());
        var smallVisible = linearPipeline.Visible.Select(static it => it.Index).Order().ToArray();
        var (expectedSmallVisible, expectedSmallFrustum, expectedSmallFilter) = EvaluateNullFilterReference(
            smallSnapshot, in frustum, unifiedPresented, gpuMeshes, Array.Empty<Scene3DLiveTransformOverride>());
        Assert.Equal(expectedSmallFilter, smallStats.Filter);
        Assert.Equal(expectedSmallFrustum, smallStats.Frustum);
        Assert.Equal(expectedSmallVisible, smallVisible);
    }

    [Fact]
    public void Scene3DOcclusionCuller_SupportsResolutionsAbove512x288WithoutClamping()
    {
        var defaultCuller = new Scene3DOcclusionCuller();
        var culler768 = new Scene3DOcclusionCuller(width: 768, height: 432);
        var culler1024 = new Scene3DOcclusionCuller(width: 1024, height: 576);

        Assert.Equal(768, culler768.Width);
        Assert.Equal(432, culler768.Height);
        Assert.Equal(11, culler768.MipCount);
        Assert.Equal(1024, culler1024.Width);
        Assert.Equal(576, culler1024.Height);
        Assert.True(culler768.ComputeRecommendedTriangleBudget() > defaultCuller.ComputeRecommendedTriangleBudget());
        Assert.True(culler1024.ComputeRecommendedTriangleBudget() > culler768.ComputeRecommendedTriangleBudget());
        Assert.True(culler768.ComputeRecommendedMaxOccluders() > defaultCuller.ComputeRecommendedMaxOccluders());

        var cam = new FreeFlyCameraState
        {
            Position = NVector3.Zero,
            YawRadians = 0f,
            PitchRadians = 0f,
            FovDegrees = 60f,
            NearPlane = 0.2f,
            FarPlane = 200f
        };
        var vp = cam.ComputeViewProjectionMatrix(768f / 432f);
        var wall = CreateRenderItem(
            0,
            meshIndex: 0,
            worldMin: new NVector3(-8f, -5f, 9.5f),
            worldMax: new NVector3(8f, 5f, 10.5f));
        var wallOccluder = CreateUnitBoxOccluder(new NVector3(-8f, -5f, -0.5f), new NVector3(8f, 5f, 0.5f));
        var frontBox = CreateRenderItem(
            1,
            meshIndex: 0,
            worldMin: new NVector3(-0.5f, -0.5f, 4.5f),
            worldMax: new NVector3(0.5f, 0.5f, 5.5f));
        var behindBox = CreateRenderItem(
            2,
            meshIndex: 0,
            worldMin: new NVector3(-0.5f, -0.5f, 19.5f),
            worldMax: new NVector3(0.5f, 0.5f, 20.5f));

        culler768.BeginFrame(in vp, cam.Position, cam.NearPlane, 768f, 432f);
        culler768.RasterizeOccluders([wall], [wallOccluder]);

        Assert.Equal(1, culler768.RasterizedOccluderCount);
        Assert.True(culler768.IsOccluded(behindBox, enableSmallFeatureCulling: false));
        Assert.False(culler768.IsOccluded(frontBox, enableSmallFeatureCulling: false));
    }

    [Fact]
    public void SceneDrawPlanner_OverlaysMaintainStrictBackToFrontOrderAndBatchOnlyContiguousMatchingKeys()
    {
        var planner = new SceneDrawPlanner();
        var gpuMeshes = Enumerable.Range(0, 5)
            .Select(static _ => new SceneUniqueGpuMesh { IndexCount = 12 })
            .ToArray();

        // Alternating distinct mesh keys along +Z, including equal-distance tie-breaking and one contiguous pair.
        var items = new List<Scene3DRenderItem>
        {
            CreateRenderItem(index: 1, meshIndex: 0, z: 50f, alphaMode: 2),
            CreateRenderItem(index: 2, meshIndex: 1, z: 40f, alphaMode: 2),
            CreateRenderItem(index: 3, meshIndex: 0, z: 30f, alphaMode: 2),
            CreateRenderItem(index: 9, meshIndex: 2, z: 25f, alphaMode: 2),
            CreateRenderItem(index: 4, meshIndex: 2, z: 25f, alphaMode: 2),
            CreateRenderItem(index: 7, meshIndex: 3, z: 25f, alphaMode: 2),
            CreateRenderItem(index: 5, meshIndex: 1, z: 20f, alphaMode: 2),
            CreateRenderItem(index: 6, meshIndex: 4, z: 15f, alphaMode: 2),
            CreateRenderItem(index: 8, meshIndex: 4, z: 14f, alphaMode: 2),
            CreateRenderItem(index: 10, meshIndex: 0, z: 10f, alphaMode: 2)
        };

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "OverlayOrdering",
            Items = items
        };

        var counts = planner.Build(
            items, gpuMeshes, animatedItemMeshIndices: null, gpuTextures: null, gpuTexAlpha: null,
            enableSceneTextures: false, usePbrShader: false, isUnifiedSingle: false,
            liveOverride: null, transformOverrides: [], sessionSlots: [], singleAssetTints: null,
            liveOverrideBaseTexId: 0, liveOverrideNormalTexId: 0, liveOverrideMaskTexId: 0,
            liveOverrideEmissionTexId: 0, liveOverrideBaseHasAlpha: false);
        Assert.Equal((0, items.Count), counts);

        int written = planner.Pack(
            items.Count, snapshot, NVector3.Zero, liveOverride: null,
            transformOverrides: [], sessionSlots: [], singleAssetTints: null);
        Assert.Equal(items.Count, written);

        (int Mesh, int Count)[] expectedSpans =
        [
            (0, 1),
            (1, 1),
            (0, 1),
            (2, 1),
            (3, 1),
            (2, 1),
            (1, 1),
            (4, 2),
            (0, 1)
        ];
        Assert.Equal(expectedSpans, planner.Overlays.Select(static s => (s.Key.MeshIndex, s.Count)).ToArray());

        for (int i = 1; i < planner.Overlays.Count; i++)
        {
            Assert.True(planner.Overlays[i - 1].MinDistSq >= planner.Overlays[i].MinDistSq);
        }

        float[] expectedZOrder = [50f, 40f, 30f, 25f, 25f, 25f, 20f, 15f, 14f, 10f];
        var actualZOrder = new List<float>(items.Count);
        foreach (var span in planner.Overlays)
        {
            for (int inst = 0; inst < span.Count; inst++)
            {
                int offset = (span.BaseInstance + inst) * InstanceFloatStride;
                actualZOrder.Add(planner.InstanceData[offset + 14]);
            }
        }
        Assert.Equal(expectedZOrder, actualZOrder);
    }

    [Fact]
    public void SceneDrawPlanner_StaticFrameCacheHitsAndInvalidatesOnCameraTransformOrMaterialChange()
    {
        var planner = new SceneDrawPlanner();
        var gpuMeshes = new[] { new SceneUniqueGpuMesh { IndexCount = 12 } };
        var opaqueItem = CreateRenderItem(index: 0, meshIndex: 0, z: 5f, alphaMode: 0, gameObjectPathId: 100L, materialPathId: 500L);
        var overlayNear = CreateRenderItem(index: 1, meshIndex: 0, z: 10f, alphaMode: 2, gameObjectPathId: 101L, materialPathId: 501L);
        var overlayFar = CreateRenderItem(index: 2, meshIndex: 0, z: 40f, alphaMode: 2, gameObjectPathId: 102L, materialPathId: 502L);
        var items = new List<Scene3DRenderItem> { opaqueItem, overlayNear, overlayFar };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "CacheInvalidation",
            UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0, Name = "Quad", LocalMin = new(-0.5f, -0.5f, -0.5f), LocalMax = new(0.5f, 0.5f, 0.5f) }],
            Items = items
        };

        var counts1 = planner.Build(items, gpuMeshes, null, null, null, false, false, false, null, [], [], null, 0, 0, 0, 0, false);
        Assert.Equal((1, 2), counts1);
        int cursor1 = planner.Pack(items.Count, snapshot, NVector3.Zero, null, [], [], null);
        Assert.Equal(3, cursor1);
        var packedCopy1 = planner.InstanceData.AsSpan(0, cursor1 * InstanceFloatStride).ToArray();
        float firstOverlayZFromOrigin = planner.InstanceData[planner.Overlays[0].BaseInstance * InstanceFloatStride + 14];
        Assert.Equal(40f, firstOverlayZFromOrigin);

        // Static-frame cache hit with identical inputs preserves counts, cursor, and instance data.
        var countsHit = planner.Build(items, gpuMeshes, null, null, null, false, false, false, null, [], [], null, 0, 0, 0, 0, false);
        int cursorHit = planner.Pack(items.Count, snapshot, NVector3.Zero, null, [], [], null);
        Assert.Equal(counts1, countsHit);
        Assert.Equal(cursor1, cursorHit);
        Assert.Equal(packedCopy1, planner.InstanceData.AsSpan(0, cursorHit * InstanceFloatStride).ToArray());

        // Camera change reverses back-to-front overlay order.
        int cursorCamMoved = planner.Pack(items.Count, snapshot, new NVector3(0f, 0f, 100f), null, [], [], null);
        Assert.Equal(3, cursorCamMoved);
        float firstOverlayZFromFar = planner.InstanceData[planner.Overlays[0].BaseInstance * InstanceFloatStride + 14];
        Assert.Equal(10f, firstOverlayZFromFar);

        // Transform override change updates packed world matrix translation.
        var movedMatrix = NMatrix.CreateTranslation(12f, 3f, -5f);
        Scene3DLiveTransformOverride[] transformOverrides =
        [
            new(opaqueItem.SourceFileName, opaqueItem.GameObjectPathId, movedMatrix, IsActive: true)
        ];
        var countsMoved = planner.Build(items, gpuMeshes, null, null, null, false, false, false, null, transformOverrides, [], null, 0, 0, 0, 0, false);
        int cursorMoved = planner.Pack(items.Count, snapshot, NVector3.Zero, null, transformOverrides, [], null);
        Assert.Equal((1, 2), countsMoved);
        Assert.Equal(3, cursorMoved);
        int opaqueOffset = planner.Cullable[0].BaseInstance * InstanceFloatStride;
        Assert.Equal(12f, planner.InstanceData[opaqueOffset + 12]);
        Assert.Equal(3f, planner.InstanceData[opaqueOffset + 13]);
        Assert.Equal(-5f, planner.InstanceData[opaqueOffset + 14]);

        // Material session slot override turning opaque item into alpha-blend moves it to Overlays.
        var slot = new SessionMaterialSlot(
            new Scene3DEditKey(opaqueItem.MaterialSourceFileName, opaqueItem.MaterialPathId),
            new MaterialLivePreviewOverride
            {
                MaterialSourceFileName = opaqueItem.MaterialSourceFileName,
                MaterialPathId = opaqueItem.MaterialPathId,
                AlphaMode = 2,
                Tint = new NVector4(1f, 0.5f, 0.25f, 0.5f)
            });
        var countsMat = planner.Build(items, gpuMeshes, null, null, null, false, false, false, null, transformOverrides, [slot], null, 0, 0, 0, 0, false);
        Assert.Equal((0, 3), countsMat);
        int cursorMat = planner.Pack(items.Count, snapshot, NVector3.Zero, null, transformOverrides, [slot], null);
        Assert.Equal(3, cursorMat);
        Assert.Empty(planner.Cullable);
        Assert.NotEmpty(planner.Overlays);
    }

    [Fact]
    public void TemporalAntialiasingCameraState_ConvergesFreezesStaticJitterAndResetsOnMovementCutOrResize()
    {
        var taa = new TemporalAntialiasingCameraState(cameraId: 3) { SampleCount = 8 };
        Assert.False(taa.HasHistory);
        Assert.False(taa.IsConverged);

        _ = taa.AdvanceFrame(128, 72, cameraCut: false, cameraStatic: true);
        Assert.True(taa.HasHistory);
        Assert.True(taa.WasHistoryReset);
        Assert.False(taa.IsConverged);

        for (int i = 0; i < taa.SampleCount; i++)
        {
            Assert.False(taa.IsConverged);
            _ = taa.AdvanceFrame(128, 72, cameraCut: false, cameraStatic: true);
        }

        Assert.True(taa.IsConverged);
        var frozenPixels = taa.CurrentJitterPixels;
        var frozenUv = taa.CurrentJitterUv;
        int frozenFrameIndex = taa.FrameIndex;

        for (int i = 0; i < 3; i++)
        {
            var jitter = taa.AdvanceFrame(128, 72, cameraCut: false, cameraStatic: true);
            Assert.True(taa.IsConverged);
            Assert.False(taa.WasHistoryReset);
            Assert.Equal(frozenFrameIndex, taa.FrameIndex);
            Assert.Equal(frozenPixels, jitter);
            Assert.Equal(frozenUv, taa.CurrentJitterUv);
            Assert.Equal(frozenUv, taa.PreviousJitterUv);
        }

        var movedJitter = taa.AdvanceFrame(128, 72, cameraCut: false, cameraStatic: false);
        Assert.False(taa.IsConverged);
        Assert.Equal(0, taa.ConvergedFrames);
        Assert.Equal(frozenFrameIndex + 1, taa.FrameIndex);
        Assert.NotEqual(frozenPixels, movedJitter);

        _ = taa.AdvanceFrame(128, 72, cameraCut: true, cameraStatic: false);
        Assert.Equal(0, taa.FrameIndex);
        Assert.True(taa.WasHistoryReset);
        Assert.False(taa.IsConverged);

        _ = taa.AdvanceFrame(256, 144, cameraCut: false, cameraStatic: true);
        Assert.Equal(0, taa.FrameIndex);
        Assert.True(taa.WasHistoryReset);
        Assert.False(taa.IsConverged);
    }

    [Fact]
    public void SceneFrameBuilder_ComputeRenderSignature_TracksAdditionalLightsInteractiveQualityAndTemporalState()
    {
        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "SigTest" };
        var baseHdrp = new Scene3DHdrpLight(
            Radius: 0.25f,
            FadeDistance: 50f,
            ApplyRangeAttenuation: true,
            AffectDiffuse: true,
            AffectSpecular: true,
            SpotShape: 0,
            CastsShadows: true,
            ShadowDimmer: 1f);
        var baseLight = new Scene3DLightInfo(
            Name: "KeyPoint",
            Kind: LightType.Point,
            DirectionOrPositionRH: new NVector3(1f, 2f, 3f),
            ColorRgb: new NVector3(1f, 0.9f, 0.8f),
            Intensity: 2.5f,
            Range: 15f,
            IsEnabled: true,
            SpotAngle: 45f,
            ShadowType: 1)
        {
            Hdrp = baseHdrp
        };
        var baseLighting = new Scene3DEffectiveLighting(
            KeyLightDirection: NVector3.UnitY,
            KeyLightColor: NVector3.One,
            FillLightDirection: -NVector3.UnitX,
            FillLightColor: new NVector3(0.2f),
            AmbientColor: new NVector3(0.1f),
            UsingSceneLights: true,
            SummaryText: "Baseline")
        {
            AdditionalLights = [baseLight],
            UseSceneLights = true
        };

        var request = new Scene3DShaderViewRequest(
            ViewRightHanded: NMatrix.Identity,
            ProjectionOpenGl: NMatrix.Identity,
            EyeRightHanded: NVector3.Zero,
            PixelWidth: 320,
            PixelHeight: 180,
            Snapshot: snapshot,
            Items: Array.Empty<Scene3DShaderViewItem>(),
            IsInteractiveQuality: false,
            EffectiveLighting: baseLighting);

        var options = Scene3DShaderRenderOptions.UnifiedDefault;
        int baseline = SceneFrameBuilder.ComputeRenderSignature(request, Scene3DDisplayMode.LitPbr, Array.Empty<Scene3DShaderDraw>(), options, hasUnconvergedTemporalState: false);
        Assert.Equal(baseline, SceneFrameBuilder.ComputeRenderSignature(request, Scene3DDisplayMode.LitPbr, Array.Empty<Scene3DShaderDraw>(), options, hasUnconvergedTemporalState: false));

        Assert.NotEqual(baseline, SceneFrameBuilder.ComputeRenderSignature(request with { IsInteractiveQuality = true }, Scene3DDisplayMode.LitPbr, Array.Empty<Scene3DShaderDraw>(), options, hasUnconvergedTemporalState: false));
        Assert.NotEqual(baseline, SceneFrameBuilder.ComputeRenderSignature(request, Scene3DDisplayMode.LitPbr, Array.Empty<Scene3DShaderDraw>(), options, hasUnconvergedTemporalState: true));

        Scene3DLightInfo[] mutatedLights =
        [
            baseLight with { Intensity = 4.0f },
            baseLight with { ColorRgb = new NVector3(0.4f, 0.9f, 1f) },
            baseLight with { Range = 30f },
            baseLight with { SpotAngle = 60f },
            baseLight with { ShadowType = 2 },
            baseLight with { DirectionOrPositionRH = new NVector3(2f, 2f, 3f) },
            baseLight with { Hdrp = baseHdrp with { Radius = 1.25f } },
            baseLight with { Hdrp = baseHdrp with { ShadowDimmer = 0.4f } }
        ];

        foreach (var mutated in mutatedLights)
        {
            var mutatedRequest = request with { EffectiveLighting = baseLighting with { AdditionalLights = [mutated] } };
            int sig = SceneFrameBuilder.ComputeRenderSignature(mutatedRequest, Scene3DDisplayMode.LitPbr, Array.Empty<Scene3DShaderDraw>(), options, hasUnconvergedTemporalState: false);
            Assert.NotEqual(baseline, sig);
        }
    }

    [Fact]
    public void SceneRenderingCoordinator_ExplicitFrameSpacingPreservesIdleAndPendingDemand()
    {
        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "Frame timing" };
        using var state = new Scene3DShaderViewSessionState
        {
            Snapshot = snapshot,
            HasRenderedUnifiedFrame = true,
            LastCapturedDirtyVersion = 10L
        };
        var host = new ConfigurableSceneRenderingHost { CurrentSnapshot = snapshot, DirtyVersion = 10L };
        using var coordinator = new SceneRenderingCoordinator(state, host);
        Assert.Throws<ArgumentOutOfRangeException>(() => coordinator.MinimumFrameIntervalMs = -1);
        Assert.Equal(0, coordinator.MinimumFrameIntervalMs);
        coordinator.MinimumFrameIntervalMs = 500;
        Assert.Equal(-1, coordinator.GetNextFrameLoopDelayMs());
        state.NeedsFrameRefresh = true;
        Assert.Equal(0, coordinator.GetNextFrameLoopDelayMs());
        state.LastStreamingRenderTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency;
        Assert.Equal(500, coordinator.GetNextFrameLoopDelayMs());
        Assert.True(state.NeedsFrameRefresh);
        host.IsWindowMinimized = true;
        Assert.Equal(-1, coordinator.GetNextFrameLoopDelayMs());
        host.IsWindowMinimized = false;
        coordinator.MinimumFrameIntervalMs = 0;
        Assert.Equal(0, coordinator.GetNextFrameLoopDelayMs());
    }

    [Fact]
    public void SceneRenderingCoordinator_FrameLoopDemandAndActivePresentTokenLatch()
    {
        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "CoordinatorDemand" };
        using var state = new Scene3DShaderViewSessionState
        {
            Snapshot = snapshot,
            HasRenderedUnifiedFrame = true,
            LastCapturedDirtyVersion = 10L
        };
        var host = new ConfigurableSceneRenderingHost
        {
            CurrentSnapshot = snapshot,
            DirtyVersion = 10L
        };
        using var coordinator = new SceneRenderingCoordinator(state, host);

        Assert.Equal(-1, coordinator.GetNextFrameLoopDelayMs());
        Assert.False(coordinator.ShouldKeepFrameLoopAlive());

        host.DirtyVersion = 11L;
        Assert.Equal(0, coordinator.GetNextFrameLoopDelayMs());
        Assert.True(coordinator.ShouldKeepFrameLoopAlive());
        host.DirtyVersion = 10L;

        state.NeedsFrameRefresh = true;
        Assert.Equal(0, coordinator.GetNextFrameLoopDelayMs());
        Assert.True(coordinator.ShouldKeepFrameLoopAlive());
        state.NeedsFrameRefresh = false;

        state.HasUnconvergedTemporalState = true;
        Assert.Equal(0, coordinator.GetNextFrameLoopDelayMs());
        Assert.True(coordinator.ShouldKeepFrameLoopAlive());
        state.HasUnconvergedTemporalState = false;

        state.DeferredPresentRetry = true;
        Assert.Equal(0, coordinator.GetNextFrameLoopDelayMs());
        Assert.True(coordinator.ShouldKeepFrameLoopAlive());
        state.DeferredPresentRetry = false;

        host.IsWindowMinimized = true;
        state.NeedsFrameRefresh = true;
        state.HasUnconvergedTemporalState = true;
        Assert.Equal(-1, coordinator.GetNextFrameLoopDelayMs());
        Assert.False(coordinator.ShouldKeepFrameLoopAlive());
        host.IsWindowMinimized = false;
        state.NeedsFrameRefresh = false;
        state.HasUnconvergedTemporalState = false;

        // ActivePresentToken polls on a bounded watchdog interval (avoiding tight 0 ms spin) until cleared by completion, error, suspend, stop, or watchdog recovery.
        var observeMethod = typeof(SceneRenderingCoordinator).GetMethod("ObserveInFlightPresentTask", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(observeMethod);

        state.Generation = 1;
        Volatile.Write(ref state.ActivePresentToken, 42L);
        Assert.Equal(16, coordinator.GetNextFrameLoopDelayMs());
        Assert.True(coordinator.ShouldKeepFrameLoopAlive());

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        observeMethod.Invoke(coordinator, [tcs.Task, 42L, 1, "TestPresent"]);
        Assert.Equal(42L, Volatile.Read(ref state.ActivePresentToken));
        tcs.SetResult(true);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref state.ActivePresentToken) == 0L, TimeSpan.FromSeconds(2)));
        Assert.Equal(-1, coordinator.GetNextFrameLoopDelayMs());
        Assert.False(coordinator.ShouldKeepFrameLoopAlive());

        // Stale token completion must not clear a newer active present token.
        Volatile.Write(ref state.ActivePresentToken, 99L);
        observeMethod.Invoke(coordinator, [Task.CompletedTask, 42L, 1, "StalePresent"]);
        Assert.Equal(99L, Volatile.Read(ref state.ActivePresentToken));

        // Faulted present task must clear its matching token cleanly.
        var faulted = Task.FromException(new InvalidOperationException("simulated present failure"));
        observeMethod.Invoke(coordinator, [faulted, 99L, 1, "FaultedPresent"]);
        Assert.Equal(0L, Volatile.Read(ref state.ActivePresentToken));

        // Suspend and Stop both clear the latch immediately.
        Volatile.Write(ref state.ActivePresentToken, 77L);
        coordinator.SuspendForHiddenTab();
        Assert.Equal(0L, Volatile.Read(ref state.ActivePresentToken));
        Assert.Equal(-1, coordinator.GetNextFrameLoopDelayMs());
        Assert.False(coordinator.ShouldKeepFrameLoopAlive());

        coordinator.ResumeAfterHiddenTab();
        Volatile.Write(ref state.ActivePresentToken, 88L);
        coordinator.Stop();
        Assert.Equal(0L, Volatile.Read(ref state.ActivePresentToken));
    }

    [Fact]
    public void PipelineCacheKey_UsesStructuralEqualityForDistinctColorTargetFormatArrays()
    {
        var sceneRendererType = typeof(ShaderPreviewRenderer.SceneRenderer);
        var keyType = sceneRendererType.GetNestedType("PipelineCacheKey", BindingFlags.NonPublic);
        var colorTargetFormatsKeyType = sceneRendererType.GetNestedType("ColorTargetFormatsKey", BindingFlags.NonPublic);
        Assert.NotNull(keyType);
        Assert.NotNull(colorTargetFormatsKeyType);

        var fromFormats = colorTargetFormatsKeyType!.GetMethod("From", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(fromFormats);

        ShaderContentDigest emptyDigest = ShaderContentDigest.Zero;
        var state = new ShaderPreviewState();

        PreviewTextureFormat[] formatsA = [PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba8Unorm];
        PreviewTextureFormat[] formatsB = [PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba8Unorm];
        PreviewTextureFormat[] formatsDifferent = [PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.R32Float];
        PreviewTextureFormat[] formatsShorter = [PreviewTextureFormat.Rgba16Float];

        Assert.NotSame(formatsA, formatsB);

        object keyA = CreateKey(keyType!, fromFormats!, state, emptyDigest, formatsA);
        object keyB = CreateKey(keyType!, fromFormats!, state, emptyDigest, formatsB);
        object keyDifferent = CreateKey(keyType!, fromFormats!, state, emptyDigest, formatsDifferent);
        object keyShorter = CreateKey(keyType!, fromFormats!, state, emptyDigest, formatsShorter);
        object keyNull = CreateKey(keyType!, fromFormats!, state, emptyDigest, null);
        object keyEmpty = CreateKey(keyType!, fromFormats!, state, emptyDigest, Array.Empty<PreviewTextureFormat>());

        Assert.True(keyA.Equals(keyB));
        Assert.Equal(keyA.GetHashCode(), keyB.GetHashCode());

        var dict = new Dictionary<object, int> { [keyA] = 123 };
        Assert.True(dict.TryGetValue(keyB, out int hit));
        Assert.Equal(123, hit);

        Assert.False(keyA.Equals(keyDifferent));
        Assert.False(keyA.Equals(keyShorter));
        Assert.False(keyNull.Equals(keyEmpty));

        var stateBlendsA = new ShaderPreviewState
        {
            ColorTargetBlends =
            [
                new PreviewRenderTargetBlendDesc(true, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha),
                new PreviewRenderTargetBlendDesc(false, ColorMask: 7)
            ]
        };
        var stateBlendsB = new ShaderPreviewState
        {
            ColorTargetBlends =
            [
                new PreviewRenderTargetBlendDesc(true, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha),
                new PreviewRenderTargetBlendDesc(false, ColorMask: 7)
            ]
        };
        var stateBlendsDifferent = new ShaderPreviewState
        {
            ColorTargetBlends =
            [
                new PreviewRenderTargetBlendDesc(true, ShaderPreviewBlend.One, ShaderPreviewBlend.One),
                new PreviewRenderTargetBlendDesc(false, ColorMask: 7)
            ]
        };
        Assert.NotSame(stateBlendsA.ColorTargetBlends, stateBlendsB.ColorTargetBlends);

        object keyBlendsA = CreateKey(keyType!, fromFormats!, stateBlendsA, emptyDigest, formatsA);
        object keyBlendsB = CreateKey(keyType!, fromFormats!, stateBlendsB, emptyDigest, formatsB);
        object keyBlendsDifferent = CreateKey(keyType!, fromFormats!, stateBlendsDifferent, emptyDigest, formatsB);

        Assert.True(keyBlendsA.Equals(keyBlendsB));
        Assert.Equal(keyBlendsA.GetHashCode(), keyBlendsB.GetHashCode());
        Assert.False(keyBlendsA.Equals(keyBlendsDifferent));

        static object CreateKey(
            Type keyType,
            MethodInfo fromFormats,
            ShaderPreviewState state,
            ShaderContentDigest digest,
            PreviewTextureFormat[]? formats)
        {
            object formatsKey = fromFormats.Invoke(null, [formats])!;
            return Activator.CreateInstance(
                keyType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                args:
                [
                    state,
                    digest,
                    digest,
                    digest,
                    digest,
                    digest,
                    "main",
                    "main",
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    digest,
                    0,
                    false,
                    1,
                    digest,
                    false,
                    true,
                    formatsKey,
                    formats?.Length ?? 0,
                    null,
                    PreviewVertexLayoutKind.Monolithic240
                ],
                culture: null)!;
        }
    }

    [Fact]
    public void StaticFrameDrawListCache_ProducesBitExactPixelParity_OnD3D11()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        using var device = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
        AssertStaticFrameDrawListPixelParity(device);
    }

    [Fact]
    public void StaticFrameDrawListCache_ProducesBitExactPixelParity_OnVulkan()
    {
        using var device = CreateLiveVulkanDevice();
        AssertStaticFrameDrawListPixelParity(device);
    }

    [Fact]
    public void StaticFrameDrawListCache_ProducesBitExactPixelParity_OnOpenGl()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);
        using var device = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.OpenGL);
        AssertStaticFrameDrawListPixelParity(device);
    }

    [Fact]
    public void PackedPickingResolve_SelectsNearestFrontSurfaceAndReconstructsDepth_OnD3D11()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        using var device = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
        AssertPackedPickingAccuracy(device);
    }

    [Fact]
    public void PackedPickingResolve_SelectsNearestFrontSurfaceAndReconstructsDepth_OnVulkan()
    {
        using var device = CreateLiveVulkanDevice();
        AssertPackedPickingAccuracy(device);
    }

    [Fact]
    public void PackedPickingResolve_SelectsNearestFrontSurfaceAndReconstructsDepth_OnOpenGl()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);
        using var device = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.OpenGL);
        AssertPackedPickingAccuracy(device);
    }

    [Fact]
    public void FrameProfiler_PollsMultiFrameRingNonBlockinglyAndDisposesCleanly_OnD3D11()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        using var device = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11);
        AssertFrameProfilerMultiFrameStability(device);
    }

    [Fact]
    public void FrameProfiler_PollsMultiFrameRingNonBlockinglyAndDisposesCleanly_OnVulkan()
    {
        using var device = CreateLiveVulkanDevice();
        AssertFrameProfilerMultiFrameStability(device);
    }

    [Fact]
    public void FrameProfiler_PollsMultiFrameRingNonBlockinglyAndDisposesCleanly_OnOpenGl()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);
        using var device = GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.OpenGL);
        AssertFrameProfilerMultiFrameStability(device);
    }

    [Fact]
    public void OpenGlPreviewDevice_FboCachePreservesSrgbEncodingAfterClearComputeOutput_AndTrimReadbackReclaimsPbo()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.OpenGL);
        using var device = Assert.IsType<OpenGlPreviewDevice>(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.OpenGL));
        using var scope = device.EnterContextScope();

        const int size = 16;
        var (vb, ib) = CreateFullscreenQuadBuffers(device);
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(MinimalDxbc.BuildFullscreenQuadVs(), [], []),
            Fragment: new ShaderPreviewStage(MinimalDxbc.BuildConstantColorPs(0.5f, 0.25f, 0.1f, 1.0f), [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            VertexAttributes: FullscreenQuadAttributes,
            VertexStride: QuadVertexStride));

        var linearTarget = device.CreateTexture(new PreviewTextureDesc(
            size,
            size,
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
            Srgb: false));
        var srgbTarget = device.CreateTexture(new PreviewTextureDesc(
            size,
            size,
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
            Srgb: true));

        // Prime shadow state to linear, clear sRGB compute output, then render into sRGB target.
        device.ClearColor(linearTarget, NVector4.Zero);
        device.ClearComputeOutput(srgbTarget);
        device.SetRenderPass(new PreviewRenderPassDesc(srgbTarget, default, pipeline, 0, 0, size, size));
        device.SetGeometry(vb, ib, QuadVertexStride, PreviewPrimitiveTopology.TriangleList);
        device.DrawIndexed(6);

        byte[] srgbPixels = device.ReadPixels(srgbTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
        int center = ((size / 2) * size + (size / 2)) * 4;
        Assert.InRange(srgbPixels[center + 0], 184, 192);
        Assert.InRange(srgbPixels[center + 1], 133, 141);
        Assert.InRange(srgbPixels[center + 2], 85, 93);
        Assert.Equal(255, srgbPixels[center + 3]);

        // Switch back to linear after clearing sRGB target.
        device.ClearColor(srgbTarget, NVector4.Zero);
        device.ClearComputeOutput(linearTarget);
        device.SetRenderPass(new PreviewRenderPassDesc(linearTarget, default, pipeline, 0, 0, size, size));
        device.SetGeometry(vb, ib, QuadVertexStride, PreviewPrimitiveTopology.TriangleList);
        device.DrawIndexed(6);

        byte[] linearPixels = device.ReadPixels(linearTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(linearPixels[center + 0], 124, 132);
        Assert.InRange(linearPixels[center + 1], 60, 68);
        Assert.InRange(linearPixels[center + 2], 22, 30);
        Assert.Equal(255, linearPixels[center + 3]);

        // Re-hitting the cached sRGB FBO after a linear clear must keep GL_FRAMEBUFFER_SRGB enabled.
        device.ClearColor(linearTarget, NVector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(srgbTarget, default, pipeline, 0, 0, size, size));
        device.SetGeometry(vb, ib, QuadVertexStride, PreviewPrimitiveTopology.TriangleList);
        device.DrawIndexed(6);

        byte[] srgbPixelsAgain = device.ReadPixels(srgbTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(srgbPixelsAgain[center + 0], 184, 192);
        Assert.InRange(srgbPixelsAgain[center + 1], 133, 141);
        Assert.InRange(srgbPixelsAgain[center + 2], 85, 93);
        Assert.Equal(255, srgbPixelsAgain[center + 3]);

        // Queue and complete a presentation PBO readback, then confirm TrimReadback reclaims it once.
        Assert.True(device.TryQueuePresentationReadback(linearTarget, size, size));
        byte[]? readback = device.TryCompletePresentationReadback(timeoutNanoseconds: 5_000_000_000UL);
        Assert.NotNull(readback);
        Assert.Equal(size * size * 4, readback.Length);

        long reclaimed = device.TrimReadback();
        Assert.True(reclaimed >= size * size * 4, $"Expected TrimReadback to reclaim at least {size * size * 4} bytes, got {reclaimed}.");
        Assert.Equal(0L, device.TrimReadback());
    }

    private void AssertStaticFrameDrawListPixelParity(IShaderPreviewDevice device)
    {
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

        renderer.AddMesh(1, CreateUnitQuadInterleavedRH(halfExtent: 0.9f), [0, 1, 2, 0, 2, 3]);
        renderer.AddMesh(2, CreateUnitTriangleInterleavedRH(radius: 0.7f), [0, 1, 2]);
        renderer.AddMesh(3, CreateUnitQuadInterleavedRH(halfExtent: 0.5f), [0, 1, 2, 0, 2, 3]);

        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.75f, 0.2f, 0.15f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.2f,
            Smoothness: 0.55f,
            IsDoubleSided: true));
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.15f, 0.8f, 0.25f, 1f),
            EmissionColorLinear: new NVector4(0.2f, 0.4f, 0.1f, 1f),
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            IsDoubleSided: true,
            IsUnlit: true));
        renderer.SetFallbackMaterial(3, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.2f, 0.45f, 0.95f, 0.6f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            AlphaMode: 2,
            IsDoubleSided: true));

        Scene3DShaderDraw[] draws =
        [
            new(ItemIndex: 1, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.CreateTranslation(-0.9f, 0f, 0f), ViewDepth: 5f, IsFallbackPbr: true),
            new(ItemIndex: 2, MaterialKey: 2, MeshKey: 2, WorldUnity: NMatrix.CreateTranslation(0.9f, 0.1f, 0.4f), ViewDepth: 4.6f, IsFallbackPbr: true),
            new(ItemIndex: 3, MaterialKey: 3, MeshKey: 3, WorldUnity: NMatrix.CreateTranslation(0f, -0.1f, 1.0f), ViewDepth: 4.0f, IsFallbackPbr: true)
        ];

        var eyeRH = new NVector3(0f, 0.2f, 5f);
        var viewRH = NMatrix.CreateLookAt(eyeRH, NVector3.Zero, NVector3.UnitY);
        var projGl = new FreeFlyCameraState { FovDegrees = 55f, NearPlane = 0.1f, FarPlane = 100f }.ComputeProjectionMatrix(1f);
        var (viewUnity, projUnity, eyeUnity) = ShaderPreviewRenderer.ConvertSceneCamera(viewRH, projGl, eyeRH);

        var options = new Scene3DShaderRenderOptions(
            EnableShadows: false,
            EnableSkybox: false,
            EnableFog: false,
            UseSharedPresent: false,
            RequireCpuReadback: true,
            UnifiedMode: true,
            ReuseReadbackBuffer: false,
            EnableGpuOcclusionCulling: false);

        const int width = 64;
        const int height = 64;
        var frame1 = renderer.Render(draws, viewUnity, projUnity, eyeUnity, width, height, 0.25f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 100f);
        var pixels1 = (byte[])frame1.RgbaPixels.Clone();
        var depth1 = (float[])frame1.Depth.Clone();

        var frame2 = renderer.Render(draws, viewUnity, projUnity, eyeUnity, width, height, 0.25f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 100f);
        var frame3 = renderer.Render(draws, viewUnity, projUnity, eyeUnity, width, height, 0.25f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 100f);

        int distinctColors = CountDistinctRgbColors(pixels1);
        Assert.True(distinctColors >= 3, $"Expected at least 3 distinct RGB colors on {device.BackendName}, got {distinctColors}.");

        int diffPixels2 = CountDiffPixels(pixels1, frame2.RgbaPixels);
        int diffPixels3 = CountDiffPixels(pixels1, frame3.RgbaPixels);
        _output.WriteLine($"{device.BackendName} draw-list cache diffPixels: frame2={diffPixels2}, frame3={diffPixels3}, distinctColors={distinctColors}");

        Assert.Equal(0, diffPixels2);
        Assert.Equal(0, diffPixels3);
        Assert.Equal(depth1, frame2.Depth);
        Assert.Equal(frame1.RenderedItemIndices.Order(), frame2.RenderedItemIndices.Order());
    }

    private void AssertPackedPickingAccuracy(IShaderPreviewDevice device)
    {
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        renderer.AddMesh(1, CreateUnitQuadInterleavedRH(halfExtent: 1.0f), [0, 1, 2, 0, 2, 3]);

        var eyeRH = new NVector3(0f, 0f, 5f);
        var viewRH = NMatrix.CreateLookAt(eyeRH, NVector3.Zero, NVector3.UnitY);
        var projGl = new FreeFlyCameraState { FovDegrees = 60f, NearPlane = 0.1f, FarPlane = 100f }.ComputeProjectionMatrix(1f);

        // Place far candidate first so Reversed-Z depth testing decides the winner instead of submission order.
        Scene3DGpuPickCandidate[] overlapping =
        [
            new(ItemIndex: 101, MeshKey: 1, MaterialKey: 0, IsFallbackPbr: true, WorldUnity: NMatrix.CreateTranslation(0f, 0f, -2f), FallbackDoubleSided: true),
            new(ItemIndex: 202, MeshKey: 1, MaterialKey: 0, IsFallbackPbr: true, WorldUnity: NMatrix.CreateTranslation(0f, 0f, 2f), FallbackDoubleSided: true)
        ];

        const float viewport = 128f;
        var nearHit = renderer.PickItemAtPixel(overlapping, 64f, 64f, viewport, viewport, viewRH, projGl, eyeRH, 0.1f, 100f);
        Assert.NotNull(nearHit);
        Assert.Equal(202, nearHit.Value.ItemIndex);
        Assert.InRange(nearHit.Value.ReversedZDepth, 0.0001f, 0.9999f);
        // Ray origin starts on the camera near plane (z = 5.0 - 0.1 = 4.9), so z = 2.0 sits at distance 2.9.
        Assert.InRange(nearHit.Value.Distance, 2.85f, 2.95f);
        Assert.InRange(nearHit.Value.WorldHitRH.Z, 1.95f, 2.05f);

        Scene3DGpuPickCandidate[] offsetNear =
        [
            new(ItemIndex: 101, MeshKey: 1, MaterialKey: 0, IsFallbackPbr: true, WorldUnity: NMatrix.CreateTranslation(0f, 0f, -2f), FallbackDoubleSided: true),
            new(ItemIndex: 202, MeshKey: 1, MaterialKey: 0, IsFallbackPbr: true, WorldUnity: NMatrix.CreateTranslation(-4f, 0f, 2f), FallbackDoubleSided: true)
        ];
        var farHit = renderer.PickItemAtPixel(offsetNear, 64f, 64f, viewport, viewport, viewRH, projGl, eyeRH, 0.1f, 100f);
        Assert.NotNull(farHit);
        Assert.Equal(101, farHit.Value.ItemIndex);
        // Far quad at z = -2.0 sits at distance 6.9 from the near plane (z = 4.9).
        Assert.InRange(farHit.Value.Distance, 6.85f, 6.95f);
        Assert.InRange(farHit.Value.WorldHitRH.Z, -2.05f, -1.95f);

        var miss = renderer.PickItemAtPixel(overlapping, 2f, 2f, viewport, viewport, viewRH, projGl, eyeRH, 0.1f, 100f);
        Assert.Null(miss);

        _output.WriteLine($"{device.BackendName} packed pick: nearHit={nearHit.Value.ItemIndex} (d={nearHit.Value.Distance:F3}, revZ={nearHit.Value.ReversedZDepth:F4}), farHit={farHit.Value.ItemIndex} (d={farHit.Value.Distance:F3})");
    }

    private void AssertFrameProfilerMultiFrameStability(IShaderPreviewDevice device)
    {
        using var scope = device.EnterContextScope();
        var target = device.CreateTexture(new PreviewTextureDesc(
            Width: 16,
            Height: 16,
            Format: PreviewTextureFormat.Rgba8Unorm,
            Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

        using var profiler = GpuFrameProfiler.Create(device);
        for (int frame = 0; frame < 10; frame++)
        {
            profiler.Begin();
            profiler.BeginDraw();
            device.ClearColor(target, new NVector4(frame * 0.08f, 0.25f, 0.5f, 1f));
            profiler.BeginPostProcessing();
            profiler.BeginOutput();
            profiler.BeginTransfer(16 * 16 * 4);
            profiler.EndTransfer();
            var metrics = profiler.Complete();

            Assert.True(double.IsFinite(metrics.DrawMilliseconds) && metrics.DrawMilliseconds >= 0d);
            Assert.True(double.IsFinite(metrics.PostProcessingMilliseconds) && metrics.PostProcessingMilliseconds >= 0d);
            Assert.True(double.IsFinite(metrics.OutputMilliseconds) && metrics.OutputMilliseconds >= 0d);
            Assert.True(double.IsFinite(metrics.TransferMilliseconds) && metrics.TransferMilliseconds >= 0d);
        }

        // Exercise Abort mid-frame and idempotent disposal.
        profiler.Begin();
        profiler.BeginDraw();
        profiler.Abort();
        profiler.Dispose();
        profiler.Dispose();
        _output.WriteLine($"{device.BackendName} frame profiler ring polling and disposal succeeded.");
    }

    private static VulkanPreviewDevice CreateLiveVulkanDevice()
    {
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Vulkan);
        return Assert.IsType<VulkanPreviewDevice>(GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Vulkan));
    }

    private static int CountDistinctRgbColors(byte[] rgba)
    {
        var seen = new HashSet<int>();
        for (int i = 0; i + 3 < rgba.Length; i += 4)
        {
            seen.Add((rgba[i] << 16) | (rgba[i + 1] << 8) | rgba[i + 2]);
        }
        return seen.Count;
    }

    private static int CountDiffPixels(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        int diffs = 0;
        for (int i = 0; i + 3 < a.Length; i += 4)
        {
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2] || a[i + 3] != b[i + 3])
            {
                diffs++;
            }
        }
        return diffs;
    }

    private sealed class BoundsSoAData(int count)
    {
        public readonly int Count = count;
        public readonly float[] MinX = new float[count];
        public readonly float[] MinY = new float[count];
        public readonly float[] MinZ = new float[count];
        public readonly float[] MaxX = new float[count];
        public readonly float[] MaxY = new float[count];
        public readonly float[] MaxZ = new float[count];
        public readonly uint[] Flags = new uint[count];
        public readonly int[] OriginalIndices = new int[count];
    }

    private static BoundsSoAData CreateDeterministicBoundsData(int count, int seed, bool includeNonStandard)
    {
        var rng = new Random(seed);
        var data = new BoundsSoAData(count);
        for (int i = 0; i < count; i++)
        {
            float cx = (float)(rng.NextDouble() * 160.0 - 80.0);
            float cy = (float)(rng.NextDouble() * 40.0 - 20.0);
            float cz = (float)(rng.NextDouble() * 160.0 - 40.0);
            float ex = (float)(0.5 + rng.NextDouble() * 4.0);
            float ey = (float)(0.5 + rng.NextDouble() * 4.0);
            float ez = (float)(0.5 + rng.NextDouble() * 4.0);
            data.MinX[i] = cx - ex;
            data.MinY[i] = cy - ey;
            data.MinZ[i] = cz - ez;
            data.MaxX[i] = cx + ex;
            data.MaxY[i] = cy + ey;
            data.MaxZ[i] = cz + ez;
            data.OriginalIndices[i] = i;

            uint flags = Scene3DCullingAccelerator.FlagIsActive | Scene3DCullingAccelerator.FlagHasMesh;
            if (i % 5 != 0)
            {
                flags |= Scene3DCullingAccelerator.FlagCastShadows;
            }
            if (i % 13 == 0)
            {
                flags |= Scene3DCullingAccelerator.FlagIsShadowsOnly;
            }
            data.Flags[i] = flags;
        }

        if (includeNonStandard && count >= 2)
        {
            int nanIdx = count - 2;
            data.MinX[nanIdx] = float.NaN;
            data.MinY[nanIdx] = 0f;
            data.MinZ[nanIdx] = 0f;
            data.MaxX[nanIdx] = 1f;
            data.MaxY[nanIdx] = 1f;
            data.MaxZ[nanIdx] = 1f;
            data.Flags[nanIdx] |= Scene3DCullingAccelerator.FlagNonStandardBounds;

            int invIdx = count - 1;
            data.MinX[invIdx] = 10f;
            data.MinY[invIdx] = 10f;
            data.MinZ[invIdx] = 10f;
            data.MaxX[invIdx] = 2f;
            data.MaxY[invIdx] = 2f;
            data.MaxZ[invIdx] = 2f;
            data.Flags[invIdx] |= Scene3DCullingAccelerator.FlagNonStandardBounds;
        }

        return data;
    }

    private static void SetBounds(BoundsSoAData data, int index, NVector3 min, NVector3 max)
    {
        data.MinX[index] = min.X;
        data.MinY[index] = min.Y;
        data.MinZ[index] = min.Z;
        data.MaxX[index] = max.X;
        data.MaxY[index] = max.Y;
        data.MaxZ[index] = max.Z;
    }

    private static void ApplyMove(Scene3DFlatLbvh tree, BoundsSoAData data, int index, NVector3 min, NVector3 max)
    {
        Assert.True(tree.RefitSlot(index, min, max));
        SetBounds(data, index, min, max);
    }

    private static int[] QueryFrustumSorted(Scene3DFlatLbvh tree, in ViewFrustum frustum, bool includeShadowsOnly)
    {
        var results = new List<int>();
        tree.QueryFrustum(in frustum, results, includeRenderers: true, includeColliders: true, includeTriggers: true, includeShadowsOnly: includeShadowsOnly);
        results.Sort();
        return results.ToArray();
    }

    private static int[] QueryOrthoBoxSorted(Scene3DFlatLbvh tree, out float maxCasterZ)
    {
        var results = new List<int>();
        tree.QueryOrthoBox(
            lightRight: NVector3.UnitX,
            lightUp: NVector3.UnitY,
            lightForward: NVector3.UnitZ,
            minX: -25f,
            maxX: 25f,
            minY: -15f,
            maxY: 15f,
            minZ: -20f,
            maxZ: 60f,
            outIndices: results,
            maxCasterZ: out maxCasterZ,
            shadowCastersOnly: true);
        results.Sort();
        return results.ToArray();
    }

    private static int[] QuerySphereSorted(Scene3DFlatLbvh tree, NVector3 center, float radius)
    {
        var results = new List<int>();
        tree.QuerySphere(center, radius, results, shadowCastersOnly: false);
        results.Sort();
        return results.ToArray();
    }

    private static void AssertQueryParity(Scene3DFlatLbvh actual, Scene3DFlatLbvh expected, in ViewFrustum frustum)
    {
        Assert.Equal(QueryFrustumSorted(expected, in frustum, includeShadowsOnly: false), QueryFrustumSorted(actual, in frustum, includeShadowsOnly: false));
        Assert.Equal(QueryFrustumSorted(expected, in frustum, includeShadowsOnly: true), QueryFrustumSorted(actual, in frustum, includeShadowsOnly: true));

        var expectedOrtho = QueryOrthoBoxSorted(expected, out float expectedMaxZ);
        var actualOrtho = QueryOrthoBoxSorted(actual, out float actualMaxZ);
        Assert.Equal(expectedOrtho, actualOrtho);
        if (float.IsFinite(expectedMaxZ))
        {
            Assert.Equal(expectedMaxZ, actualMaxZ, precision: 4);
        }
        else
        {
            Assert.Equal(expectedMaxZ, actualMaxZ);
        }

        Assert.Equal(QuerySphereSorted(expected, new NVector3(0f, 0f, 15f), 25f), QuerySphereSorted(actual, new NVector3(0f, 0f, 15f), 25f));
        Assert.Equal(QuerySphereSorted(expected, new NVector3(-30f, 5f, 40f), 30f), QuerySphereSorted(actual, new NVector3(-30f, 5f, 40f), 30f));
    }

    private static Scene3DRenderItem CreateRenderItem(
        int index,
        int meshIndex,
        float z,
        byte castShadows = Renderer.ShadowCastingModeOn,
        int alphaMode = 0,
        bool isCollider = false,
        bool isTrigger = false,
        bool isActive = true,
        int layer = 0,
        long gameObjectPathId = 0,
        long materialPathId = 0)
    {
        var min = new NVector3(-0.5f, -0.5f, z - 0.1f);
        var max = new NVector3(0.5f, 0.5f, z + 0.1f);
        return CreateRenderItem(index, meshIndex, min, max, castShadows, alphaMode, isCollider, isTrigger, isActive, layer, gameObjectPathId, materialPathId);
    }

    private static Scene3DRenderItem CreateRenderItem(
        int index,
        int meshIndex,
        NVector3 worldMin,
        NVector3 worldMax,
        byte castShadows = Renderer.ShadowCastingModeOn,
        int alphaMode = 0,
        bool isCollider = false,
        bool isTrigger = false,
        bool isActive = true,
        int layer = 0,
        long gameObjectPathId = 0,
        long materialPathId = 0)
    {
        var center = (worldMin + worldMax) * 0.5f;
        return new Scene3DRenderItem
        {
            Index = index,
            MeshIndex = meshIndex,
            Name = $"Item_{index}",
            HierarchyPath = $"Root/Item_{index}",
            Layer = layer,
            LayerName = Scene3DSceneBuilder.GetUnityLayerName(layer),
            IsActive = isActive,
            IsCollider = isCollider,
            IsTrigger = isTrigger,
            AlphaMode = alphaMode,
            CastShadows = castShadows,
            WorldMatrix = NMatrix.CreateTranslation(center),
            WorldMin = worldMin,
            WorldMax = worldMax,
            GameObjectPathId = gameObjectPathId != 0 ? gameObjectPathId : 10_000L + index,
            MaterialPathId = materialPathId != 0 ? materialPathId : 20_000L + index,
            MaterialSourceFileName = "synthetic_scene.assets",
            SourceFileName = "synthetic_scene.assets"
        };
    }

    private static Scene3DPreviewSnapshot CreateVisibilityParitySnapshot(int itemCount, int meshCount, int seed)
    {
        var rng = new Random(seed);
        var meshes = new List<Scene3DUniqueMesh>(meshCount);
        for (int m = 0; m < meshCount; m++)
        {
            meshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = m,
                Name = $"Mesh_{m}",
                LocalMin = -NVector3.One,
                LocalMax = NVector3.One
            });
        }

        var items = new List<Scene3DRenderItem>(itemCount);
        for (int i = 0; i < itemCount; i++)
        {
            bool isActive = i < 6 || rng.NextDouble() < 0.85;
            bool isCollider;
            bool isTrigger;
            byte castShadows;
            int meshIndex;
            NVector3 center;

            if (i == 0)
            {
                isCollider = true;
                isTrigger = false;
                castShadows = Renderer.ShadowCastingModeShadowsOnly;
                meshIndex = 0;
                center = new NVector3(0f, 3f, 20f);
            }
            else if (i == 1)
            {
                isCollider = false;
                isTrigger = false;
                castShadows = Renderer.ShadowCastingModeShadowsOnly;
                meshIndex = 1;
                center = new NVector3(1f, 3f, 22f);
            }
            else if (i == 2)
            {
                isCollider = false;
                isTrigger = false;
                castShadows = Renderer.ShadowCastingModeOn;
                meshIndex = 2;
                center = new NVector3(-1f, 3f, 18f);
            }
            else if (i == 3)
            {
                isCollider = true;
                isTrigger = true;
                castShadows = Renderer.ShadowCastingModeOff;
                meshIndex = 3;
                center = new NVector3(2f, 2f, 16f);
            }
            else
            {
                isCollider = i % 11 == 0;
                isTrigger = isCollider && i % 22 == 0;
                castShadows = (i % 17 == 0)
                    ? Renderer.ShadowCastingModeShadowsOnly
                    : (isCollider ? Renderer.ShadowCastingModeOff : Renderer.ShadowCastingModeOn);
                meshIndex = i % meshCount;
                center = new NVector3(
                    (float)(rng.NextDouble() * 140.0 - 70.0),
                    (float)(rng.NextDouble() * 30.0 - 15.0),
                    (float)(rng.NextDouble() * 180.0 - 80.0));
            }

            var ext = new NVector3(1f, 1f, 1f);
            items.Add(CreateRenderItem(
                index: i,
                meshIndex: meshIndex,
                worldMin: center - ext,
                worldMax: center + ext,
                castShadows: castShadows,
                alphaMode: i % 19 == 0 ? 2 : 0,
                isCollider: isCollider,
                isTrigger: isTrigger,
                isActive: isActive,
                layer: i % 32));
        }

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = "VisibilityParity",
            UniqueMeshes = meshes,
            Items = items,
            BoundsMin = new NVector3(-80f, -20f, -90f),
            BoundsMax = new NVector3(80f, 20f, 110f)
        };
    }

    private static (int[] Visible, int Frustum, int Filter) EvaluateNullFilterReference(
        Scene3DPreviewSnapshot snapshot,
        in ViewFrustum frustum,
        bool unifiedPresented,
        SceneUniqueGpuMesh[] gpuMeshes,
        Scene3DLiveTransformOverride[] overrides)
    {
        var visible = new List<int>();
        int frustumCulled = 0;
        int meshCount = gpuMeshes.Length;

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            bool hasGlMesh = (uint)item.MeshIndex < (uint)meshCount && gpuMeshes[item.MeshIndex] != null;
            if (!hasGlMesh && !(unifiedPresented && !item.IsCollider))
            {
                continue;
            }

            var ov = SceneItemOverrides.FindTransformOverrideForItem(item, overrides);
            if (ov != null)
            {
                SceneItemOverrides.ComputeEffectiveWorldBounds(item, snapshot, ov, out _, out var effMin, out var effMax, out _);
                if (frustum.IntersectsAabb(effMin, effMax))
                {
                    visible.Add(item.Index);
                }
                else
                {
                    frustumCulled++;
                }
                continue;
            }

            if (frustum.IntersectsAabb(item.WorldMin, item.WorldMax))
            {
                visible.Add(item.Index);
            }
            else
            {
                frustumCulled++;
            }
        }

        visible.Sort();
        return (visible.ToArray(), frustumCulled, 0);
    }

    [Fact]
    public void UnifiedIncrementalSceneUpdates_SupportDeferredHdrpTransparentDuplicateKeysAndHeightFog_MatchingFullRebuild()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);

        const int size = 96;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0)
        };
        var prepareOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, env);
        var vsBytes = D3D11SourceCompiler.Compile(
            """
            cbuffer ShaderVariablesGlobal : register(b0)
            {
                row_major float4x4 _ViewProjMatrix;
                float4 _WorldSpaceCameraPos_Internal;
            };
            cbuffer UnityPerDraw : register(b1)
            {
                row_major float4x4 unity_ObjectToWorld;
            };
            struct VSIn { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
            VSOut main(VSIn i)
            {
                float4 wp = mul(float4(i.pos.xyz, 1.0), unity_ObjectToWorld);
                wp.xyz -= _WorldSpaceCameraPos_Internal.xyz;
                VSOut o;
                o.pos = mul(wp, _ViewProjMatrix);
                o.uv = i.uv;
                return o;
            }
            """,
            "vs_5_0");
        var vsStage = new ShaderPreviewStage(
            vsBytes,
            [
                new ShaderPreviewBuffer("ShaderVariablesGlobal", 0, 80,
                [
                    new("_ViewProjMatrix", 0, 4, 4, true, 1, 0),
                    new("_WorldSpaceCameraPos_Internal", 0, 1, 4, false, 1, 64)
                ]),
                new ShaderPreviewBuffer("UnityPerDraw", 1, 64,
                [
                    new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0)
                ])
            ],
            []);
        var gbufPs = D3D11SourceCompiler.Compile(
            """
            struct PSOut
            {
                float4 g0 : SV_Target0;
                float4 g1 : SV_Target1;
                float4 g2 : SV_Target2;
                float4 g3 : SV_Target3;
            };
            PSOut main(float4 pos : SV_Position, float2 uv : TEXCOORD0)
            {
                PSOut o;
                o.g0 = float4(0.85, 0.25, 0.20, 1.0);
                o.g1 = float4(0.5, 0.5, 1.0, 0.5);
                o.g2 = float4(0.0, 0.0, 0.0, 0.0);
                o.g3 = float4(0.1, 0.05, 0.05, 0.0);
                return o;
            }
            """,
            "ps_5_0");
        var redTransPs = D3D11SourceCompiler.Compile(
            "float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target { return float4(0.95, 0.1, 0.1, 0.65); }",
            "ps_5_0");
        var blueTransPs = D3D11SourceCompiler.Compile(
            "float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target { return float4(0.1, 0.2, 0.95, 0.65); }",
            "ps_5_0");
        var fogPs = D3D11SourceCompiler.Compile(
            "float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target { return float4(0.2, 0.8, 0.3, 0.15); }",
            "ps_5_0");

        ShaderPreviewScene BuildHdrpScene(string name, string lightMode, string? queue, byte[] psBytes, bool blend)
        {
            var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" };
            if (queue != null) tags["Queue"] = queue;
            var pass = new IncrementalSyntheticPass(lightMode, lightMode, vsStage, new ShaderPreviewStage(psBytes, [], []))
            {
                State = new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.LEqual,
                    ZWrite = !blend,
                    Blend = blend,
                    Source = blend ? ShaderPreviewBlend.SrcAlpha : ShaderPreviewBlend.One,
                    Destination = blend ? ShaderPreviewBlend.OneMinusSrcAlpha : ShaderPreviewBlend.Zero
                }
            };
            return ShaderPreviewService.PrepareFromReader(
                new IncrementalSyntheticReader(name, [new ShaderPreviewSubShader(tags, "", [pass])]),
                sceneOptions: prepareOptions);
        }

        var hdrpDeferredMat = BuildHdrpScene("Synthetic/IncHdrpDeferred", "GBuffer", null, gbufPs, blend: false);
        var transRedMat = BuildHdrpScene("Synthetic/IncTransRed", "ForwardOnly", "Transparent", redTransPs, blend: true);
        var transBlueMat = BuildHdrpScene("Synthetic/IncTransBlue", "ForwardOnly", "Transparent", blueTransPs, blend: true);
        var fogMat = BuildHdrpScene("Synthetic/IncHeightFog", "ForwardOnly", "Transparent", fogPs, blend: true);

        void PopulateRenderer(ShaderPreviewRenderer.SceneRenderer r)
        {
            r.AddMaterial(1, hdrpDeferredMat);
            r.AddMaterial(2, transRedMat);
            r.AddMaterial(3, transBlueMat);
            r.AddMaterial(4, fogMat);
            r.SetFallbackMaterial(5, new FallbackPbrMaterialData(
                BaseColorLinear: new NVector4(0.2f, 0.75f, 0.25f, 1f),
                EmissionColorLinear: NVector4.Zero,
                UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
                IsDoubleSided: true));
            ShaderPreviewRenderer.Vertex[] quad =
            [
                new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NVector4.UnitX),
                new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NVector4.UnitX),
                new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NVector4.UnitX),
                new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NVector4.UnitX)
            ];
            r.AddMesh(1, quad, [0u, 1u, 2u, 0u, 2u, 3u]);
        }

        var camFog = new Scene3DHeightFog(new("scene", 42), 3000, NMatrix.Identity, []);
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NVector3(0f, 0f, -1f), NVector3.One, 2.5f, 0f, true);
        var eye1 = new NVector3(0f, 0f, 6f);
        var view1 = NMatrix.CreateLookAt(eye1, NVector3.Zero, NVector3.UnitY);
        var proj1 = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.2f, 50f);
        var lighting1 = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eye1);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = true };

        // Mixed scene: HDRP deferred opaque + 2 duplicate (ItemIndex, MaterialKey, MeshKey) draws + 2 transparents + camera-relative height fog.
        Scene3DShaderDraw[] frame1Draws =
        [
            new(0, 1, 1, NMatrix.CreateScale(1.4f, 1.4f, 1f) * NMatrix.CreateTranslation(-1.1f, 0f, 0f), 6f),
            new(1, 5, 1, NMatrix.CreateScale(0.6f, 0.6f, 1f) * NMatrix.CreateTranslation(1.2f, 0.6f, 0f), 6f, IsFallbackPbr: true),
            new(1, 5, 1, NMatrix.CreateScale(0.6f, 0.6f, 1f) * NMatrix.CreateTranslation(1.2f, -0.6f, 0f), 6f, IsFallbackPbr: true),
            new(2, 2, 1, NMatrix.CreateScale(1.0f, 1.0f, 1f) * NMatrix.CreateTranslation(0f, 0f, 0.8f), 5.2f),
            new(3, 3, 1, NMatrix.CreateScale(1.0f, 1.0f, 1f) * NMatrix.CreateTranslation(0.2f, 0f, 1.2f), 4.8f),
            new(4, 4, 1, NMatrix.Identity, 0f, HeightFog: camFog)
        ];

        using var incRenderer = new ShaderPreviewRenderer.SceneRenderer(
            GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        PopulateRenderer(incRenderer);
        _ = incRenderer.Render(frame1Draws, view1, proj1, eye1, size, size, 0f, CancellationToken.None, opts, lighting1, 0.2f, 50f);
        Assert.Equal(UnifiedDrawListCacheMode.FullRebuild, incRenderer.LastFrameUnifiedDrawListCacheMode);

        // Frame 2: move deferred opaque, move second duplicate draw, swap transparent depths/order, and move camera (height fog).
        var eye2 = new NVector3(0.25f, 0.1f, 6.5f);
        var view2 = NMatrix.CreateLookAt(eye2, NVector3.Zero, NVector3.UnitY);
        var proj2 = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.2f, 60f);
        var lighting2 = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eye2);
        Scene3DShaderDraw[] frame2Draws =
        [
            frame1Draws[0] with { WorldUnity = NMatrix.CreateScale(1.4f, 1.4f, 1f) * NMatrix.CreateTranslation(-0.6f, 0.25f, 0f) },
            frame1Draws[1],
            frame1Draws[2] with { WorldUnity = NMatrix.CreateScale(0.6f, 0.6f, 1f) * NMatrix.CreateTranslation(0.6f, -0.8f, 0f) },
            frame1Draws[3] with { WorldUnity = NMatrix.CreateScale(1.0f, 1.0f, 1f) * NMatrix.CreateTranslation(0f, 0f, 1.5f), ViewDepth = 5.0f },
            frame1Draws[4] with { WorldUnity = NMatrix.CreateScale(1.0f, 1.0f, 1f) * NMatrix.CreateTranslation(0.2f, 0f, 0.6f), ViewDepth = 5.9f },
            frame1Draws[5]
        ];

        var incFrame2 = incRenderer.Render(frame2Draws, view2, proj2, eye2, size, size, 0.1f, CancellationToken.None, opts, lighting2, 0.2f, 60f);
        Assert.True(incRenderer.LastFrameUsedIncrementalSceneUpdate);
        Assert.Equal(UnifiedDrawListCacheMode.IncrementalUpdate, incRenderer.LastFrameUnifiedDrawListCacheMode);
        Assert.Equal(1L, incRenderer.UnifiedIncrementalUpdateHits);

        using var freshControl = new ShaderPreviewRenderer.SceneRenderer(
            GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        PopulateRenderer(freshControl);
        var freshFrame2 = freshControl.Render(frame2Draws, view2, proj2, eye2, size, size, 0.1f, CancellationToken.None, opts, lighting2, 0.2f, 60f);
        Assert.Equal(freshFrame2.RgbaPixels, incFrame2.RgbaPixels);

        // Frame 3: mirror handedness flip must reject incremental update and fall back to exact full rebuild.
        var frame3Draws = (Scene3DShaderDraw[])frame2Draws.Clone();
        frame3Draws[0] = frame3Draws[0] with { WorldUnity = NMatrix.CreateScale(-1.4f, 1.4f, 1f) * NMatrix.CreateTranslation(-0.6f, 0.25f, 0f) };
        var incFrame3 = incRenderer.Render(frame3Draws, view2, proj2, eye2, size, size, 0.2f, CancellationToken.None, opts, lighting2, 0.2f, 60f);
        Assert.False(incRenderer.LastFrameUsedIncrementalSceneUpdate);
        Assert.Equal(UnifiedDrawListCacheMode.FullRebuild, incRenderer.LastFrameUnifiedDrawListCacheMode);
        Assert.Equal(1L, incRenderer.UnifiedIncrementalRejectionsHandednessFlip);

        using var freshControl3 = new ShaderPreviewRenderer.SceneRenderer(
            GraphicsTestProfile.CreateDevice(ShaderPreviewBackendKind.Direct3D11));
        PopulateRenderer(freshControl3);
        var freshFrame3 = freshControl3.Render(frame3Draws, view2, proj2, eye2, size, size, 0.2f, CancellationToken.None, opts, lighting2, 0.2f, 60f);
        Assert.Equal(freshFrame3.RgbaPixels, incFrame3.RgbaPixels);
    }

    private sealed record IncrementalSyntheticPass(
        string PassName,
        string Mode,
        ShaderPreviewStage VertexStage,
        ShaderPreviewStage PixelStage)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [0], [0])
    {
        public ShaderPreviewState State { get; init; } = new();
        public override bool HasDirect3D11 => true;
    }

    private sealed class IncrementalSyntheticReader(
        string name,
        ShaderPreviewSubShader[] subShaders) : ShaderPreviewReader
    {
        public override string Name => name;
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders => subShaders;
        public override IReadOnlyDictionary<string, NVector4> Values { get; } = new Dictionary<string, NVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind) =>
            [Array.Empty<string>()];

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NVector4> passValues)
        {
            var p = (IncrementalSyntheticPass)pass;
            return new LegacyShaderPreviewPass(Name, p.PassName, p.Mode, [], p.State, p.VertexStage, p.PixelStage);
        }
    }

    private static Scene3DOccluderMesh CreateUnitBoxOccluder(NVector3 min, NVector3 max)
    {
        float[] positions =
        [
            min.X, min.Y, min.Z,
            max.X, min.Y, min.Z,
            max.X, max.Y, min.Z,
            min.X, max.Y, min.Z,
            min.X, min.Y, max.Z,
            max.X, min.Y, max.Z,
            max.X, max.Y, max.Z,
            min.X, max.Y, max.Z
        ];
        int[] indices =
        [
            0, 2, 1, 0, 3, 2,
            4, 5, 6, 4, 6, 7,
            0, 1, 5, 0, 5, 4,
            2, 3, 7, 2, 7, 6,
            0, 4, 7, 0, 7, 3,
            1, 2, 6, 1, 6, 5
        ];
        return new Scene3DOccluderMesh(positions, indices);
    }

    private static float[] CreateUnitQuadInterleavedRH(float halfExtent) =>
    [
        -halfExtent, -halfExtent, 0f, 0f, 0f, 1f, 0f, 0f,
         halfExtent, -halfExtent, 0f, 0f, 0f, 1f, 1f, 0f,
         halfExtent,  halfExtent, 0f, 0f, 0f, 1f, 1f, 1f,
        -halfExtent,  halfExtent, 0f, 0f, 0f, 1f, 0f, 1f
    ];

    private static float[] CreateUnitTriangleInterleavedRH(float radius) =>
    [
        -radius, -radius, 0f, 0f, 0f, 1f, 0f, 0f,
         radius, -radius, 0f, 0f, 0f, 1f, 1f, 0f,
         0f,      radius, 0f, 0f, 0f, 1f, 0.5f, 1f
    ];

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct QuadVertex(NVector4 Position, NVector2 Uv);

    private const int QuadVertexStride = 24;

    private static readonly PreviewVertexAttribute[] FullscreenQuadAttributes =
    [
        new("POSITION", SemanticIndex: 0, ByteOffset: 0, ComponentCount: 4),
        new("TEXCOORD", SemanticIndex: 0, ByteOffset: 16, ComponentCount: 2)
    ];

    private static (GpuBufferHandle Vb, GpuBufferHandle Ib) CreateFullscreenQuadBuffers(OpenGlPreviewDevice device)
    {
        QuadVertex[] verts =
        [
            new(new NVector4(-1f, -1f, 0f, 1f), new NVector2(0f, 1f)),
            new(new NVector4( 1f, -1f, 0f, 1f), new NVector2(1f, 1f)),
            new(new NVector4( 1f,  1f, 0f, 1f), new NVector2(1f, 0f)),
            new(new NVector4(-1f,  1f, 0f, 1f), new NVector2(0f, 0f))
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        var vb = device.CreateBuffer<QuadVertex>(verts, PreviewBufferKind.Vertex, mutable: false);
        var ib = device.CreateBuffer<uint>(indices, PreviewBufferKind.Index, mutable: false);
        return (vb, ib);
    }

    internal sealed class ConfigurableSceneRenderingHost : ISceneRenderingHost
    {
        public bool IsClosingOrClosed { get; set; }
        public bool IsWindowMinimized { get; set; }
        public bool IsRenderingPaused { get; set; }
        public bool IsViewportAvailable { get; set; } = true;
        public bool IsSceneModeActive { get; set; } = true;
        public bool IsShaderViewEnabled { get; set; } = true;
        public bool IsShaderViewAvailable { get; set; } = true;
        public bool IsMeshDebugModeActive { get; set; }
        public bool ShowInactiveObjects { get; set; }
        public bool Uses2DRenderer { get; set; }
        public bool EnableShadows { get; set; } = true;
        public bool EnableSkybox { get; set; } = true;
        public bool EnableSceneFog { get; set; } = true;
        public bool IsWalkModeActive { get; set; }
        public bool IsAssetStreamingActive { get; set; }
        public bool IsMeshStreamingActive { get; set; }
        public bool NativeScenePresentationActive { get; set; }
        public bool IsGpuPreviewHostVisible { get; set; }
        public Scene3DPreviewSnapshot? CurrentSnapshot { get; set; }
        public AssetsManager AssetsManager { get; } = new();
        public OpenGlOffscreenContext.Viewport? SharedOpenGlViewport => null;
        public bool SupportsZeroCopyD3D11Interop => false;
        public long? PreferredD3D11AdapterLuid => null;
        public long DirtyVersion { get; set; }

        public Scene3DDisplayMode GetActiveDisplayMode() => Scene3DDisplayMode.LitPbr;
        public bool IsCompositeAllowed(Scene3DDisplayMode mode) => true;
        public long GetDirtyVersion() => DirtyVersion;
        public (int Width, int Height) GetPendingTargetPixelSize() => (640, 480);
        public Scene3DShaderViewRequest? CaptureViewRequest() => null;
        public bool ShouldRetainCpuOccluderMeshes() => false;
        public bool IsRequestedVulkanSize(VulkanZeroCopyFramePacket packet) => false;
        public bool IsProjectScanComplete() => true;
        public string? ResolveDiskPath(string serializedFileName) => null;
        public void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal) => action();
        public void StartFrameLoop() { }
        public void EnsureFrameLoopRunning() { }
        public void StopFrameLoop() { }
        public void SetShaderFrame(Scene3DShaderFrame? frame, NMatrix? renderedViewProj = null) { }
        public void SetOverlayHostVisible(bool visible) { }
        public void SyncOverlayHostVisibility(bool allowOverlay, bool invalidate = true) { }
        public void ClearVulkanZeroCopyCallbacks() { }
        public void SetGpuHiZActive(bool active) { }
        public void NotifyShaderOptionsChanged() { }
        public void RequestDeferredGlFallbackSyncIfNeeded() { }
        public void SuspendForHiddenTab() { }
        public void ResumeAfterHiddenTab() { }
        public void SetSceneShaderOccluders(Scene3DPreviewSnapshot snapshot, (int MeshIndex, Scene3DOccluderMesh Occluder)[] occluders) { }
        internal string? LastStatusText { get; private set; }
        internal int DeferredRetryRequests { get; private set; }
        public void SetShaderViewStatusText(string text) => LastStatusText = text;
        public void ScheduleDeferredPresentRetry(int generation, int delayMs) => DeferredRetryRequests++;
        public bool CanPreInitializeGpuSurface(ShaderPreviewBackendKind backend) => false;
        public bool IsGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend) => false;
        public long? GetGpuSurfaceAdapterLuid(ShaderPreviewBackendKind backend) => null;
        public Task<bool> TryPrepareGpuSurfaceAsync(ShaderPreviewBackendKind backend) => Task.FromResult(false);
        public void InvalidatePendingSurfacePresents() { }
        public Task ResetGpuSurfaceImportsAsync() => Task.CompletedTask;
        public Task ResetGpuSurfaceAsync() => Task.CompletedTask;
        public Task PresentD3D11FrameAsync(Scene3DShaderFrame frame, long? rendererAdapterLuid, int generation, long presentSeq) => Task.CompletedTask;
        public Task PresentVulkanFrameAsync(VulkanZeroCopyFramePacket packet, Scene3DShaderViewWorker worker, int generation, long presentSeq) => Task.CompletedTask;
        public void StreamTexturesForFallbackEdits(Scene3DPreviewSnapshot snapshot, Func<bool> shouldCancel, Func<int, bool> textureIndexFilter, Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>> onTextureBatch, Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>> onHighPrecisionTextureBatch, CancellationToken cancellationToken) { }
    }

    private static class MinimalDxbc
    {
        private sealed record SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

        private static uint FloatBits(float value) => BitConverter.SingleToUInt32Bits(value);

        public static byte[] BuildFullscreenQuadVs()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclInput, 0, OpReg(DxbcOperandType.Input, 0, 0xF));
            EmitInst(body, DxbcOpcode.DclInput, 0, OpReg(DxbcOperandType.Input, 1, 0x3));
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 1, 0x3));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 0));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 1, 0x3), OpSrc(DxbcOperandType.Input, 1));
            EmitInst(body, DxbcOpcode.Ret, 0);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildConstantColorPs(float r, float g, float b, float a)
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(r), FloatBits(g), FloatBits(b), FloatBits(a)));
            EmitInst(body, DxbcOpcode.Ret, 0);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpImm4(uint x, uint y, uint z, uint w) =>
            [2u | ((uint)DxbcOperandType.Immediate32 << 12), x, y, z, w];

        private static void EmitInst(List<uint> body, uint opcode, uint controls, params object[] parts)
        {
            var words = new List<uint> { 0u };
            foreach (var p in parts)
            {
                if (p is uint u) words.Add(u);
                else if (p is uint[] arr) words.AddRange(arr);
            }
            words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
            body.AddRange(words);
        }

        private static byte[] Assemble(DxbcShaderStage stage, int major, int minor, List<SigSpec> inputs, List<SigSpec> outputs, List<uint> body)
        {
            var chunks = new List<(string FourCc, byte[] Payload)>();
            if (inputs.Count > 0) chunks.Add(("ISGN", BuildSigChunk(inputs)));
            if (outputs.Count > 0) chunks.Add(("OSGN", BuildSigChunk(outputs)));

            var shex = new byte[(2 + body.Count) * 4];
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(0), ((uint)stage << 16) | ((uint)major << 4) | (uint)minor);
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(4), (uint)(2 + body.Count));
            for (int i = 0; i < body.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
            }
            chunks.Add((major >= 5 ? "SHEX" : "SHDR", shex));

            int headerSize = 32 + chunks.Count * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Payload.Length);
            var result = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", result.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), (uint)chunks.Count);

            int cursor = headerSize;
            for (int i = 0; i < chunks.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4), (uint)cursor);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, result.AsSpan(cursor, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4), (uint)chunks[i].Payload.Length);
                chunks[i].Payload.CopyTo(result.AsSpan(cursor + 8));
                cursor += 8 + chunks[i].Payload.Length;
            }
            return result;
        }

        private static byte[] BuildSigChunk(List<SigSpec> specs)
        {
            var stringTable = new List<byte>();
            var offsets = new int[specs.Count];
            int entriesEnd = 8 + specs.Count * 24;
            for (int i = 0; i < specs.Count; i++)
            {
                offsets[i] = entriesEnd + stringTable.Count;
                stringTable.AddRange(Encoding.ASCII.GetBytes(specs[i].Name));
                stringTable.Add(0);
            }
            while ((entriesEnd + stringTable.Count) % 4 != 0) stringTable.Add(0);

            var data = new byte[entriesEnd + stringTable.Count];
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), (uint)specs.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 8u);
            for (int i = 0; i < specs.Count; i++)
            {
                int pos = 8 + i * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 0), (uint)offsets[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 4), specs[i].Index);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 8), (uint)specs[i].Sv);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 12), (uint)specs[i].CompType);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 16), specs[i].Register);
                data[pos + 20] = specs[i].Mask;
                data[pos + 21] = specs[i].Mask;
            }
            stringTable.CopyTo(data, entriesEnd);
            return data;
        }
    }
}
