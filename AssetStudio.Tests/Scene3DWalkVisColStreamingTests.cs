#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Models;
using Xunit;

namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

public sealed class Scene3DWalkVisColStreamingTests
{
    private static Scene3DMeshGeometryPayload BuildSubdividedTilePayload(float halfSize, int gridSubdivisions)
    {
        int vertsPerSide = gridSubdivisions + 1;
        int vertCount = vertsPerSide * vertsPerSide;
        int triCount = gridSubdivisions * gridSubdivisions * 2;
        var interleaved = new float[vertCount * 8];
        var indices = new int[triCount * 3];

        float step = (halfSize * 2f) / gridSubdivisions;
        int vc = 0;
        for (int z = 0; z < vertsPerSide; z++)
        {
            float pz = -halfSize + z * step;
            for (int x = 0; x < vertsPerSide; x++)
            {
                float px = -halfSize + x * step;
                interleaved[vc++] = px;
                interleaved[vc++] = 0f;
                interleaved[vc++] = pz;
                interleaved[vc++] = 0f;
                interleaved[vc++] = 1f;
                interleaved[vc++] = 0f;
                interleaved[vc++] = (float)x / gridSubdivisions;
                interleaved[vc++] = (float)z / gridSubdivisions;
            }
        }

        int ic = 0;
        for (int z = 0; z < gridSubdivisions; z++)
        {
            for (int x = 0; x < gridSubdivisions; x++)
            {
                int i00 = z * vertsPerSide + x;
                int i10 = i00 + 1;
                int i01 = i00 + vertsPerSide;
                int i11 = i01 + 1;

                indices[ic++] = i00;
                indices[ic++] = i01;
                indices[ic++] = i10;

                indices[ic++] = i10;
                indices[ic++] = i01;
                indices[ic++] = i11;
            }
        }

        return new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = interleaved,
            Indices = indices,
            OccluderMesh = Scene3DOccluderMesh.FromInterleavedPosNormUv(interleaved, indices, 8)
        };
    }

    private static Mesh BuildSyntheticUnityMesh(float halfSize, int gridSubdivisions)
    {
        int vertsPerSide = gridSubdivisions + 1;
        int vertCount = vertsPerSide * vertsPerSide;
        int triCount = gridSubdivisions * gridSubdivisions * 2;
        var vertices = new float[vertCount * 3];
        var indices = new List<uint>(triCount * 3);

        float step = (halfSize * 2f) / gridSubdivisions;
        int vc = 0;
        for (int z = 0; z < vertsPerSide; z++)
        {
            float pz = -halfSize + z * step;
            for (int x = 0; x < vertsPerSide; x++)
            {
                float px = -halfSize + x * step;
                // Unity left-handed X is negated during right-handed Scene 3D conversion; symmetric tile is invariant.
                vertices[vc++] = px;
                vertices[vc++] = 0f;
                vertices[vc++] = pz;
            }
        }

        for (int z = 0; z < gridSubdivisions; z++)
        {
            for (int x = 0; x < gridSubdivisions; x++)
            {
                uint i00 = (uint)(z * vertsPerSide + x);
                uint i10 = i00 + 1;
                uint i01 = i00 + (uint)vertsPerSide;
                uint i11 = i01 + 1;
                indices.Add(i00);
                indices.Add(i10);
                indices.Add(i01);
                indices.Add(i10);
                indices.Add(i11);
                indices.Add(i01);
            }
        }

        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        mesh.m_Name = $"Tile_{gridSubdivisions}x{gridSubdivisions}";
        mesh.m_VertexCount = vertCount;
        mesh.m_Vertices = vertices;
        mesh.m_Indices = indices;
        mesh.m_SubMeshes =
        [
            new SubMesh
            {
                firstByte = 0,
                indexCount = (uint)indices.Count,
                topology = GfxPrimitiveType.Triangles,
                baseVertex = 0,
                firstVertex = 0,
                vertexCount = (uint)vertCount
            }
        ];
        return mesh;
    }

    private static TerrainData BuildSyntheticTerrainData(int resolution = 17, float scale = 4f, float baseHeight = 0f)
    {
        var heights = new short[resolution * resolution];
        short raw = (short)Math.Clamp((int)MathF.Round(baseHeight * 1000f), 0, 32000);
        Array.Fill(heights, raw);
        var holes = new byte[(resolution - 1) * (resolution - 1)];
        Array.Fill(holes, (byte)1);
        var td = (TerrainData)RuntimeHelpers.GetUninitializedObject(typeof(TerrainData));
        td.m_Name = "StreamingTerrain";
        td.m_Heightmap = new TerrainHeightmap
        {
            m_Resolution = resolution,
            m_Width = resolution,
            m_Height = resolution,
            m_Scale = new AssetStudio.Vector3(scale, 32.766f, scale),
            m_Thickness = 2.0f,
            m_Heights = heights,
            m_Holes = holes
        };
        return td;
    }

    private static (Scene3DPreviewSnapshot Snapshot, Dictionary<int, Mesh> LazyMeshStore) BuildUniqueGridSnapshot(
        int side,
        float spacing,
        int gridSubdivisions,
        bool useLazyResolverOnly)
    {
        float half = spacing * 0.5f;
        int total = side * side;
        var uniqueMeshes = new List<Scene3DUniqueMesh>(total);
        var items = new List<Scene3DRenderItem>(total);
        var lazyStore = new Dictionary<int, Mesh>(total);

        Scene3DMeshGeometryPayload? sharedPayload = useLazyResolverOnly ? null : BuildSubdividedTilePayload(half, gridSubdivisions);
        Mesh? templateMesh = useLazyResolverOnly ? BuildSyntheticUnityMesh(half, gridSubdivisions) : null;

        float halfExtent = (side * spacing) * 0.5f;
        int idx = 0;
        for (int gz = 0; gz < side; gz++)
        {
            for (int gx = 0; gx < side; gx++)
            {
                float wx = (gx - side / 2) * spacing;
                float wz = (gz - side / 2) * spacing;
                int meshIdx = idx++;
                uniqueMeshes.Add(new Scene3DUniqueMesh
                {
                    MeshIndex = meshIdx,
                    Name = $"UniqueTile_{gx}_{gz}",
                    MeshSourceFileName = $"CAB-bundle-{gx % 6}",
                    MeshPathId = 10000L + meshIdx,
                    PreparedGeometry = sharedPayload,
                    LocalMin = new Vector3(-half, -0.05f, -half),
                    LocalMax = new Vector3(half, 0.05f, half)
                });
                if (useLazyResolverOnly)
                {
                    lazyStore[meshIdx] = templateMesh!;
                }

                items.Add(new Scene3DRenderItem
                {
                    Index = meshIdx,
                    MeshIndex = meshIdx,
                    Name = $"TileObj_{gx}_{gz}",
                    IsActive = true,
                    IsCollider = false,
                    WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(wx, 0f, wz)),
                    WorldMin = new Vector3(wx - half, -0.05f, wz - half),
                    WorldMax = new Vector3(wx + half, 0.05f, wz + half)
                });
            }
        }

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "UniqueGridVisColScene",
            UniqueMeshes = uniqueMeshes,
            Items = items,
            BoundsMin = new Vector3(-halfExtent - half, -2f, -halfExtent - half),
            BoundsMax = new Vector3(halfExtent + half, 4f, halfExtent + half),
            FocusBoundsMin = new Vector3(-halfExtent, -2f, -halfExtent),
            FocusBoundsMax = new Vector3(halfExtent, 4f, halfExtent),
            RendererItemCount = total,
            ColliderItemCount = 0
        };
        return (snapshot, lazyStore);
    }

    [Fact]
    public void VisualMeshBubble_DeltaReuse_SkipsSurvivingResolveDisposesEvictedAndBuildsEntered()
    {
        const int side = 32;
        const float spacing = 4f;
        var (snapshot, lazyStore) = BuildUniqueGridSnapshot(side, spacing, gridSubdivisions: 2, useLazyResolverOnly: true);

        var resolvedIds = new ConcurrentBag<int>();
        Mesh? ResolveMesh(Scene3DUniqueMesh unique)
        {
            resolvedIds.Add(unique.MeshIndex);
            return lazyStore.TryGetValue(unique.MeshIndex, out var mesh) ? mesh : null;
        }

        using var index = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true);

        // Initial build centered at origin (48m radius)
        using var initialPrepared = index.PrepareVisualMeshProximityBubble(
            snapshot,
            Vector3.Zero,
            bubbleRadius: 48f,
            resolveMesh: ResolveMesh);
        Assert.NotNull(initialPrepared);
        Assert.Equal(0, initialPrepared!.ReusedMeshBvhCount);
        Assert.True(initialPrepared.BuiltMeshBvhCount > 400);
        int initialResolvedCount = resolvedIds.Count;
        Assert.Equal(initialPrepared.BuiltMeshBvhCount, initialResolvedCount);

        var initialMeshSet = new HashSet<int>(resolvedIds);
        Assert.True(index.ApplyPreparedVisualMeshProximityBubble(initialPrepared));
        Assert.Equal(1, index.VisualMeshBubbleVersion);
        Assert.Equal(initialPrepared.BuiltMeshBvhCount, index.VisualMeshBubbleColliderCount);

        // Capture exact CompactMeshColliderBvh object references from active bubble before recenter
        var overlayBefore = index.ActiveVisualMeshOverlay;
        Assert.NotNull(overlayBefore);
        var bvhsBeforeByUniqueKey = new Dictionary<int, CompactMeshColliderBvh>(overlayBefore!.UniqueMeshColliderBvhCount);
        for (int k = 0; k < overlayBefore.UniqueMeshColliderBvhCount; k++)
        {
            int key = overlayBefore.GetMeshBvhUniqueKey(k);
            Assert.True(key >= 0);
            bvhsBeforeByUniqueKey[key] = overlayBefore.GetMeshBvh(k);
        }
        Assert.Equal(initialPrepared.BuiltMeshBvhCount, bvhsBeforeByUniqueKey.Count);

        // Move 16.5m along +X (past 16m threshold): ~80% of meshes survive inside new 48m window.
        resolvedIds.Clear();
        var recenterPos = new Vector3(16.5f, 0f, 0f);
        Assert.True(index.NeedsVisualMeshBubbleUpdate(snapshot, recenterPos, recenterThreshold: 16f));

        using var nextPrepared = index.PrepareVisualMeshProximityBubble(
            snapshot,
            recenterPos,
            bubbleRadius: 48f,
            resolveMesh: ResolveMesh);
        Assert.NotNull(nextPrepared);

        int deltaResolvedCount = resolvedIds.Count;
        Assert.Equal(nextPrepared!.BuiltMeshBvhCount, deltaResolvedCount);
        Assert.True(nextPrepared.ReusedMeshBvhCount > 0);
        // Every single newly resolved mesh MUST NOT have been in the initial bubble!
        foreach (int id in resolvedIds)
        {
            Assert.DoesNotContain(id, initialMeshSet);
        }

        // Surviving fraction must be substantial (>= 70% of previous bubble reused with zero resolveMesh calls)
        double reuseRatio = (double)nextPrepared.ReusedMeshBvhCount / (nextPrepared.ReusedMeshBvhCount + nextPrepared.BuiltMeshBvhCount);
        Assert.True(reuseRatio >= 0.70, $"Expected >= 70% BVH reuse across 16.5m recenter, got {reuseRatio:P1}.");

        // Apply atomically; evicted meshes drop to 0 refcount and newly entered meshes collide immediately
        Assert.True(index.ApplyPreparedVisualMeshProximityBubble(nextPrepared));
        Assert.Equal(2, index.VisualMeshBubbleVersion);
        Assert.Equal(nextPrepared.ReusedMeshBvhCount, index.LastVisualMeshBubbleReusedBvhCount);
        Assert.Equal(nextPrepared.BuiltMeshBvhCount, index.LastVisualMeshBubbleBuiltBvhCount);

        // Verify surviving BVHs are exact same object references & alive, while evicted BVHs are deterministically disposed!
        var overlayAfter = index.ActiveVisualMeshOverlay;
        Assert.NotNull(overlayAfter);
        var bvhsAfterByUniqueKey = new Dictionary<int, CompactMeshColliderBvh>(overlayAfter!.UniqueMeshColliderBvhCount);
        for (int k = 0; k < overlayAfter.UniqueMeshColliderBvhCount; k++)
        {
            int key = overlayAfter.GetMeshBvhUniqueKey(k);
            bvhsAfterByUniqueKey[key] = overlayAfter.GetMeshBvh(k);
        }
        int verifiedSurvivingSameRef = 0;
        int verifiedEvictedDisposed = 0;
        foreach (var kv in bvhsBeforeByUniqueKey)
        {
            if (bvhsAfterByUniqueKey.TryGetValue(kv.Key, out var afterBvh))
            {
                Assert.Same(kv.Value, afterBvh);
                Assert.False(afterBvh.IsDisposed);
                Assert.True(afterBvh.EstimatedRetainedBytes > 0);
                verifiedSurvivingSameRef++;
            }
            else
            {
                Assert.True(kv.Value.IsDisposed, $"Evicted BVH for UniqueMesh {kv.Key} must be disposed immediately on swap.");
                Assert.Equal(0L, kv.Value.EstimatedRetainedBytes);
                verifiedEvictedDisposed++;
            }
        }
        Assert.Equal(nextPrepared.ReusedMeshBvhCount, verifiedSurvivingSameRef);
        Assert.True(verifiedEvictedDisposed > 0);

        var filter = ColliderQueryFilter.VisualMeshOnlyDefault;
        // Newly entered far +X tile at x = 60m (outside initial 48m bubble, inside new [16.5 - 48, 16.5 + 48])
        Assert.True(index.Raycast(new Vector3(60f, 5f, 0f), -Vector3.UnitY, 10f, out var enteredHit, filter));
        Assert.InRange(enteredHit.Point.Y, -0.05f, 0.05f);

        // Surviving center tile at x = 0m still collides accurately
        Assert.True(index.Raycast(new Vector3(0f, 5f, 0f), -Vector3.UnitY, 10f, out var survivingHit, filter));
        Assert.InRange(survivingHit.Point.Y, -0.05f, 0.05f);

        // Evicted far -X tile at x = -44m (inside initial [-48, 48], outside new [-31.5, 64.5])
        Assert.False(index.Raycast(new Vector3(-44f, 5f, 0f), -Vector3.UnitY, 10f, out _, filter));

        // Synchronous UpdateVisualMeshProximityBubble also benefits from delta reuse
        resolvedIds.Clear();
        var secondShift = new Vector3(33.5f, 0f, 0f);
        Assert.True(index.UpdateVisualMeshProximityBubble(
            snapshot,
            secondShift,
            bubbleRadius: 48f,
            recenterThreshold: 16f,
            resolveMesh: ResolveMesh));
        Assert.True(index.LastVisualMeshBubbleReusedBvhCount > 0);
        Assert.Equal(index.LastVisualMeshBubbleBuiltBvhCount, resolvedIds.Count);
        Assert.True(resolvedIds.Count < index.VisualMeshBubbleColliderCount / 2);

        // Full Clear releases 100% of retained buffers and disposes every remaining BVH
        index.ClearVisualMeshProximityBubble();
        Assert.False(index.HasVisualMeshProximityBubble);
        Assert.Equal(0, index.VisualMeshBubbleColliderCount);
        Assert.Equal(0L, index.VisualMeshBubbleRetainedBytes);
        Assert.Equal(0L, index.EstimatedRetainedBytes);
        foreach (var bvh in bvhsAfterByUniqueKey.Values)
        {
            Assert.True(bvh.IsDisposed);
            Assert.Equal(0L, bvh.EstimatedRetainedBytes);
        }
    }

    [Fact]
    public void VisualMeshBubble_DeltaTerrainReuse_SkipsTerrainResolveOnRecenterAndReleasesCleanly()
    {
        var terrainA = BuildSyntheticTerrainData(resolution: 17, scale: 4f, baseHeight: 1.5f);
        var terrainB = BuildSyntheticTerrainData(resolution: 17, scale: 4f, baseHeight: 2.5f);

        var uniqueMeshes = new List<Scene3DUniqueMesh>
        {
            new() { MeshIndex = 0, Name = "TerrainA", MeshSourceFileName = "CAB-terrain", MeshPathId = 101L, LocalMin = new Vector3(-64f, -2f, 0f), LocalMax = new Vector3(0f, 4f, 64f) },
            new() { MeshIndex = 1, Name = "TerrainB", MeshSourceFileName = "CAB-terrain", MeshPathId = 102L, LocalMin = new Vector3(-64f, -2f, 0f), LocalMax = new Vector3(0f, 4f, 64f) }
        };
        var items = new List<Scene3DRenderItem>
        {
            new()
            {
                Index = 0, MeshIndex = 0, Name = "TerrainObjA", IsActive = true, IsCollider = false,
                TerrainDataId = "terrain-id-A",
                WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(32f, 0f, -32f)),
                WorldMin = new Vector3(-32f, -2f, -32f), WorldMax = new Vector3(32f, 4f, 32f)
            },
            new()
            {
                Index = 1, MeshIndex = 1, Name = "TerrainObjB", IsActive = true, IsCollider = false,
                TerrainDataId = "terrain-id-B",
                WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(110f, 0f, -32f)),
                WorldMin = new Vector3(46f, -2f, -32f), WorldMax = new Vector3(110f, 4f, 32f)
            }
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "TerrainVisColScene",
            UniqueMeshes = uniqueMeshes,
            Items = items,
            BoundsMin = new Vector3(-40f, -4f, -40f),
            BoundsMax = new Vector3(120f, 8f, 40f),
            FocusBoundsMin = new Vector3(-40f, -4f, -40f),
            FocusBoundsMax = new Vector3(120f, 8f, 40f),
            RendererItemCount = 2,
            ColliderItemCount = 0
        };

        var terrainResolveCalls = new List<long>();
        TerrainData? ResolveTerrain(string sf, long pid)
        {
            terrainResolveCalls.Add(pid);
            return pid == 101L ? terrainA : (pid == 102L ? terrainB : null);
        }

        using var index = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true);
        Assert.True(index.UpdateVisualMeshProximityBubble(
            snapshot,
            new Vector3(0f, 0f, 0f),
            bubbleRadius: 40f,
            recenterThreshold: 16f,
            resolveTerrainData: ResolveTerrain));
        Assert.Single(terrainResolveCalls);
        Assert.Equal(101L, terrainResolveCalls[0]);
        Assert.Equal(0, index.LastVisualMeshBubbleReusedTerrainCount);
        Assert.Equal(1, index.LastVisualMeshBubbleBuiltTerrainCount);

        // Shift +20m: TerrainA survives (must NOT call ResolveTerrain again), TerrainB enters (calls ResolveTerrain once)
        terrainResolveCalls.Clear();
        Assert.True(index.UpdateVisualMeshProximityBubble(
            snapshot,
            new Vector3(20f, 0f, 0f),
            bubbleRadius: 40f,
            recenterThreshold: 16f,
            resolveTerrainData: ResolveTerrain));
        Assert.Single(terrainResolveCalls);
        Assert.Equal(102L, terrainResolveCalls[0]);
        Assert.Equal(1, index.LastVisualMeshBubbleReusedTerrainCount);
        Assert.Equal(1, index.LastVisualMeshBubbleBuiltTerrainCount);

        var filter = ColliderQueryFilter.VisualMeshOnlyDefault;
        Assert.True(index.SampleTerrainHeight(new Vector3(0f, 5f, 0f), out float hA, out _, filter));
        Assert.InRange(hA, 1.45f, 1.55f);
        Assert.True(index.SampleTerrainHeight(new Vector3(55f, 5f, 0f), out float hB, out _, filter));
        Assert.InRange(hB, 2.45f, 2.55f);

        var terrain = index.ActiveVisualMeshOverlay!.GetTerrainAsset(0);
        using (var read = index.AcquireRead(includeOverlay: true))
        {
            Assert.NotNull(read.Overlay);
            index.ClearVisualMeshProximityBubble();
            Assert.False(terrain.IsDisposed);
            Assert.Same(terrain, read.Overlay!.GetTerrainAsset(0));
            Assert.False(index.SampleTerrainHeight(Vector3.Zero, out _, out _, filter));
        }
        Assert.True(terrain.IsDisposed);
        Assert.Equal(0L, index.VisualMeshBubbleRetainedBytes);
        Assert.Equal(0L, index.EstimatedRetainedBytes);
    }

    [Theory]
    [InlineData("swap")]
    [InlineData("clear")]
    [InlineData("dispose")]
    public void RetiringBubble_PreservesPooledDataUntilLastReaderExits(string action)
    {
        var (snapshot, _) = BuildUniqueGridSnapshot(12, 4f, gridSubdivisions: 2, useLazyResolverOnly: false);
        using var builder = new Scene3DColliderIndexBuilder(1);
        builder.AddBoxCollider(Vector3.Zero, Vector3.One, Matrix4x4.Identity,
            layer: 0, isActive: true, isTrigger: false, sourceItemIndex: 7);
        using var index = builder.Build();
        var left = new Vector3(-12f, 0f, 0f);
        var right = new Vector3(12f, 0f, 0f);
        Assert.True(index.UpdateVisualMeshProximityBubble(snapshot, left, bubbleRadius: 4f));

        var retired = index.ActiveVisualMeshOverlay!;
        var bvh = retired.GetMeshBvh(0);
        var filter = ColliderQueryFilter.VisualMeshOnlyDefault;
        using (var first = index.AcquireRead(includeOverlay: true))
        {
            Assert.Same(retired, first.Overlay);
            using (var second = index.AcquireRead(includeOverlay: true))
            {
                Assert.Same(retired, second.Overlay);
                switch (action)
                {
                    case "swap":
                        Assert.True(index.UpdateVisualMeshProximityBubble(snapshot, right, bubbleRadius: 4f));
                        Assert.NotSame(retired, index.ActiveVisualMeshOverlay);
                        Assert.True(index.Raycast(right + Vector3.UnitY, -Vector3.UnitY, 2f, out _, filter));
                        break;
                    case "clear":
                        index.ClearVisualMeshProximityBubble();
                        Assert.Null(index.ActiveVisualMeshOverlay);
                        break;
                    case "dispose":
                        index.Dispose();
                        index.Dispose();
                        Assert.True(index.IsDisposed);
                        using (var rejected = index.AcquireRead(includeOverlay: true))
                            Assert.False(rejected.IsAcquired);
                        break;
                }

                Assert.True(retired.IsDisposed);
                Assert.False(index.Raycast(left + Vector3.UnitY, -Vector3.UnitY, 2f, out _, filter));
                Assert.False(bvh.IsDisposed);
                Assert.Same(bvh, second.Overlay!.GetMeshBvh(0));
            }

            // Only the last reader may release the previous bubble and the primary arrays.
            Assert.Equal(7, index.GetSourceItemIndex(0));
            Assert.False(bvh.IsDisposed);
            Assert.Same(bvh, first.Overlay!.GetMeshBvh(0));
            Assert.True(first.Overlay.ColliderCount > 0);
        }
        Assert.True(bvh.IsDisposed);
        Assert.Equal(0, retired.ColliderCount);
        Assert.Equal(action == "dispose" ? 0 : 1, index.ColliderCount);
        index.Dispose();
        Assert.Equal(0L, index.EstimatedRetainedBytes);
    }

    [Fact]
    public async Task ConcurrentBubbleSwaps_MultipleReadersKeepCompleteGeometryAndReleaseAllBuffers()
    {
        var (snapshot, _) = BuildUniqueGridSnapshot(12, 4f, gridSubdivisions: 2, useLazyResolverOnly: false);
        using var index = Scene3DColliderIndex.BuildFromSnapshot(snapshot,
            includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true);
        Assert.True(index.UpdateVisualMeshProximityBubble(snapshot, Vector3.Zero, bubbleRadius: 12f));

        var filter = ColliderQueryFilter.VisualMeshOnlyDefault;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void ReadGeometry()
        {
            using var depth = new Scene3DDepthOcclusionTriangleBuffer();
            Span<ColliderContact> contacts = stackalloc ColliderContact[8];
            Span<int> slots = stackalloc int[4];
            for (int i = 0; i < 512; ++i)
            {
                Assert.True(index.Raycast(Vector3.UnitY, -Vector3.UnitY, 2f, out var hit, filter));
                Assert.InRange(hit.Point.Y, -0.01f, 0.01f);
                Assert.True(index.ComputeCapsuleContacts(Vector3.UnitY * 0.25f, Vector3.UnitY, 0.35f, contacts, filter) > 0);
                Assert.Equal(1, index.QueryAabb(-Vector3.One, Vector3.One, slots, filter));
                Assert.Equal(8, index.ExportDepthOcclusionTriangles(depth, filter, Vector3.Zero, 1f));
                Assert.True(index.VisualMeshBubbleRetainedBytes > 0);
                Assert.True(index.EstimatedRetainedBytes > 0);
            }
        }

        async Task Reader()
        {
            await start.Task;
            ReadGeometry();
        }
        async Task Writer()
        {
            await start.Task;
            for (int i = 0; i < 96; ++i)
            {
                var center = Vector3.UnitX * (i % 2 == 0 ? 8f : -8f);
                using var prepared = index.PrepareVisualMeshProximityBubble(snapshot, center, bubbleRadius: 12f);
                Assert.True(index.ApplyPreparedVisualMeshProximityBubble(prepared));
            }
        }

        var work = Task.WhenAll(Task.Run(Reader), Task.Run(Reader), Task.Run(Reader), Task.Run(Writer));
        start.SetResult();
        await work;
        var lastBvh = index.ActiveVisualMeshOverlay!.GetMeshBvh(0);
        index.Dispose();
        Assert.True(lastBvh.IsDisposed);
        Assert.Equal(0L, index.EstimatedRetainedBytes);
    }

    [Fact]
    public async Task AsyncPrepareAndAtomicSwap_ConcurrentQueriesZeroCorruptionAndSubHalfMsSwap()
    {
        const int side = 32;
        const float spacing = 3.5f;
        var (snapshot, _) = BuildUniqueGridSnapshot(side, spacing, gridSubdivisions: 2, useLazyResolverOnly: false);

        using var index = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true);
        Assert.True(index.UpdateVisualMeshProximityBubble(snapshot, Vector3.Zero, bubbleRadius: 48f, recenterThreshold: 16f));

        // Exercise synchronous retirement before starting the parallel reader. With a reader
        // already active the first swap can defer all buffer releases to the reader thread.
        using (var warmup = await Task.Run(() => index.PrepareVisualMeshProximityBubble(snapshot, new Vector3(4f, 0f, 0f), bubbleRadius: 48f)))
        {
            Assert.NotNull(warmup);
            Assert.True(index.ApplyPreparedVisualMeshProximityBubble(warmup));
        }

        // Continuously query collision (Raycast, CapsuleContacts, QueryAabb) while background prepares multiple recenters.
        var filter = ColliderQueryFilter.VisualMeshOnlyDefault;
        using var stopQueriesCts = new CancellationTokenSource();
        var firstQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long queryCount = 0;
        Exception? queryException = null;

        var readerTask = Task.Run(() =>
        {
            Span<ColliderContact> contacts = stackalloc ColliderContact[16];
            Span<int> aabbSlots = stackalloc int[64];
            try
            {
                while (!stopQueriesCts.IsCancellationRequested)
                {
                    bool hit = index.Raycast(new Vector3(0f, 4f, 0f), -Vector3.UnitY, 8f, out var rayHit, filter);
                    if (!hit || !float.IsFinite(rayHit.Point.Y))
                    {
                        throw new InvalidOperationException("Expected valid floor raycast hit during concurrent background bubble prepare.");
                    }

                    int c = index.ComputeCapsuleContacts(
                        new Vector3(0f, 0.25f, 0f),
                        new Vector3(0f, 1.25f, 0f),
                        0.35f,
                        contacts,
                        filter);
                    if (c <= 0)
                    {
                        throw new InvalidOperationException("Expected valid floor capsule contact during concurrent background bubble prepare.");
                    }

                    int n = index.QueryAabb(new Vector3(-2f, -1f, -2f), new Vector3(2f, 2f, 2f), aabbSlots, filter);
                    if (n <= 0)
                    {
                        throw new InvalidOperationException("Expected valid AABB broadphase overlap during concurrent background bubble prepare.");
                    }

                    if (Interlocked.Increment(ref queryCount) == 1)
                        firstQuery.SetResult();
                }
            }
            catch (Exception ex)
            {
                queryException = ex;
                firstQuery.TrySetException(ex);
            }
        });

        double maxSwapMs = 0d;
        try
        {
            // A scheduled task may otherwise never run before the last swap.
            await firstQuery.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Vector3[] waypoints =
            [
                new Vector3(17f, 0f, 0f),
                new Vector3(17f, 0f, 17f),
                new Vector3(0f, 0f, 17f),
                new Vector3(0f, 0f, 0f)
            ];

            for (int w = 0; w < waypoints.Length; w++)
            {
                var wp = waypoints[w];
                using var prepared = await Task.Run(() => index.PrepareVisualMeshProximityBubble(snapshot, wp, bubbleRadius: 48f));
                Assert.NotNull(prepared);
                Assert.True(prepared!.ReusedMeshBvhCount > 0);

                long ts0 = Stopwatch.GetTimestamp();
                bool swapped = index.ApplyPreparedVisualMeshProximityBubble(prepared);
                double swapMs = Stopwatch.GetElapsedTime(ts0).TotalMilliseconds;
                Assert.True(swapped);
                Assert.True(prepared.IsApplied);
                Assert.True(prepared.IsDisposed);
                if (swapMs > maxSwapMs) maxSwapMs = swapMs;
            }
        }
        finally
        {
            stopQueriesCts.Cancel();
            await readerTask;
        }

        Assert.Null(queryException);
        Assert.True(Volatile.Read(ref queryCount) > 0);
        Assert.True(maxSwapMs < 0.5, $"Expected UI-thread atomic bubble swap < 0.5 ms, measured {maxSwapMs:F4} ms.");

        index.ClearVisualMeshProximityBubble();
        Assert.Equal(0L, index.VisualMeshBubbleRetainedBytes);
        Assert.Equal(0L, index.EstimatedRetainedBytes);
    }

    [Fact]
    public async Task StaleCancelledAndDisposedPreparedBubbles_ReleaseZeroRetainedBytesWithoutCorruptingActiveBubble()
    {
        // 36 x 36 @ 4m spacing covers [-72..+72], so moving +20m enters ~100 genuinely new meshes outside the initial 48m bubble.
        const int side = 36;
        const float spacing = 4f;
        var (snapshot, lazyStore) = BuildUniqueGridSnapshot(side, spacing, gridSubdivisions: 2, useLazyResolverOnly: true);

        using var index = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true);
        Assert.True(index.UpdateVisualMeshProximityBubble(
            snapshot,
            Vector3.Zero,
            bubbleRadius: 48f,
            recenterThreshold: 16f,
            resolveMesh: u => lazyStore.TryGetValue(u.MeshIndex, out var m) ? m : null));

        long activeBytesBefore = index.VisualMeshBubbleRetainedBytes;
        Assert.True(activeBytesBefore > 0);

        // Case 1: Cancelled mid-build returns null cleanly and leaves active bubble intact
        using var cancelCts = new CancellationTokenSource();
        int callsBeforeCancel = 0;
        var cancelledResult = index.PrepareVisualMeshProximityBubble(
            snapshot,
            new Vector3(20f, 0f, 0f),
            bubbleRadius: 48f,
            resolveMesh: u =>
            {
                if (Interlocked.Increment(ref callsBeforeCancel) >= 3)
                {
                    cancelCts.Cancel();
                }
                return lazyStore.TryGetValue(u.MeshIndex, out var m) ? m : null;
            },
            cancellationToken: cancelCts.Token);
        Assert.Null(cancelledResult);
        Assert.True(index.HasVisualMeshProximityBubble);
        Assert.Equal(activeBytesBefore, index.VisualMeshBubbleRetainedBytes);

        // Case 2: Prepared bubble finishes, then is discarded as stale without applying -> 0 retained bytes, active bubble intact
        var stalePrepared = index.PrepareVisualMeshProximityBubble(
            snapshot,
            new Vector3(20f, 0f, 0f),
            bubbleRadius: 48f,
            resolveMesh: u => lazyStore.TryGetValue(u.MeshIndex, out var m) ? m : null);
        Assert.NotNull(stalePrepared);
        Assert.True(stalePrepared!.EstimatedRetainedBytes > 0);
        Assert.True(stalePrepared.ReusedMeshBvhCount > 0);
        stalePrepared.Dispose();
        Assert.True(stalePrepared.IsDisposed);
        Assert.False(stalePrepared.IsApplied);
        Assert.Equal(0L, stalePrepared.EstimatedRetainedBytes);
        Assert.False(index.ApplyPreparedVisualMeshProximityBubble(stalePrepared));

        // Active bubble must still collide properly after stale prepared bubble was disposed (surviving BVHs untouched!)
        var filter = ColliderQueryFilter.VisualMeshOnlyDefault;
        Assert.True(index.Raycast(new Vector3(0f, 4f, 0f), -Vector3.UnitY, 8f, out var hit, filter));
        Assert.InRange(hit.Point.Y, -0.05f, 0.05f);

        // Case 3: Active index is cleared/disposed WHILE a background Prepare is in-flight -> applying returns false & frees 100%
        using var enteredResolve = new ManualResetEventSlim(false);
        using var allowFinish = new ManualResetEventSlim(false);
        var bgTask = Task.Run(() => index.PrepareVisualMeshProximityBubble(
            snapshot,
            new Vector3(22f, 0f, 0f),
            bubbleRadius: 48f,
            resolveMesh: u =>
            {
                enteredResolve.Set();
                allowFinish.Wait(TimeSpan.FromSeconds(5));
                return lazyStore.TryGetValue(u.MeshIndex, out var m) ? m : null;
            }));

        Assert.True(enteredResolve.Wait(TimeSpan.FromSeconds(5)));
        index.Dispose();
        Assert.True(index.IsDisposed);
        Assert.Equal(0L, index.EstimatedRetainedBytes);
        Assert.Equal(0L, index.VisualMeshBubbleRetainedBytes);

        allowFinish.Set();
        var afterDisposePrepared = await bgTask;
        if (afterDisposePrepared != null)
        {
            Assert.False(index.ApplyPreparedVisualMeshProximityBubble(afterDisposePrepared));
            afterDisposePrepared.Dispose();
            Assert.Equal(0L, afterDisposePrepared.EstimatedRetainedBytes);
        }
        Assert.Equal(0L, index.EstimatedRetainedBytes);
        Assert.Equal(0L, index.VisualMeshBubbleRetainedBytes);
    }

    [Fact]
    public void SteadyStateWalkAndBubbleCheck_StrictlyZeroBytesPerFrameAndZeroRetainedOnDispose()
    {
        const int side = 24;
        const float spacing = 4f;
        var (snapshot, _) = BuildUniqueGridSnapshot(side, spacing, gridSubdivisions: 2, useLazyResolverOnly: false);

        using var index = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true);
        Assert.True(index.UpdateVisualMeshProximityBubble(snapshot, Vector3.Zero, bubbleRadius: 48f, recenterThreshold: 16f));

        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Teleport(new Vector3(0f, 1.0f, 0f), 0f, 0f);
        var filter = ColliderQueryFilter.VisualMeshOnlyDefault;
        var idle = default(WalkInputState);
        for (int i = 0; i < 60; i++)
        {
            walk.Step(index, in idle, 1f / 60f, filter);
        }
        Assert.True(walk.IsGrounded);

        var circleWalk = new WalkInputState(1f, 0f, deltaYawRadians: 0.06f);
        for (int i = 0; i < 60; i++)
        {
            walk.Step(index, in circleWalk, 1f / 60f, filter);
            walk.ComputeCameraPose(index, filter, out _, out _, out _);
        }

        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 600; i++)
        {
            Assert.False(index.NeedsVisualMeshBubbleUpdate(snapshot, walk.FeetPosition, recenterThreshold: 16f));
            walk.Step(index, in circleWalk, 1f / 60f, filter);
            walk.ComputeCameraPose(index, filter, out _, out _, out _);
        }
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        Assert.Equal(0L, allocDelta);

        index.Dispose();
        Assert.Equal(0L, index.VisualMeshBubbleRetainedBytes);
        Assert.Equal(0L, index.EstimatedRetainedBytes);
    }

    [Fact]
    public void ExportDepthOcclusionTriangles_TightRegion_SkipsFarCollidersAndPrunesLargeMeshViaLocalLbvh()
    {
        using var builder = new Scene3DColliderIndexBuilder(256);

        // 1. Add 225 spread-out boxes across [-140..140]
        for (int gz = -7; gz <= 7; gz++)
        {
            for (int gx = -7; gx <= 7; gx++)
            {
                builder.AddBoxCollider(
                    Vector3.Zero,
                    new Vector3(1f, 1f, 1f),
                    Matrix4x4.CreateTranslation(new Vector3(gx * 20f, 1f, gz * 20f)),
                    layer: 0, isActive: true, isTrigger: false, sourceItemIndex: (gz + 7) * 15 + (gx + 7));
            }
        }

        // 2. Add one giant 120m x 120m mesh (1,800 triangles) spanning the whole arena
        var giantPayload = BuildSubdividedTilePayload(halfSize: 60f, gridSubdivisions: 30);
        var giantBvh = CompactMeshColliderBvh.BuildFromRightHandedTriangles(
            giantPayload.InterleavedPosNormUv,
            giantPayload.Indices,
            floatStride: 8);
        Assert.NotNull(giantBvh);
        Assert.Equal(1800, giantBvh!.TriangleCount);
        int bvhIdx = builder.RegisterMeshColliderBvh(giantBvh);
        builder.AddMeshColliderInstance(bvhIdx, Matrix4x4.Identity, layer: 0, isActive: true, isTrigger: false, isVisualFallback: false, sourceItemIndex: 999);

        using var index = builder.Build();
        using var fullBuf = new Scene3DDepthOcclusionTriangleBuffer();
        using var tightBuf = new Scene3DDepthOcclusionTriangleBuffer();
        var filter = ColliderQueryFilter.SolidWalkDefault;

        int fullTris = index.ExportDepthOcclusionTriangles(fullBuf, filter);
        Assert.Equal(225 * 12 + 1800, fullTris);

        int tightTris = index.ExportDepthOcclusionTriangles(tightBuf, filter, regionCenter: Vector3.Zero, regionRadius: 10f);
        // Must include the center box (12 tris) + only local triangles of the giant mesh near origin, skipping 224 far boxes & >85% of giant mesh!
        Assert.True(tightTris >= 12);
        Assert.True(tightTris < fullTris / 5, $"Expected tight 10m region export ({tightTris} tris) to prune >80% of full scene ({fullTris} tris).");

        // Warm buffer check: repeated tight-region export allocates 0 bytes
        bool allMatched = true;
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++)
        {
            int again = index.ExportDepthOcclusionTriangles(tightBuf, filter, regionCenter: Vector3.Zero, regionRadius: 10f);
            if (again != tightTris) allMatched = false;
        }
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        Assert.True(allMatched);
        Assert.Equal(0L, allocDelta);

        // Far empty region outside entire index bounds returns 0 immediately
        Assert.Equal(0, index.ExportDepthOcclusionTriangles(tightBuf, filter, regionCenter: new Vector3(1000f, 0f, 1000f), regionRadius: 12f));
    }

    [Fact]
    public void ScopedShaderAssetSession_ReusesSingleSessionAcrossMultipleLazyMeshesAndCleansUpOnDispose()
    {
        string fixturePath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
        using var mainAm = new AssetsManager { LazyLoading = false, SpecifyUnityVersion = string.Empty };
        mainAm.LoadFiles(fixturePath);

        var uniqueMeshes = new List<Scene3DUniqueMesh>();
        var items = new List<Scene3DRenderItem>();
        int idx = 0;
        foreach (var sf in mainAm.assetsFileList)
        {
            foreach (var obj in sf.Objects)
            {
                if (obj is Mesh m)
                {
                    uniqueMeshes.Add(new Scene3DUniqueMesh
                    {
                        MeshIndex = idx,
                        Name = m.m_Name ?? $"FixtureMesh_{idx}",
                        MeshSourceFileName = sf.fileName,
                        MeshOriginalPath = fixturePath,
                        MeshPathId = m.m_PathID,
                        LocalMin = new Vector3(-2f),
                        LocalMax = new Vector3(2f)
                    });
                    items.Add(new Scene3DRenderItem
                    {
                        Index = idx,
                        MeshIndex = idx,
                        Name = m.m_Name ?? $"FixtureMesh_{idx}",
                        IsActive = true,
                        IsCollider = false,
                        WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(idx * 3f, 0f, 0f)),
                        WorldMin = new Vector3(idx * 3f - 2f, -2f, -2f),
                        WorldMax = new Vector3(idx * 3f + 2f, 2f, 2f)
                    });
                    idx++;
                }
            }
        }
        Assert.True(uniqueMeshes.Count > 0);

        // Empty main manager forces ephemeral disk decoding through the single scoped session.
        using var lazyAm = new AssetsManager { LazyLoading = true, SpecifyUnityVersion = string.Empty };
        using var scopedSession = new Scene3DShaderAssetSession(
            lazyAm,
            _ => fixturePath,
            maxOpenBundles: 4,
            maxOpenBundleBytes: 64L * 1024 * 1024);

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "ScopedFixtureLazyScene",
            UniqueMeshes = uniqueMeshes,
            Items = items,
            BoundsMin = new Vector3(-10f),
            BoundsMax = new Vector3(100f),
            FocusBoundsMin = new Vector3(-10f),
            FocusBoundsMax = new Vector3(100f),
            RendererItemCount = items.Count,
            ColliderItemCount = 0
        };

        using var colliderIndex = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true);
        using var prepared = colliderIndex.PrepareVisualMeshProximityBubble(
            snapshot,
            Vector3.Zero,
            bubbleRadius: 48f,
            resolveMesh: u => scopedSession.TryReadMeshEphemeral(u, CancellationToken.None));
        Assert.NotNull(prepared);
        Assert.Equal(uniqueMeshes.Count, prepared!.BuiltMeshBvhCount);
        Assert.Equal(1, scopedSession.TotalBundleOpenCount);
        Assert.True(colliderIndex.ApplyPreparedVisualMeshProximityBubble(prepared));

        scopedSession.Dispose();
        Assert.True(scopedSession.IsDisposed);
        Assert.Equal(0, scopedSession.OpenBundleCount);
        Assert.Null(scopedSession.TryReadMeshEphemeral(uniqueMeshes[0], CancellationToken.None));

        colliderIndex.Dispose();
        Assert.Equal(0L, colliderIndex.EstimatedRetainedBytes);
    }

    [Fact]
    public async Task Benchmark_LargeMultiHundredMeshScene_BeforeVsAfter_WritesReport()
    {
        // 36 x 36 = 1,296 unique visual meshes (each 32 triangles) at 3.5m spacing:
        // a 48m proximity bubble contains ~700+ unique meshes (mirroring a dense Unity scene).
        const int side = 36;
        const float spacing = 3.5f;
        const int subdivisions = 4; // 4*4*2 = 32 triangles per unique mesh
        var (snapshot, lazyStore) = BuildUniqueGridSnapshot(side, spacing, gridSubdivisions: subdivisions, useLazyResolverOnly: true);

        int resolveCounter = 0;
        Mesh? CountingResolveMesh(Scene3DUniqueMesh u)
        {
            Interlocked.Increment(ref resolveCounter);
            return lazyStore.TryGetValue(u.MeshIndex, out var mesh) ? mesh : null;
        }

        var origin = Vector3.Zero;
        var recenterTarget = new Vector3(16.5f, 0f, 0f);

        // Warm JIT on a throwaway index
        using (var warmIndex = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true))
        {
            warmIndex.UpdateVisualMeshProximityBubble(snapshot, origin, bubbleRadius: 48f, recenterThreshold: 16f, resolveMesh: CountingResolveMesh);
            using var warmPrep = warmIndex.PrepareVisualMeshProximityBubble(snapshot, recenterTarget, bubbleRadius: 48f, resolveMesh: CountingResolveMesh);
            warmIndex.ApplyPreparedVisualMeshProximityBubble(warmPrep);
        }

        // BEFORE: Synchronous full clear + full rebuild from scratch on UI thread when crossing 16m threshold
        double beforeUiThreadStallMs;
        int beforeResolveCalls;
        int beforeTotalBubbleMeshes;
        using (var beforeIndex = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true))
        {
            Assert.True(beforeIndex.UpdateVisualMeshProximityBubble(snapshot, origin, bubbleRadius: 48f, recenterThreshold: 16f, resolveMesh: CountingResolveMesh));
            Assert.True(beforeIndex.VisualMeshBubbleColliderCount >= 600);

            Volatile.Write(ref resolveCounter, 0);
            long t0 = Stopwatch.GetTimestamp();
            beforeIndex.ClearVisualMeshProximityBubble();
            Assert.True(beforeIndex.UpdateVisualMeshProximityBubble(snapshot, recenterTarget, bubbleRadius: 48f, recenterThreshold: 16f, resolveMesh: CountingResolveMesh));
            beforeUiThreadStallMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            beforeResolveCalls = Volatile.Read(ref resolveCounter);
            beforeTotalBubbleMeshes = beforeIndex.VisualMeshBubbleColliderCount;
        }

        // AFTER: Delta-reused async background Prepare + atomic UI-thread Apply swap
        double afterBgPrepareMs;
        double afterUiThreadSwapMs;
        int afterResolveCalls;
        int afterReusedBvhs;
        int afterBuiltBvhs;
        long steadyStateAllocBytes;
        long postExitRetainedBytes;
        double exportFullMs;
        double exportTightRegionMs;
        int exportFullTris;
        int exportTightRegionTris;

        using (var afterIndex = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: false, skipNativeColliders: true))
        {
            Assert.True(afterIndex.UpdateVisualMeshProximityBubble(snapshot, origin, bubbleRadius: 48f, recenterThreshold: 16f, resolveMesh: CountingResolveMesh));

            Volatile.Write(ref resolveCounter, 0);
            long bgT0 = Stopwatch.GetTimestamp();
            using var prepared = await Task.Run(() => afterIndex.PrepareVisualMeshProximityBubble(
                snapshot,
                recenterTarget,
                bubbleRadius: 48f,
                resolveMesh: CountingResolveMesh));
            afterBgPrepareMs = Stopwatch.GetElapsedTime(bgT0).TotalMilliseconds;

            Assert.NotNull(prepared);
            afterResolveCalls = Volatile.Read(ref resolveCounter);
            afterReusedBvhs = prepared!.ReusedMeshBvhCount;
            afterBuiltBvhs = prepared.BuiltMeshBvhCount;

            long swapT0 = Stopwatch.GetTimestamp();
            bool applied = afterIndex.ApplyPreparedVisualMeshProximityBubble(prepared);
            afterUiThreadSwapMs = Stopwatch.GetElapsedTime(swapT0).TotalMilliseconds;
            Assert.True(applied);

            // Measure depth-occlusion export full bubble vs tight 12m region
            using var triBuf = new Scene3DDepthOcclusionTriangleBuffer();
            var filter = ColliderQueryFilter.VisualMeshOnlyDefault;
            afterIndex.ExportDepthOcclusionTriangles(triBuf, filter); // warm buffer capacity

            long ef0 = Stopwatch.GetTimestamp();
            exportFullTris = afterIndex.ExportDepthOcclusionTriangles(triBuf, filter);
            exportFullMs = Stopwatch.GetElapsedTime(ef0).TotalMilliseconds;

            long et0 = Stopwatch.GetTimestamp();
            exportTightRegionTris = afterIndex.ExportDepthOcclusionTriangles(triBuf, filter, regionCenter: recenterTarget, regionRadius: 12f);
            exportTightRegionMs = Stopwatch.GetElapsedTime(et0).TotalMilliseconds;
            triBuf.Release();

            // Measure steady-state per-frame Walk allocation inside active bubble
            var walk = new Scene3DWalkController { IsThirdPerson = true };
            walk.Teleport(recenterTarget + new Vector3(0f, 1f, 0f), 0f, 0f);
            var idle = default(WalkInputState);
            for (int i = 0; i < 60; i++) walk.Step(afterIndex, in idle, 1f / 60f, filter);
            var walkInput = new WalkInputState(1f, 0f, deltaYawRadians: 0.08f);
            for (int i = 0; i < 30; i++)
            {
                walk.Step(afterIndex, in walkInput, 1f / 60f, filter);
                walk.ComputeCameraPose(afterIndex, filter, out _, out _, out _);
            }
            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 300; i++)
            {
                Assert.False(afterIndex.NeedsVisualMeshBubbleUpdate(snapshot, walk.FeetPosition, recenterThreshold: 16f));
                walk.Step(afterIndex, in walkInput, 1f / 60f, filter);
                walk.ComputeCameraPose(afterIndex, filter, out _, out _, out _);
            }
            steadyStateAllocBytes = GC.GetAllocatedBytesForCurrentThread() - alloc0;

            afterIndex.ClearVisualMeshProximityBubble();
            postExitRetainedBytes = afterIndex.EstimatedRetainedBytes + afterIndex.VisualMeshBubbleRetainedBytes;
        }

        Assert.True(afterUiThreadSwapMs < 0.5, $"Expected UI-thread swap < 0.5 ms, got {afterUiThreadSwapMs:F4} ms.");
        Assert.True(afterResolveCalls < beforeResolveCalls / 3, $"Expected >= 66% fewer resolve calls, before={beforeResolveCalls}, after={afterResolveCalls}.");
        Assert.Equal(0L, steadyStateAllocBytes);
        Assert.Equal(0L, postExitRetainedBytes);

        // Emit benchmark JSON artifact to gitignored scratch directory
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoRoot = null;
        for (int depth = 0; depth < 8 && dir != null; depth++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln")))
            {
                repoRoot = dir.FullName;
                break;
            }
        }
        Assert.NotNull(repoRoot);

        string outDir = Path.Combine(repoRoot!, "scratch", "benchmarks", "viscol-streaming");
        Directory.CreateDirectory(outDir);
        string outPath = Path.Combine(outDir, "benchmarks.json");

        double resolveReductionPct = beforeResolveCalls > 0
            ? (1.0 - (double)afterResolveCalls / beforeResolveCalls) * 100.0
            : 0.0;
        double uiSpeedup = afterUiThreadSwapMs > 1e-6
            ? beforeUiThreadStallMs / afterUiThreadSwapMs
            : double.PositiveInfinity;

        var report = new
        {
            generatedUtc = DateTime.UtcNow,
            scene = new
            {
                totalUniqueMeshes = side * side,
                trianglesPerMesh = subdivisions * subdivisions * 2,
                bubbleRadiusMeters = 48.0,
                recenterDistanceMeters = 16.5,
                meshesInActiveBubble = beforeTotalBubbleMeshes
            },
            before = new
            {
                uiThreadRecenterStallMs = Math.Round(beforeUiThreadStallMs, 4),
                resolveMeshCallsOnRecenter = beforeResolveCalls,
                reusedBvhCount = 0,
                builtBvhCount = beforeResolveCalls,
                exportDepthOcclusionFullBubbleMs = Math.Round(exportFullMs, 4),
                exportDepthOcclusionFullBubbleTriangles = exportFullTris
            },
            after = new
            {
                backgroundPrepareMs = Math.Round(afterBgPrepareMs, 4),
                uiThreadAtomicSwapMs = Math.Round(afterUiThreadSwapMs, 4),
                resolveMeshCallsOnRecenter = afterResolveCalls,
                reusedBvhCount = afterReusedBvhs,
                builtBvhCount = afterBuiltBvhs,
                steadyStatePerFrameAllocBytes = steadyStateAllocBytes,
                postExitRetainedBytes,
                exportDepthOcclusionTightRegion12mMs = Math.Round(exportTightRegionMs, 4),
                exportDepthOcclusionTightRegion12mTriangles = exportTightRegionTris
            },
            improvement = new
            {
                uiThreadStallSpeedupX = double.IsFinite(uiSpeedup) ? Math.Round(uiSpeedup, 1) : 9999.0,
                resolveMeshCallReductionPercent = Math.Round(resolveReductionPct, 2),
                backgroundPrepareSpeedupVsBeforeX = afterBgPrepareMs > 1e-6 ? Math.Round(beforeUiThreadStallMs / afterBgPrepareMs, 2) : 0.0
            }
        };

        string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(outPath, json);
        Assert.True(File.Exists(outPath));
    }
}
