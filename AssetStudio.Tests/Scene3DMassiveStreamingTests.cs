#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.Viewport;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("GlobalLoggerMutation")]
public sealed class Scene3DMassiveStreamingTests
{
    private const float TestRegionSize = 64f;

    [Theory]
    [InlineData(10_000)]
    [InlineData(50_000)]
    [InlineData(100_000)]
    [InlineData(500_000)]
    [InlineData(1_000_000)]
    public void SpatialIndex_AndFlatLbvh_MultiRegionWorlds_HaveExactParityAndNoDuplicates(int instanceCount)
    {
        var mins = new NumericsVector3[instanceCount];
        var maxs = new NumericsVector3[instanceCount];
        var minX = new float[instanceCount];
        var minY = new float[instanceCount];
        var minZ = new float[instanceCount];
        var maxX = new float[instanceCount];
        var maxY = new float[instanceCount];
        var maxZ = new float[instanceCount];
        var flags = new uint[instanceCount];
        var originalIndices = new int[instanceCount];

        int[] sharedMeshTriangleCounts = [120, 240, 360, 480, 640, 960, 1280, 1600, 2000, 2400];
        var materialKeyUsage = new int[32];
        long totalRepresentedTriangles = 0;

        int gridSide = Math.Max(4, (int)Math.Ceiling(Math.Sqrt(instanceCount / 160.0)));
        uint seed = unchecked(0x9E3779B9u ^ (uint)instanceCount);
        const uint stdFlags = Scene3DCullingAccelerator.FlagIsActive
            | Scene3DCullingAccelerator.FlagCastShadows
            | Scene3DCullingAccelerator.FlagHasMesh;

        int expectedOutliers = 0;
        for (int i = 0; i < instanceCount; i++)
        {
            totalRepresentedTriangles += sharedMeshTriangleCounts[i % sharedMeshTriangleCounts.Length];
            materialKeyUsage[i % materialKeyUsage.Length]++;

            NumericsVector3 mn;
            NumericsVector3 mx;
            if (i < 16)
            {
                float halfExtent = i switch
                {
                    < 4 => 40f,
                    < 8 => 125f,
                    < 12 => 600f,
                    _ => 5_000f
                };
                float ox = ((i & 3) - 1.5f) * 10f;
                float oz = (((i >> 2) & 3) - 1.5f) * 10f;
                mn = new NumericsVector3(ox - halfExtent, -halfExtent * 0.25f, oz - halfExtent);
                mx = new NumericsVector3(ox + halfExtent, halfExtent * 0.25f, oz + halfExtent);
                expectedOutliers++;
            }
            else
            {
                int rx = (int)(NextUInt(ref seed) % (uint)gridSide) - gridSide / 2;
                int rz = (int)(NextUInt(ref seed) % (uint)gridSide) - gridSide / 2;
                float cx = rx * TestRegionSize + NextFloat(ref seed) * (TestRegionSize - 4f) + 2f;
                float cy = (NextFloat(ref seed) - 0.5f) * 40f;
                float cz = rz * TestRegionSize + NextFloat(ref seed) * (TestRegionSize - 4f) + 2f;
                float hx = 0.5f + NextFloat(ref seed) * 3.5f;
                float hy = 0.5f + NextFloat(ref seed) * 3.5f;
                float hz = 0.5f + NextFloat(ref seed) * 3.5f;
                mn = new NumericsVector3(cx - hx, cy - hy, cz - hz);
                mx = new NumericsVector3(cx + hx, cy + hy, cz + hz);
            }

            mins[i] = mn;
            maxs[i] = mx;
            minX[i] = mn.X;
            minY[i] = mn.Y;
            minZ[i] = mn.Z;
            maxX[i] = mx.X;
            maxY[i] = mx.Y;
            maxZ[i] = mx.Z;
            flags[i] = stdFlags;
            originalIndices[i] = i;
        }

        Assert.True(totalRepresentedTriangles >= 1_000_000L);
        Assert.All(materialKeyUsage, static count => Assert.True(count > 0));

        var spatial = new Scene3DSpatialIndex(TestRegionSize);
        spatial.Build(mins, maxs);
        Assert.Equal(instanceCount, spatial.ItemCount);
        Assert.Equal(expectedOutliers, spatial.OutlierCount);

        var lbvh = Scene3DFlatLbvh.BuildFromSoA(
            instanceCount, minX, minY, minZ, maxX, maxY, maxZ, flags, originalIndices);
        Assert.Equal(instanceCount, lbvh.ItemCount);

        var sphereCenter = new NumericsVector3(16f, 0f, 16f);
        const float sphereRadius = 48f;
        var expectedSphere = BruteForceSphere(mins, maxs, sphereCenter, sphereRadius);
        Assert.Contains(0, expectedSphere);
        Assert.Contains(12, expectedSphere);

        var actualSphere = new List<int>(expectedSphere.Count + 16);
        spatial.QuerySphere(sphereCenter, sphereRadius, actualSphere);
        AssertExactUniqueSet(expectedSphere, actualSphere);

        var lbvhSphere = new List<int>(expectedSphere.Count + 16);
        lbvh.QuerySphere(sphereCenter, sphereRadius, lbvhSphere);
        AssertExactUniqueSet(expectedSphere, lbvhSphere);

        var boxMin = new NumericsVector3(-32f, -20f, -32f);
        var boxMax = new NumericsVector3(72f, 20f, 72f);
        var expectedBox = BruteForceBox(mins, maxs, boxMin, boxMax);
        Assert.Contains(4, expectedBox);
        Assert.Contains(15, expectedBox);

        var actualBox = new List<int>(expectedBox.Count + 16);
        spatial.QueryBox(boxMin, boxMax, actualBox);
        AssertExactUniqueSet(expectedBox, actualBox);

        var lbvhBox = new List<int>(expectedBox.Count + 16);
        lbvh.QueryOrthoBox(
            NumericsVector3.UnitX, NumericsVector3.UnitY, NumericsVector3.UnitZ,
            boxMin.X, boxMax.X, boxMin.Y, boxMax.Y, boxMin.Z, boxMax.Z,
            lbvhBox, out _);
        AssertExactUniqueSet(expectedBox, lbvhBox);

        var sweepOrigin = new NumericsVector3(-12f, 0f, -12f);
        var sweepVelocity = new NumericsVector3(36f, 8f, 28f);
        const float lookAheadSeconds = 1.5f;
        const float sweepRadius = 18f;
        const float verticalPad = 14f;
        var expectedSweep = BruteForceSweptEnvelope(mins, maxs, sweepOrigin, sweepVelocity, lookAheadSeconds, sweepRadius, verticalPad);
        Assert.Contains(8, expectedSweep);
        Assert.Contains(12, expectedSweep);

        var actualSweep = new List<int>(expectedSweep.Count + 16);
        spatial.QuerySweptEnvelope(sweepOrigin, sweepVelocity, lookAheadSeconds, sweepRadius, verticalPad, actualSweep);
        AssertExactUniqueSet(expectedSweep, actualSweep);

        var allRegionItems = new HashSet<int>();
        var regionBuffer = new List<int>(256);
        Scene3DRegionKey? sampleRegion = null;
        int regionSum = 0;
        foreach (var regionKey in spatial.EnumerateRegions())
        {
            sampleRegion ??= regionKey;
            regionBuffer.Clear();
            spatial.GetRegionItems(regionKey, regionBuffer);
            regionSum += regionBuffer.Count;
            for (int r = 0; r < regionBuffer.Count; r++)
            {
                int id = regionBuffer[r];
                Assert.True(id >= expectedOutliers, "Outlier item leaked into a standard grid region.");
                Assert.True(allRegionItems.Add(id), $"Duplicate item {id} returned across regions.");
            }
        }

        Assert.Equal(instanceCount - expectedOutliers, regionSum);
        Assert.Equal(instanceCount - expectedOutliers, allRegionItems.Count);

        Assert.True(sampleRegion.HasValue);
        var sampleItems = new List<int>();
        spatial.GetRegionItems(sampleRegion.Value, sampleItems);
        var expectedRegionSet = new HashSet<int>(sampleItems);
        Assert.Equal(sampleItems.Count, expectedRegionSet.Count);
        Assert.True(spatial.GetRegionBounds(sampleRegion.Value, out var rMin, out var rMax, out int rCount));
        Assert.Equal(sampleItems.Count, rCount);

        var regionLbvh = spatial.GetOrBuildRegionLbvh(sampleRegion.Value);
        Assert.NotNull(regionLbvh);
        var regionLbvhHits = new List<int>(sampleItems.Count);
        regionLbvh!.QueryOrthoBox(
            NumericsVector3.UnitX, NumericsVector3.UnitY, NumericsVector3.UnitZ,
            rMin.X - 1f, rMax.X + 1f, rMin.Y - 1f, rMax.Y + 1f, rMin.Z - 1f, rMax.Z + 1f,
            regionLbvhHits, out _);
        AssertExactUniqueSet(expectedRegionSet, regionLbvhHits);
    }

    [Fact]
    public void SpatialIndex_UpdateItemBounds_MovesAcrossRegionsAndOutlierOctreeWithoutFullRebuild()
    {
        NumericsVector3[] mins =
        [
            new(1f, 0f, 1f),
            new(10f, 0f, 10f),
            new(200f, 0f, 200f),
            new(-200f, -50f, -200f)
        ];
        NumericsVector3[] maxs =
        [
            new(3f, 2f, 3f),
            new(12f, 2f, 12f),
            new(204f, 4f, 204f),
            new(200f, 50f, 200f)
        ];

        var index = new Scene3DSpatialIndex(TestRegionSize);
        index.Build(mins, maxs);
        Assert.Equal(1, index.OutlierCount);

        var originKey = Scene3DSpatialIndex.GetRegionKey(new NumericsVector3(2f, 0f, 2f), TestRegionSize);
        var targetKey = Scene3DSpatialIndex.GetRegionKey(new NumericsVector3(140f, 0f, 140f), TestRegionSize);
        var originalRegionLbvh = index.GetOrBuildRegionLbvh(originKey);
        Assert.NotNull(originalRegionLbvh);

        Assert.False(index.UpdateItemBounds(99, NumericsVector3.Zero, NumericsVector3.One));

        Assert.True(index.UpdateItemBounds(0, new NumericsVector3(139f, 0f, 139f), new NumericsVector3(141f, 2f, 141f)));
        var scratch = new List<int>();
        index.GetRegionItems(originKey, scratch);
        Assert.DoesNotContain(0, scratch);
        Assert.Contains(1, scratch);

        scratch.Clear();
        index.GetRegionItems(targetKey, scratch);
        Assert.Contains(0, scratch);

        var rebuiltOriginLbvh = index.GetOrBuildRegionLbvh(originKey);
        Assert.NotNull(rebuiltOriginLbvh);
        Assert.NotSame(originalRegionLbvh, rebuiltOriginLbvh);

        scratch.Clear();
        index.QueryBox(new NumericsVector3(0f, 0f, 0f), new NumericsVector3(4f, 4f, 4f), scratch);
        Assert.DoesNotContain(0, scratch);
        Assert.Contains(3, scratch);

        scratch.Clear();
        index.QueryBox(new NumericsVector3(138f, 0f, 138f), new NumericsVector3(142f, 4f, 142f), scratch);
        Assert.Contains(0, scratch);

        Assert.True(index.UpdateItemBounds(0, new NumericsVector3(-120f, -5f, -120f), new NumericsVector3(120f, 5f, 120f)));
        Assert.Equal(2, index.OutlierCount);
        scratch.Clear();
        index.GetRegionItems(targetKey, scratch);
        Assert.DoesNotContain(0, scratch);
        scratch.Clear();
        index.QuerySphere(new NumericsVector3(100f, 0f, -100f), 25f, scratch);
        Assert.Contains(0, scratch);
        Assert.Contains(3, scratch);

        var movedOutlierKey = Scene3DSpatialIndex.GetRegionKey(new NumericsVector3(320f, 0f, -64f), TestRegionSize);
        Assert.True(index.UpdateItemBounds(3, new NumericsVector3(319f, 0f, -65f), new NumericsVector3(321f, 2f, -63f)));
        Assert.Equal(1, index.OutlierCount);
        scratch.Clear();
        index.GetRegionItems(movedOutlierKey, scratch);
        Assert.Contains(3, scratch);
        scratch.Clear();
        index.QuerySweptEnvelope(
            new NumericsVector3(315f, 0f, -64f),
            new NumericsVector3(12f, 0f, 0f),
            lookAheadSeconds: 1f,
            baseRadius: 3f,
            verticalPad: 4f,
            scratch);
        Assert.Contains(3, scratch);
        Assert.DoesNotContain(0, scratch);
    }

    [Fact]
    public void FlatLbvh_Morton63_HandlesExtremeMultiKilometerWorldWithoutPrecisionCollapse()
    {
        var minsList = new List<NumericsVector3>();
        var maxsList = new List<NumericsVector3>();

        for (int i = 0; i < 64; i++)
        {
            float dx = (i % 8) * 1.5f;
            float dz = (i / 8) * 1.5f;
            var west = new NumericsVector3(-250_000f + dx, 0f, -250_000f + dz);
            minsList.Add(west);
            maxsList.Add(west + new NumericsVector3(0.5f, 1f, 0.5f));

            var east = new NumericsVector3(250_000f + dx, 0f, 250_000f + dz);
            minsList.Add(east);
            maxsList.Add(east + new NumericsVector3(0.5f, 1f, 0.5f));
        }

        int spanningOutlierId = minsList.Count;
        minsList.Add(new NumericsVector3(-50_000f, -500f, -50_000f));
        maxsList.Add(new NumericsVector3(50_000f, 500f, 50_000f));

        var mins = minsList.ToArray();
        var maxs = maxsList.ToArray();
        var bvh = new Scene3DFlatLbvh();
        bvh.Rebuild(mins, maxs);

        var targetWest = new NumericsVector3(-250_000f + 3f, 0.5f, -250_000f + 3f);
        var expectedWest = BruteForceSphere(mins, maxs, targetWest, 0.6f);
        Assert.Single(expectedWest);
        var actualWest = new List<int>();
        bvh.QuerySphere(targetWest, 0.6f, actualWest);
        AssertExactUniqueSet(expectedWest, actualWest);

        var targetEastMin = new NumericsVector3(250_000f + 4.4f, -0.5f, 250_000f + 4.4f);
        var targetEastMax = new NumericsVector3(250_000f + 5.1f, 1.5f, 250_000f + 5.1f);
        var expectedEast = BruteForceBox(mins, maxs, targetEastMin, targetEastMax);
        Assert.Single(expectedEast);
        var actualEast = new List<int>();
        bvh.QueryOrthoBox(
            NumericsVector3.UnitX, NumericsVector3.UnitY, NumericsVector3.UnitZ,
            targetEastMin.X, targetEastMax.X, targetEastMin.Y, targetEastMax.Y, targetEastMin.Z, targetEastMax.Z,
            actualEast, out _);
        AssertExactUniqueSet(expectedEast, actualEast);

        var originHits = new List<int>();
        bvh.QuerySphere(NumericsVector3.Zero, 10f, originHits);
        Assert.Equal(new[] { spanningOutlierId }, originHits);
    }

    [Fact]
    public void SpatialIndex_CollectRegionKeys_EmptyAndAllOutlierHugeRanges_ReturnPromptly()
    {
        var emptyIndex = new Scene3DSpatialIndex(TestRegionSize);
        var keys = new HashSet<Scene3DRegionKey>();
        var sw = Stopwatch.StartNew();

        emptyIndex.CollectRegionKeysInBounds(
            new NumericsVector3(-1e8f, -100f, -1e8f),
            new NumericsVector3(1e8f, 100f, 1e8f),
            keys);
        Assert.Empty(keys);

        emptyIndex.CollectRegionKeysInSweptEnvelope(
            new NumericsVector3(-1e7f, 0f, -1e7f),
            new NumericsVector3(2e7f, 0f, 2e7f),
            lookAheadSeconds: 2f,
            baseRadius: 500f,
            keys);
        Assert.Empty(keys);

        var allOutlierIndex = new Scene3DSpatialIndex(TestRegionSize);
        allOutlierIndex.Build(
            [new NumericsVector3(-100f, -10f, -100f), new NumericsVector3(-500f, -50f, -500f)],
            [new NumericsVector3(100f, 10f, 100f), new NumericsVector3(500f, 50f, 500f)]);
        Assert.Equal(0, allOutlierIndex.RegionCount);
        Assert.Equal(2, allOutlierIndex.OutlierCount);

        allOutlierIndex.CollectRegionKeysInBounds(
            new NumericsVector3(-1e7f, -100f, -1e7f),
            new NumericsVector3(1e7f, 100f, 1e7f),
            keys);
        Assert.Empty(keys);

        allOutlierIndex.CollectRegionKeysInSweptEnvelope(
            new NumericsVector3(-1e6f, 0f, -1e6f),
            new NumericsVector3(1e6f, 0f, -1e6f),
            lookAheadSeconds: 4f,
            baseRadius: 1000f,
            keys);
        Assert.Empty(keys);

        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Huge range key collection took unexpectedly long: {sw.Elapsed}.");
    }

    [Fact]
    public void SpatialBoundsStore_PartitionedQueriesAndIncrementalUpdates_PreserveExistingItems()
    {
        using var temp = new ScopedTempDir("spatial-bounds-store");
        string projectDir = Directory.CreateDirectory(Path.Combine(temp.Root, "Project")).FullName;
        string dummyFile = Path.Combine(projectDir, "world.assets");
        File.WriteAllBytes(dummyFile, new byte[32]);

        using var cache = new SQLiteProjectIndexCache(Path.Combine(temp.Root, "Cache"));
        var scan = ProjectScanner.ScanFolder(projectDir);
        string signature = cache.GetFolderSignature(scan);
        Assert.True(cache.SaveIndexCache(projectDir, signature, scan, "2022.3.20f1", [], preserveSemanticRelations: false));

        var items = new List<SpatialBoundItemRecord>();
        int nextIndex = 0;
        for (int rz = 0; rz < 5; rz++)
        {
            for (int rx = 0; rx < 5; rx++)
            {
                float bx = rx * TestRegionSize;
                float bz = rz * TestRegionSize;
                items.Add(new SpatialBoundItemRecord(
                    RegionX: rx,
                    RegionZ: rz,
                    IsOutlier: false,
                    ItemIndex: nextIndex++,
                    GameObjectPathId: 1000L + nextIndex,
                    MeshKey: rx * 10 + rz,
                    MaterialKey: rx + rz,
                    Min: new AssetStudio.Vector3(bx + 2f, 0f, bz + 2f),
                    Max: new AssetStudio.Vector3(bx + 10f, 8f, bz + 10f),
                    LodMask: 1u,
                    Flags: 0u));
            }
        }

        int finiteOutlierIndex = nextIndex++;
        items.Add(new SpatialBoundItemRecord(
            RegionX: 0,
            RegionZ: 0,
            IsOutlier: true,
            ItemIndex: finiteOutlierIndex,
            GameObjectPathId: 9001L,
            MeshKey: 901,
            MaterialKey: 91,
            Min: new AssetStudio.Vector3(60f, -10f, 60f),
            Max: new AssetStudio.Vector3(140f, 30f, 140f),
            LodMask: 4u,
            Flags: 0u));

        int nonStandardOutlierIndex = nextIndex++;
        items.Add(new SpatialBoundItemRecord(
            RegionX: 2,
            RegionZ: 2,
            IsOutlier: true,
            ItemIndex: nonStandardOutlierIndex,
            GameObjectPathId: 9002L,
            MeshKey: 902,
            MaterialKey: 92,
            Min: new AssetStudio.Vector3(float.NaN, 0f, 0f),
            Max: new AssetStudio.Vector3(0f, 0f, 0f),
            LodMask: 8u,
            Flags: Scene3DSpatialBoundsStore.FlagNonStandardBounds));

        const string sceneKey = "scene:open-world";
        Assert.True(Scene3DSpatialBoundsStore.WriteSceneSpatialBounds(
            cache, projectDir, signature, sceneKey, items, replaceExisting: true,
            itemByteEstimator: static _ => 256L));

        var allSummaries = new List<SpatialRegionSummary>();
        Scene3DSpatialBoundsStore.ReadRegionSummaries(cache, projectDir, signature, sceneKey, allSummaries, includeOutliers: true);
        Assert.Equal(27, allSummaries.Count);

        var gridOnlySummaries = new List<SpatialRegionSummary>();
        Scene3DSpatialBoundsStore.ReadRegionSummaries(cache, projectDir, signature, sceneKey, gridOnlySummaries, includeOutliers: false);
        Assert.Equal(25, gridOnlySummaries.Count);

        var boxMin = new AssetStudio.Vector3(65f, 0f, 65f);
        var boxMax = new AssetStudio.Vector3(135f, 6f, 68f);
        var boxWithOutliers = new List<SpatialRegionSummary>();
        Scene3DSpatialBoundsStore.QueryRegionsIntersectingBox(cache, projectDir, signature, sceneKey, boxMin, boxMax, boxWithOutliers, includeOutliers: true);
        Assert.Contains(boxWithOutliers, static s => !s.IsOutlier && s.RegionX == 1 && s.RegionZ == 1);
        Assert.Contains(boxWithOutliers, static s => !s.IsOutlier && s.RegionX == 2 && s.RegionZ == 1);
        Assert.Contains(boxWithOutliers, static s => s.IsOutlier && s.RegionX == 0 && s.RegionZ == 0);
        Assert.Contains(boxWithOutliers, static s => s.IsOutlier && s.RegionX == 2 && s.RegionZ == 2);
        Assert.DoesNotContain(boxWithOutliers, static s => !s.IsOutlier && s.RegionX == 0 && s.RegionZ == 0);
        Assert.DoesNotContain(boxWithOutliers, static s => !s.IsOutlier && s.RegionX == 4 && s.RegionZ == 4);

        var boxNoOutliers = new List<SpatialRegionSummary>();
        Scene3DSpatialBoundsStore.QueryRegionsIntersectingBox(cache, projectDir, signature, sceneKey, boxMin, boxMax, boxNoOutliers, includeOutliers: false);
        Assert.Equal(2, boxNoOutliers.Count);
        Assert.All(boxNoOutliers, static s => Assert.False(s.IsOutlier));

        var sweptWithOutliers = new List<SpatialRegionSummary>();
        Scene3DSpatialBoundsStore.QueryRegionsInSweptEnvelope(
            cache, projectDir, signature, sceneKey,
            origin: new AssetStudio.Vector3(196f, 2f, 6f),
            velocity: new AssetStudio.Vector3(0f, 0f, 64f),
            lookAheadSeconds: 1f,
            baseRadius: 4f,
            verticalPad: 6f,
            sweptWithOutliers,
            includeOutliers: true);
        Assert.Contains(sweptWithOutliers, static s => !s.IsOutlier && s.RegionX == 3 && s.RegionZ == 0);
        Assert.Contains(sweptWithOutliers, static s => !s.IsOutlier && s.RegionX == 3 && s.RegionZ == 1);
        Assert.Contains(sweptWithOutliers, static s => s.IsOutlier && s.RegionX == 2 && s.RegionZ == 2);
        Assert.DoesNotContain(sweptWithOutliers, static s => !s.IsOutlier && s.RegionX == 0 && s.RegionZ == 4);

        var sweptNoOutliers = new List<SpatialRegionSummary>();
        Scene3DSpatialBoundsStore.QueryRegionsInSweptEnvelope(
            cache, projectDir, signature, sceneKey,
            origin: new AssetStudio.Vector3(196f, 2f, 6f),
            velocity: new AssetStudio.Vector3(0f, 0f, 64f),
            lookAheadSeconds: 1f,
            baseRadius: 4f,
            verticalPad: 6f,
            sweptNoOutliers,
            includeOutliers: false);
        Assert.Equal(2, sweptNoOutliers.Count);

        var readItems = new List<SpatialBoundItemRecord>();
        int readCount = Scene3DSpatialBoundsStore.ReadRegionItems(
            cache, projectDir, signature, sceneKey, [(1, 1), (2, 1), (1, 1)], readItems, includeOutliers: false);
        Assert.Equal(2, readCount);
        Assert.Equal(2, readItems.Count);
        Assert.All(readItems, static r => Assert.True((r.RegionX == 1 || r.RegionX == 2) && r.RegionZ == 1 && !r.IsOutlier));

        var streamedItems = new List<SpatialBoundItemRecord>();
        int streamedCount = Scene3DSpatialBoundsStore.StreamRegionItems(
            cache, projectDir, signature, sceneKey, [(1, 1), (2, 1)], streamedItems.Add, includeOutliers: true);
        Assert.Equal(4, streamedCount);
        Assert.Contains(streamedItems, r => r.ItemIndex == finiteOutlierIndex);
        Assert.Contains(streamedItems, r => r.ItemIndex == nonStandardOutlierIndex);
        Assert.DoesNotContain(streamedItems, static r => !r.IsOutlier && r.RegionX == 4 && r.RegionZ == 4);

        var incrementalItem = new SpatialBoundItemRecord(
            RegionX: 0,
            RegionZ: 0,
            IsOutlier: false,
            ItemIndex: nextIndex++,
            GameObjectPathId: 9999L,
            MeshKey: 777,
            MaterialKey: 77,
            Min: new AssetStudio.Vector3(12f, -2f, 12f),
            Max: new AssetStudio.Vector3(24f, 16f, 24f),
            LodMask: 2u,
            Flags: Scene3DSpatialBoundsStore.FlagIsCollider);

        Assert.True(Scene3DSpatialBoundsStore.WriteSceneSpatialBounds(
            cache, projectDir, signature, sceneKey, [incrementalItem], replaceExisting: false,
            itemByteEstimator: static _ => 512L));

        var updatedSummaries = new List<SpatialRegionSummary>();
        Scene3DSpatialBoundsStore.ReadRegionSummaries(cache, projectDir, signature, sceneKey, updatedSummaries, includeOutliers: false);
        Assert.Equal(25, updatedSummaries.Count);

        var region00 = Assert.Single(updatedSummaries, static s => s.RegionX == 0 && s.RegionZ == 0);
        Assert.Equal(2, region00.ItemCount);
        Assert.Equal(new AssetStudio.Vector3(2f, -2f, 2f), region00.Min);
        Assert.Equal(new AssetStudio.Vector3(24f, 16f, 24f), region00.Max);
        Assert.Equal(3u, region00.LodMask);
        Assert.True(region00.HasColliders);
        Assert.Equal(1024L, region00.EstimatedBytes);

        var region00Items = new List<SpatialBoundItemRecord>();
        Scene3DSpatialBoundsStore.ReadRegionItems(cache, projectDir, signature, sceneKey, [(0, 0)], region00Items, includeOutliers: false);
        Assert.Equal(2, region00Items.Count);
        Assert.Contains(region00Items, static r => r.ItemIndex == 0);
        Assert.Contains(region00Items, r => r.ItemIndex == incrementalItem.ItemIndex);

        var region44 = Assert.Single(updatedSummaries, static s => s.RegionX == 4 && s.RegionZ == 4);
        Assert.Equal(1, region44.ItemCount);
        Assert.Equal(256L, region44.EstimatedBytes);
    }

    [Fact]
    public void ShaderKeyCodec_NegativePartitions_HaveZeroCollisionAndExactRoundtrip()
    {
        int[] indices = [0, 999_999, 1_000_000, 2_000_000];
        var allKeys = new HashSet<int>();

        foreach (int index in indices)
        {
            int sessionKey = Scene3DShaderKeyCodec.SessionShaderMeshKey(index);
            int animatedKey = Scene3DShaderKeyCodec.AnimatedShaderMeshKey(index);

            Assert.True(sessionKey < 0);
            Assert.True(animatedKey < 0);
            Assert.NotEqual(sessionKey, animatedKey);
            Assert.True(allKeys.Add(sessionKey), $"Session key collision at index {index}.");
            Assert.True(allKeys.Add(animatedKey), $"Animated key collision at index {index}.");

            Assert.True(Scene3DShaderKeyCodec.IsSessionShaderMeshKey(sessionKey));
            Assert.False(Scene3DShaderKeyCodec.IsAnimatedShaderMeshKey(sessionKey));
            Assert.True(Scene3DShaderKeyCodec.TryDecodeSessionShaderMeshKey(sessionKey, out int decodedSession));
            Assert.Equal(index, decodedSession);
            Assert.False(Scene3DShaderKeyCodec.TryDecodeAnimatedShaderMeshKey(sessionKey, out _));

            Assert.True(Scene3DShaderKeyCodec.IsAnimatedShaderMeshKey(animatedKey));
            Assert.False(Scene3DShaderKeyCodec.IsSessionShaderMeshKey(animatedKey));
            Assert.True(Scene3DShaderKeyCodec.TryDecodeAnimatedShaderMeshKey(animatedKey, out int decodedAnimated));
            Assert.Equal(index, decodedAnimated);
            Assert.False(Scene3DShaderKeyCodec.TryDecodeSessionShaderMeshKey(animatedKey, out _));
        }

        Assert.Equal(indices.Length * 2, allKeys.Count);
    }

    [Fact]
    public void ShaderItemDenseCache_UsesPagedTablesAboveContiguousThreshold()
    {
        var snapshot = new Scene3DPreviewSnapshot
        {
            Items =
            [
                new Scene3DRenderItem { Index = 0, MeshIndex = 0 },
                new Scene3DRenderItem { Index = 1_200_000, MeshIndex = 1 },
                new Scene3DRenderItem { Index = 2_500_000, MeshIndex = 2 }
            ]
        };

        var cache = new Scene3DShaderItemDenseCache(
            snapshot,
            FrozenDictionary<int, Scene3DLightmapEntry>.Empty,
            uses2DRenderer: false,
            Array.Empty<Scene3DReflectionProbeBounds>(),
            new SceneMaterialVariants());

        Assert.True(cache.UsesPagedTables);
        Assert.Empty(cache.RealMaterialKeys);

        int[] indices = [0, 1_200_000, 2_500_000];
        foreach (int idx in indices)
        {
            int expectedMatKey = idx + 77;
            var probeNoRot = new Scene3DDualReflectionProbeSelection(idx % 5, (idx + 1) % 5, 0.35f);
            var probeWithRot = new Scene3DDualReflectionProbeSelection((idx + 2) % 7, (idx + 3) % 7, 0.80f);

            cache.SetRealMaterialKey(idx, expectedMatKey);
            cache.SetStaticDualProbe(idx, useProbeRotation: false, probeNoRot);
            cache.SetStaticDualProbe(idx, useProbeRotation: true, probeWithRot);

            Assert.Equal(expectedMatKey, cache.GetRealMaterialKey(idx));
            Assert.Equal(probeNoRot, cache.GetStaticDualProbe(idx, useProbeRotation: false));
            Assert.Equal(probeWithRot, cache.GetStaticDualProbe(idx, useProbeRotation: true));
            Assert.Equal(0, cache.GetRealMaterialKey(idx + 1));
            Assert.Equal(Scene3DShaderItemDenseCache.UncachedProbe, cache.GetStaticDualProbe(idx + 1, useProbeRotation: false).PrimaryIndex);
            Assert.Equal(Scene3DShaderItemDenseCache.UncachedProbe, cache.GetStaticDualProbe(idx + 1, useProbeRotation: true).PrimaryIndex);
        }
    }

    [Fact]
    public void ScenePreparation_PreservesSourceOrderAcrossDistanceAndMeshQuality()
    {
        Scene3DShaderViewItem[] items =
        [
            new(new Scene3DRenderItem { Index = 0, MeshIndex = 0, IsActive = false, WorldMin = new(900f, 0f, 900f), WorldMax = new(901f, 1f, 901f), RepresentationKind = Scene3DRepresentationKind.FullQuality }, NumericsMatrix4x4.Identity, 900f),
            new(new Scene3DRenderItem { Index = 1, MeshIndex = 1, IsActive = false, WorldMin = new(900f, 0f, 900f), WorldMax = new(901f, 1f, 901f), RepresentationKind = Scene3DRepresentationKind.CoarseLod }, NumericsMatrix4x4.Identity, 900f),
            new(new Scene3DRenderItem { Index = 2, MeshIndex = 2, IsActive = false, WorldMin = new(40f, 0f, 0f), WorldMax = new(41f, 1f, 1f) }, NumericsMatrix4x4.Identity, 40f),
            new(new Scene3DRenderItem { Index = 3, MeshIndex = 3, IsActive = false, WorldMin = new(800f, 0f, 800f), WorldMax = new(801f, 1f, 801f) }, NumericsMatrix4x4.Identity, 800f),
            new(new Scene3DRenderItem { Index = 4, MeshIndex = 4, IsActive = true, WorldMin = new(500f, 0f, 0f), WorldMax = new(501f, 1f, 1f) }, NumericsMatrix4x4.Identity, 500f),
            new(new Scene3DRenderItem { Index = 5, MeshIndex = 5, IsActive = true, IsCollider = true, TerrainDataId = "terrain:0", WorldMin = new(-5f, -1f, -5f), WorldMax = new(5f, 1f, 5f) }, NumericsMatrix4x4.Identity, 5f)
        ];

        var snapshot = new Scene3DPreviewSnapshot
        {
            Items = items.Select(static i => i.Item).ToArray(),
            UniqueMeshes = Enumerable.Range(0, items.Length)
                .Select(i => new Scene3DUniqueMesh
                {
                    MeshIndex = i,
                    RepresentationKind = i == 1 ? Scene3DRepresentationKind.CoarseLod : Scene3DRepresentationKind.FullQuality
                })
                .ToArray()
        };

        var order = Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot);
        Assert.Equal(new[] { 4, 0, 1, 2, 3 }, order.Select(static item => item.Index));
        Assert.Equal(new[] { 4 }, Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, includeInactive: false)
            .Select(static item => item.Index));
        Assert.Equal(Scene3DRepresentationKind.FullQuality, order[1].RepresentationKind);
        Assert.Equal(Scene3DRepresentationKind.CoarseLod, order[2].RepresentationKind);
    }

    [Fact]
    public void ScenePreparation_SelectionAndWalkChangesPreserveTheSessionUntilItIsCancelled()
    {
        using var host = new LiveSceneRenderingHost();
        var snapshot = new Scene3DPreviewSnapshot();
        var state = new Scene3DShaderViewSessionState { Snapshot = snapshot, NextPrepItem = 73 };
        using var coordinator = new SceneRenderingCoordinator(state, host);
        var token = state.GetOrCreatePrepToken();
        var generation = state.Generation;
        foreach (float displacement in new[] { 0f, 10000f, -10000f, 0f })
        {
            var position = new NumericsVector3(displacement, 0f, 0f);
            coordinator.UpdateSelectedItems(new HashSet<int> { (int)Math.Abs(displacement) });
            coordinator.UpdateWalkCollisionEnvelope(new WalkCollisionEnvelope(
                position, -position, 10f, 1f, position - NumericsVector3.One, position + NumericsVector3.One, IsActive: true));
            Assert.Equal(73, state.NextPrepItem);
            Assert.Equal(token, state.GetOrCreatePrepToken());
            Assert.True(state.AcceptsWave(generation, snapshot, token));
            Assert.Equal(0L, state.EvictionRevision);
        }

        state.ResetPrepToken();
        Assert.True(token.IsCancellationRequested);
        Assert.False(state.AcceptsWave(generation, snapshot, token));
    }

    [Fact]
    public void PressureProtection_IncludesShadowOnlyDrawsAndAllDetailMapsWithoutProximityRules()
    {
        var caster = new Scene3DRenderItem
        {
            Index = 0, MeshIndex = 3, DetailAlbedoTextureIndex = 4, DetailNormalTextureIndex = 5,
            HeightTextureIndex = 6, WorldMin = new(9999f), WorldMax = new(10000f)
        };
        var unseen = new Scene3DRenderItem { Index = 1, MeshIndex = 7, TextureIndex = 8 };
        var snapshot = new Scene3DPreviewSnapshot { Items = [caster, unseen] };
        var keep = SceneStreamingKeepSets.Compute(snapshot, [caster], null, default);
        Assert.Contains(3, keep.KeepMeshKeys);
        Assert.Contains(4, keep.KeepTextureKeys);
        Assert.Contains(5, keep.KeepTextureKeys);
        Assert.Contains(6, keep.KeepTextureKeys);
        Assert.DoesNotContain(7, keep.KeepMeshKeys);
        Assert.DoesNotContain(8, keep.KeepTextureKeys);
    }

    [Fact]
    public void PressureProtection_PreservesDrawsSelectionAndWalkResources()
    {
        using var temp = new ScopedTempDir("keep-sets");
        string terrainBundlePath = Path.Combine(temp.Root, "terrain.bundle");
        string colliderBundlePath = Path.Combine(temp.Root, "colliders.bundle");
        File.WriteAllBytes(terrainBundlePath, [1, 2, 3]);
        File.WriteAllBytes(colliderBundlePath, [4, 5, 6]);

        var camera = new FreeFlyCameraState
        {
            Position = NumericsVector3.Zero,
            YawRadians = 0f,
            PitchRadians = 0f,
            NearPlane = 0.5f,
            FarPlane = 600f
        };
        var frustum = ViewFrustum.FromViewProjection(camera.ComputeViewProjectionMatrix(16f / 9f));

        var snapshot = new Scene3DPreviewSnapshot
        {
            UniqueMeshes =
            [
                new Scene3DUniqueMesh { MeshIndex = 0, MeshOriginalPath = colliderBundlePath, MeshSourceFileName = "colliders.bundle" },
                new Scene3DUniqueMesh { MeshIndex = 1, MeshSourceFileName = "selected.bundle" },
                new Scene3DUniqueMesh { MeshIndex = 2, MeshSourceFileName = "ahead.bundle" },
                new Scene3DUniqueMesh { MeshIndex = 3, MeshSourceFileName = "frustum.bundle" },
                new Scene3DUniqueMesh { MeshIndex = 4, MeshSourceFileName = "unseen.bundle" }
            ],
            TerrainColliders =
            [
                new Scene3DTerrainColliderInfo(
                    Name: "Terrain",
                    HierarchyPath: "Terrain",
                    SourceFileName: "terrain.bundle",
                    GameObjectPathId: 10,
                    Layer: 0,
                    IsActive: true,
                    IsEnabled: true,
                    IsTrigger: false,
                    EnableTreeColliders: false,
                    WorldMatrix: NumericsMatrix4x4.Identity,
                    WorldMin: new NumericsVector3(-10f, -2f, -10f),
                    WorldMax: new NumericsVector3(10f, 2f, 10f),
                    TerrainDataSourceFileName: "terrain.bundle",
                    TerrainDataOriginalPath: terrainBundlePath,
                    TerrainDataPathId: 20,
                    TerrainDataId: "terrain:20")
            ],
            Items =
            [
                new Scene3DRenderItem { Index = 0, MeshIndex = 0, TextureIndex = 10, IsCollider = true, WorldMin = new(-2f, -1f, -2f), WorldMax = new(2f, 1f, 2f) },
                new Scene3DRenderItem { Index = 1, MeshIndex = 1, TextureIndex = 11, WorldMin = new(-400f, 0f, -400f), WorldMax = new(-398f, 2f, -398f) },
                new Scene3DRenderItem { Index = 2, MeshIndex = 2, TextureIndex = 12, WorldMin = new(-180f, 0f, -2f), WorldMax = new(-178f, 2f, 2f) },
                new Scene3DRenderItem { Index = 3, MeshIndex = 3, TextureIndex = 13, WorldMin = new(-2f, -2f, 350f), WorldMax = new(2f, 2f, 354f) },
                new Scene3DRenderItem { Index = 4, MeshIndex = 4, TextureIndex = 14, WorldMin = new(400f, 0f, -450f), WorldMax = new(402f, 2f, -448f) }
            ]
        };

        var walkEnv = new WalkCollisionEnvelope(
            NumericsVector3.Zero, new NumericsVector3(-90f, 0f, 0f), 10f, 2f,
            new NumericsVector3(-10f, -5f, -10f), new NumericsVector3(10f, 5f, 10f), IsActive: true);
        var drawn = snapshot.Items.Where(item => !item.IsCollider && frustum.IntersectsAabb(item.WorldMin, item.WorldMax))
            .ToArray();
        var keep = SceneStreamingKeepSets.Compute(snapshot, drawn, new HashSet<int> { 1 }, walkEnv);
        Assert.Contains(0, keep.KeepMeshKeys);
        Assert.Contains(1, keep.KeepMeshKeys);
        Assert.Contains(2, keep.KeepMeshKeys);
        Assert.Contains(3, keep.KeepMeshKeys);
        Assert.DoesNotContain(4, keep.KeepMeshKeys);

        Assert.Contains(10, keep.KeepTextureKeys);
        Assert.Contains(11, keep.KeepTextureKeys);
        Assert.Contains(12, keep.KeepTextureKeys);
        Assert.Contains(13, keep.KeepTextureKeys);
        Assert.DoesNotContain(14, keep.KeepTextureKeys);

        Assert.Contains(terrainBundlePath, keep.ProtectedBundlePaths);
        Assert.Contains(colliderBundlePath, keep.ProtectedBundlePaths);
    }

    [Fact]
    public void EphemeralBundleStore_SetProtectedBundlePaths_ProtectsFullPathsAndBareFilenames()
    {
        using var temp = new ScopedTempDir("ephemeral-protect");
        string pathFull = WriteSyntheticAssetsFile(temp.Root, "protected_full.assets", 101L, "FullAsset");
        string pathName = WriteSyntheticAssetsFile(temp.Root, "protected_name.assets", 102L, "NameAsset");
        string pathDropA = WriteSyntheticAssetsFile(temp.Root, "evictable_a.assets", 103L, "DropA");
        string pathDropB = WriteSyntheticAssetsFile(temp.Root, "evictable_b.assets", 104L, "DropB");
        string pathDropC = WriteSyntheticAssetsFile(temp.Root, "evictable_c.assets", 105L, "DropC");

        using var am = new AssetsManager();
        var resolver = new AssetDiskPathResolver(am, fileName =>
        {
            string candidate = Path.Combine(temp.Root, fileName);
            return File.Exists(candidate) ? candidate : null;
        });
        var outcomes = new Scene3DShaderOutcomeTracker();
        using var store = new EphemeralBundleStore(
            am, resolver, outcomes,
            maxOpenBundles: 1,
            maxOpenBundleBytes: 128L * 1024 * 1024,
            onActiveManagerChanged: static _ => { });

        store.SetProtectedBundlePaths([pathFull, "protected_name.assets"]);

        Assert.NotNull(store.EnsureDiskFileLoaded(pathFull, CancellationToken.None));
        Assert.NotNull(store.EnsureDiskFileLoaded(pathName, CancellationToken.None));
        Assert.NotNull(store.EnsureDiskFileLoaded(pathDropA, CancellationToken.None));
        Assert.NotNull(store.EnsureDiskFileLoaded(pathDropB, CancellationToken.None));
        Assert.NotNull(store.EnsureDiskFileLoaded(pathDropC, CancellationToken.None));
        store.TrimToCapacity();

        Assert.NotNull(store.TryFindSerializedFile("protected_full.assets", 101L, ClassIDType.TextAsset));
        Assert.NotNull(store.TryFindSerializedFile("protected_name.assets", 102L, ClassIDType.TextAsset));
        Assert.Null(store.TryFindSerializedFile("evictable_a.assets", 103L, ClassIDType.TextAsset));
        Assert.Null(store.TryFindSerializedFile("evictable_b.assets", 104L, ClassIDType.TextAsset));
        Assert.NotNull(store.TryFindSerializedFile("evictable_c.assets", 105L, ClassIDType.TextAsset));
        Assert.True(store.TotalEvictedBundleCount >= 2);

        store.SetProtectedBundlePaths(null);
        store.TrimToCapacity();
        Assert.True(store.OpenBundleCount <= 1);
    }

    [Fact]
    public void SceneRenderer_EvictDistantResources_EvictsDistantPreservesProtectedAndRebindsAcrossQualityTiers()
    {
        using IShaderPreviewDevice device = CreateLiveGpuDevice();
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

        const int size = 128;
        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 5.5f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 1.5f, 0f, true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eye);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        var keptTex = CreateSolidRgba8Texture(20, 220, 40, 255, size: 4) with { AssetCacheKey = "fallback:evict-tier-kept" };
        var coarseTex = CreateSolidRgba8Texture(64, 16, 128, 255, size: 2) with { AssetCacheKey = "fallback:evict-tier-2" };
        var fullTex = CreateQuadrantRgba8Texture(size: 4) with { AssetCacheKey = "fallback:evict-tier-2" };

        renderer.UploadFallbackSceneTexture(1, keptTex, srgb: true);
        renderer.UploadFallbackSceneTexture(2, fullTex, srgb: true);
        renderer.AddMaterial(1, BuildUrpUnlitColorMaterial("Synthetic/KeptGreen", new NumericsVector4(0.1f, 0.85f, 0.2f, 1f)));
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(
            BaseColorLinear: NumericsVector4.One,
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            IsDoubleSided: true,
            IsUnlit: true,
            BaseMapTextureIndex: 2));

        AddUnitQuadMesh(renderer, 1);
        AddUnitQuadMesh(renderer, 2);
        AddUnitQuadMesh(renderer, 3);
        AddUnitQuadMesh(renderer, 4);
        AddUnitQuadMesh(renderer, 5);

        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(0.9f, 0.9f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.4f, 0f, 0f), ViewDepth: 5.5f, IsFallbackPbr: false),
            new(1, MaterialKey: 2, MeshKey: 2, WorldUnity: NumericsMatrix4x4.CreateScale(0.9f, 0.9f, 1f) * NumericsMatrix4x4.CreateTranslation(1.4f, 0f, 0f), ViewDepth: 5.5f, IsFallbackPbr: true)
        ];

        Scene3DShaderDraw[] drawsNearOnly = [draws[0]];

        var baselineFullFrame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);

        renderer.Render(drawsNearOnly, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
        renderer.UpdateMeshResidencySignal(2, new GpuResidencySignals(IsCurrentlyVisible: false, IsUsedBySelectedObject: false, ActiveOperationCount: 0, CameraDistanceSq: 100_000f));
        renderer.UpdateMeshResidencySignal(3, new GpuResidencySignals(IsUsedBySelectedObject: true));
        renderer.UpdateMeshResidencySignal(4, new GpuResidencySignals(ActiveOperationCount: 1));
        renderer.UpdateMeshResidencySignal(5, new GpuResidencySignals(IsCurrentlyVisible: true));

        var evictedFirst = new List<int>();
        var firstEviction = renderer.EvictDistantResources(
            new HashSet<int> { 1 },
            new HashSet<int> { 1 },
            targetBytesToFree: 0,
            evictedMeshKeysOut: evictedFirst);

        Assert.True(firstEviction.EvictedMeshes >= 1);
        Assert.True(firstEviction.EvictedTextures >= 1);
        Assert.True(firstEviction.ReclaimedBytes > 0);
        Assert.Contains(2, evictedFirst);
        Assert.DoesNotContain(1, evictedFirst);
        Assert.DoesNotContain(3, evictedFirst);
        Assert.DoesNotContain(4, evictedFirst);
        Assert.DoesNotContain(5, evictedFirst);
        Assert.False(renderer.HasMesh(2));
        Assert.True(renderer.HasMesh(1));
        Assert.True(renderer.HasMesh(3));
        Assert.True(renderer.HasMesh(4));
        Assert.True(renderer.HasMesh(5));
        Assert.True(renderer.HasFallbackSceneTexture(1, srgb: true));
        Assert.False(renderer.HasFallbackSceneTexture(2, srgb: true));

        AddUnitQuadMesh(renderer, 2);
        renderer.UploadFallbackSceneTexture(2, coarseTex, srgb: true);
        var coarseFrame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
        Assert.False(baselineFullFrame.RgbaPixels.AsSpan().SequenceEqual(coarseFrame.RgbaPixels));

        renderer.Render(drawsNearOnly, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
        renderer.UpdateMeshResidencySignal(2, new GpuResidencySignals(IsCurrentlyVisible: false, IsUsedBySelectedObject: false, ActiveOperationCount: 0, CameraDistanceSq: 100_000f));
        var evictedSecond = new List<int>();
        var secondEviction = renderer.EvictDistantResources(
            new HashSet<int> { 1 },
            new HashSet<int> { 1 },
            targetBytesToFree: 0,
            evictedMeshKeysOut: evictedSecond);
        Assert.Contains(2, evictedSecond);
        Assert.True(secondEviction.EvictedTextures >= 1);
        Assert.False(renderer.HasFallbackSceneTexture(2, srgb: true));

        AddUnitQuadMesh(renderer, 2);
        renderer.UploadFallbackSceneTexture(2, fullTex, srgb: true);
        var restoredFullFrame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
        Assert.True(renderer.HasMesh(2));
        Assert.True(renderer.HasFallbackSceneTexture(2, srgb: true));
        Assert.Equal(baselineFullFrame.RgbaPixels, restoredFullFrame.RgbaPixels);
    }

    [Fact]
    public void SceneRenderer_EvictDistantResources_RealUrpMaterialTexture_RendersFallbackWithoutInvalidSamplerAndRestoresParity()
    {
        var deviceFactories = new List<(string Name, Func<IShaderPreviewDevice> Create)>();
        if (D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            deviceFactories.Add(("D3D11", static () => new D3D11PreviewDevice()));
        }
        if (VulkanPreviewDevice.IsAvailable(out _, forceSoftware: false))
        {
            deviceFactories.Add(("Vulkan", static () => new VulkanPreviewDevice()));
        }
        if (OpenGlOffscreenContext.IsAvailable(out _))
        {
            deviceFactories.Add(("OpenGL", static () => new OpenGlPreviewDevice()));
        }
        Assert.NotEmpty(deviceFactories);

        const int size = 128;
        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 5.5f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 1.5f, 0f, true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eye);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };

        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(0.9f, 0.9f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.4f, 0f, 0f), ViewDepth: 5.5f, IsFallbackPbr: false),
            new(1, MaterialKey: 10, MeshKey: 10, WorldUnity: NumericsMatrix4x4.CreateScale(0.9f, 0.9f, 1f) * NumericsMatrix4x4.CreateTranslation(1.4f, 0f, 0f), ViewDepth: 5.5f, IsFallbackPbr: false)
        ];

        foreach (var (backendName, createDevice) in deviceFactories)
        {
            var capturedWarnings = new ConcurrentQueue<string>();
            var previousLogger = Logger.Default;
            Logger.Default = new CapturingWarningLogger(capturedWarnings);
            try
            {
                using IShaderPreviewDevice device = createDevice();
                using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

                var evictableTex = CreateQuadrantRgba8Texture(size: 4) with
                {
                    AssetCacheKey = $"urp:evict-parity-{backendName}",
                    Filter = 2,
                    Wrap = 0,
                    WrapV = 0,
                    WrapW = 0,
                    Anisotropy = 8,
                    MipBias = 0f,
                    Srgb = true
                };

                renderer.AddMaterial(1, BuildUrpUnlitColorMaterial("Synthetic/KeptGreen", new NumericsVector4(0.1f, 0.85f, 0.2f, 1f)));
                renderer.AddMaterial(10, BuildUrpTexturedUnlitMaterial("Synthetic/EvictableTexturedUrp", evictableTex));
                AddUnitQuadMesh(renderer, 1);
                AddUnitQuadMesh(renderer, 10);

                var emptyFrame = renderer.Render([], view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
                var baselineFrame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
                int baselineRightDiff = CountDiffPixelsInRightHalf(baselineFrame.RgbaPixels, emptyFrame.RgbaPixels, size);
                Assert.True(baselineRightDiff > 100, $"Expected baseline textured URP quad to render on {backendName}, got {baselineRightDiff} pixels.");

                renderer.UpdateMeshResidencySignal(10, new GpuResidencySignals(IsCurrentlyVisible: false, IsUsedBySelectedObject: false, ActiveOperationCount: 0, CameraDistanceSq: 100_000f));

                var evictedMeshes = new List<int>();
                var evictedMaterials = new List<int>();
                var eviction = renderer.EvictDistantResources(
                    new HashSet<int> { 1 },
                    new HashSet<int>(),
                    targetBytesToFree: 0,
                    evictedMeshKeysOut: evictedMeshes,
                    evictedMaterialKeysOut: evictedMaterials);

                Assert.True(eviction.EvictedMeshes >= 1, $"Expected mesh eviction on {backendName}.");
                Assert.True(eviction.EvictedTextures >= 1, $"Expected texture eviction on {backendName}.");
                Assert.True(eviction.ReclaimedBytes > 0, $"Expected reclaimed bytes on {backendName}.");
                Assert.Contains(10, evictedMeshes);
                Assert.DoesNotContain(1, evictedMeshes);
                Assert.Contains(10, evictedMaterials);
                Assert.DoesNotContain(1, evictedMaterials);
                Assert.False(renderer.HasMesh(10));

                AddUnitQuadMesh(renderer, 10);
                var fallbackFrame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
                int fallbackRightDiff = CountDiffPixelsInRightHalf(fallbackFrame.RgbaPixels, emptyFrame.RgbaPixels, size);
                Assert.True(fallbackRightDiff > 100, $"Expected evicted URP shader pass not to be skipped on {backendName}, got {fallbackRightDiff} pixels.");
                Assert.Equal(baselineRightDiff, fallbackRightDiff);
                Assert.False(baselineFrame.RgbaPixels.AsSpan().SequenceEqual(fallbackFrame.RgbaPixels),
                    $"Expected fallback pixels to differ from evicted textured frame on {backendName}.");

                renderer.AddMaterial(11, BuildUrpTexturedUnlitMaterial("Synthetic/RestoredTextureHolder", evictableTex));
                var restoredFrame = renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, renderOptions, lighting, camera.NearPlane, camera.FarPlane);
                Assert.True(baselineFrame.RgbaPixels.AsSpan().SequenceEqual(restoredFrame.RgbaPixels),
                    $"Expected exact pixel parity after re-uploading evicted URP material texture on {backendName}.");

                AssertNoSkippedOrInvalidSamplerWarnings(capturedWarnings, backendName);
            }
            finally
            {
                Logger.Default = previousLogger;
            }
        }
    }

    [Fact]
    public void D3D11PreviewDevice_SetSampler_DefaultHandle_BindsNullWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(D3D11PreviewDevice.IsSupportedOnCurrentHost());
            Assert.Throws<PlatformNotSupportedException>(() => new D3D11PreviewDevice());
            return;
        }
        Assert.True(D3D11PreviewDevice.IsSupportedOnCurrentHost());
        using var device = new D3D11PreviewDevice();
        using (device.EnterContextScope())
        {
            var sampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 2, WrapMode: 0));
            try
            {
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 3, default);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
                long callsBeforePixelUnbind = device.ShadowStats.SetSamplerCalls;
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, default);
                Assert.Equal(callsBeforePixelUnbind + 1, device.ShadowStats.SetSamplerCalls);

                device.SetSampler(ShaderPreviewProgramKind.Vertex, 0, sampler);
                long callsBeforeVertexUnbind = device.ShadowStats.SetSamplerCalls;
                device.SetSampler(ShaderPreviewProgramKind.Vertex, 0, default);
                Assert.Equal(callsBeforeVertexUnbind + 1, device.ShadowStats.SetSamplerCalls);

                device.SetSamplers(ShaderPreviewProgramKind.Pixel, 0, [sampler, default]);
                device.SetSamplers(ShaderPreviewProgramKind.Pixel, 0, [default, default]);

                var ex = Assert.Throws<InvalidOperationException>(() =>
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, new GpuSamplerHandle(999_999)));
                Assert.Equal("Invalid sampler handle.", ex.Message);
            }
            finally
            {
                device.DestroySampler(sampler);
            }
        }
    }

    [Fact]
    public void ResolveActiveShadowDistance_UrpDefaultsTo150_AndHonorsHdrpMaxShadowDistance()
    {
        var method = typeof(MeshPreviewControl).GetMethod(
            "ResolveActiveShadowDistance",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        float Invoke(Scene3DEnvironmentInfo? env, Scene3DLightInfo? mainLight, float nearPlane, float farPlane) =>
            (float)method!.Invoke(null, [env, mainLight, nearPlane, farPlane])!;

        static Scene3DLightInfo MakeLightWithFade(float shadowFadeDistance) =>
            new("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 1.5f, 0f, true)
            {
                Hdrp = new Scene3DHdrpLight(
                    Radius: 0f,
                    FadeDistance: 1000f,
                    ApplyRangeAttenuation: false,
                    AffectDiffuse: true,
                    AffectSpecular: true,
                    SpotShape: 0,
                    CastsShadows: true,
                    ShadowDimmer: 1f,
                    ShadowTintLinear: NumericsVector3.Zero,
                    PenumbraTint: false,
                    NormalBias: 0.4f,
                    SlopeBias: 0.5f,
                    ShadowNearPlane: 0.1f,
                    ShadowFadeDistance: shadowFadeDistance,
                    ShadowResolution: 512)
            };

        var urpEnv = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        Assert.Equal(150f, Invoke(urpEnv, null, 0.2f, 5000f));
        Assert.Equal(150f, Invoke(urpEnv, MakeLightWithFade(0f), 0.2f, 5000f));
        Assert.Equal(150f, Invoke(urpEnv, MakeLightWithFade(10000f), 0.2f, 5000f));
        Assert.Equal(85f, Invoke(urpEnv, MakeLightWithFade(85f), 0.2f, 5000f));
        Assert.Equal(60f, Invoke(urpEnv, null, 0.2f, 60f));

        var shadowVolume = new Scene3DHdrpVolume(
            IsGlobal: true,
            Priority: 1f,
            Weight: 1f,
            BlendDistance: 0f,
            Layer: 0,
            ShadowSettings: new Scene3DHdrpShadowSettingsOverride(MaxShadowDistance: 320f));
        var hdrpEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpVolumes = new Scene3DHdrpVolumeStack(null, [shadowVolume])
        };
        Assert.Equal(320f, Invoke(hdrpEnv, null, 0.2f, 5000f));
        Assert.Equal(120f, Invoke(hdrpEnv, MakeLightWithFade(120f), 0.2f, 5000f));

        var hdrpNoVolumes = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition };
        Assert.Equal(500f, Invoke(hdrpNoVolumes, null, 0.2f, 5000f));
    }

    [Fact]
    public void PassesFilterWithOverride_RejectsShadowsOnlyEvenWithActiveOverride()
    {
        var filters = new Scene3DFilterOptions(
            ShowRenderers: true,
            ShowColliders: true,
            ShowTriggers: true,
            ShowInactiveObjects: true,
            EnableFrustumCulling: false,
            VisibleLayers: null);

        var transformOverride = new Scene3DLiveTransformOverride(
            "scene.assets",
            42L,
            NumericsMatrix4x4.Identity,
            IsActive: true);

        var shadowsOnlyItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            GameObjectPathId = 42L,
            SourceFileName = "scene.assets",
            Layer = 0,
            IsActive = false,
            CastShadows = Renderer.ShadowCastingModeShadowsOnly,
            IsCollider = false
        };

        Assert.True(shadowsOnlyItem.IsShadowsOnly);
        SceneItemOverrides.ComputeEffectiveWorldBounds(
            shadowsOnlyItem,
            snapshot: null,
            transformOverride,
            out _,
            out _,
            out _,
            out bool effectiveIsActive);
        Assert.True(effectiveIsActive);
        Assert.False(SceneItemOverrides.PassesFilterWithOverride(shadowsOnlyItem, filters, effectiveIsActive));
        Assert.False(SceneItemOverrides.PassesFilterWithOverride(shadowsOnlyItem, filters, effectiveIsActive: false));

        var regularItem = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 0,
            GameObjectPathId = 42L,
            SourceFileName = "scene.assets",
            Layer = 0,
            IsActive = false,
            CastShadows = Renderer.ShadowCastingModeOn,
            IsCollider = false
        };
        Assert.False(regularItem.IsShadowsOnly);
        Assert.True(SceneItemOverrides.PassesFilterWithOverride(regularItem, filters, effectiveIsActive));
    }

    [Fact]
    public void RepresentationGuard_EnsureExportable_AcceptsFullQualityAndRejectsTemporaryKinds()
    {
        Assert.False(Scene3DRepresentationGuard.IsTemporary(Scene3DRepresentationKind.FullQuality));
        Scene3DRepresentationGuard.EnsureExportable(Scene3DRepresentationKind.FullQuality, "export-check");

        Scene3DRepresentationKind[] blocked =
        [
            Scene3DRepresentationKind.CoarseLod,
            Scene3DRepresentationKind.SimplifiedProxy,
            Scene3DRepresentationKind.BoundsPlaceholder,
            Scene3DRepresentationKind.ReducedMipTexture
        ];

        foreach (var kind in blocked)
        {
            Assert.True(Scene3DRepresentationGuard.IsTemporary(kind));
            Assert.Throws<InvalidOperationException>(() => Scene3DRepresentationGuard.EnsureExportable(kind, "export-check"));
        }
    }

    [Fact]
    public void SceneTreeSearch_NonResidentResolver_FindsMatchesInCollapsedLazySceneRoots()
    {
        var collapsedRoot = new GameObjectNode
        {
            Name = "HarborScene",
            IsLazySceneRoot = true,
            IsSceneLoaded = false,
            LazyScene = new LazySceneDescriptor
            {
                Id = "scene:harbor",
                Name = "HarborScene",
                ScenePath = "Assets/Scenes/HarborScene.unity",
                SerializedFileName = "CAB-harbor",
                GameObjectCount = 50,
                RendererCount = 12
            }
        };
        collapsedRoot.AddChild(new GameObjectNode { Name = "Expand to load...", IsPlaceholder = true });

        var loadedRoot = new GameObjectNode
        {
            Name = "LoadedTown",
            IsLazySceneRoot = true,
            IsSceneLoaded = true,
            LazyScene = new LazySceneDescriptor
            {
                Id = "scene:town",
                Name = "LoadedTown",
                ScenePath = "Assets/Scenes/LoadedTown.unity",
                SerializedFileName = "CAB-town",
                GameObjectCount = 10,
                RendererCount = 4
            }
        };
        var liveLantern = new GameObjectNode { Name = "TownLantern" };
        loadedRoot.AddChild(liveLantern);

        var cachedLantern = new GameObjectNode { Name = "HarborLantern" };
        var expectedOwner = new NonResidentSceneSearchMatch(collapsedRoot, cachedLantern, "HarborScene/HarborLantern", FromSqliteCache: true);
        var queriedRoots = new List<GameObjectNode>();

        var matches = SceneTreeSearch.FindMatches(
            [collapsedRoot, loadedRoot],
            "Lantern",
            CancellationToken.None,
            (root, query, _) =>
            {
                queriedRoots.Add(root);
                Assert.Equal("Lantern", query);
                return [expectedOwner];
            },
            out var owners);

        Assert.Equal(new[] { collapsedRoot }, queriedRoots);
        Assert.Equal(new[] { cachedLantern, liveLantern }, matches);
        Assert.NotNull(owners);
        Assert.Same(expectedOwner, owners![cachedLantern]);
        Assert.False(owners.ContainsKey(liveLantern));

        var placeholderHits = SceneTreeSearch.FindMatches(
            [collapsedRoot, loadedRoot],
            "Expand to load",
            CancellationToken.None,
            static (_, _, _) => [],
            out _);
        Assert.Empty(placeholderHits);
    }

    [Fact]
    public void VirtualContainerTreeIndex_SearchPage_PaginatesAndClampsSearchCount()
    {
        var handles = new List<AssetHandle>();
        for (int i = 0; i < 12; i++)
        {
            handles.Add(new AssetHandle
            {
                UniqueID = $"bundle|{i + 1}",
                Name = $"Prop_{i:D2}",
                Type = ClassIDType.Mesh,
                Container = $"assets/props/group_{i % 3}/prop_{i:D2}.asset",
                SerializedFileName = "CAB-props",
                OriginalPath = "props.bundle",
                PathID = i + 1
            });
        }
        handles.Add(new AssetHandle
        {
            UniqueID = "bundle|999",
            Name = "SkyTexture",
            Type = ClassIDType.Texture2D,
            Container = "assets/sky/day.png",
            SerializedFileName = "CAB-sky",
            OriginalPath = "sky.bundle",
            PathID = 999
        });

        var index = VirtualContainerTreeIndex.BuildFromHandles(handles);

        var page1 = index.SearchPage("prop", startIndex: 0, pageSize: 5);
        Assert.Equal(12, page1.TotalMatchedAssets);
        Assert.Equal(5, page1.PageMatchedAssets);
        Assert.Equal(5, page1.DisplayedMatchedAssets);
        Assert.Equal(0, page1.StartIndex);

        var page2 = index.SearchPage("prop", startIndex: 5, pageSize: 5);
        Assert.Equal(12, page2.TotalMatchedAssets);
        Assert.Equal(5, page2.PageMatchedAssets);
        Assert.Equal(10, page2.DisplayedMatchedAssets);
        Assert.Equal(5, page2.StartIndex);

        var page3 = index.SearchPage("prop", startIndex: 10, pageSize: 5);
        Assert.Equal(12, page3.TotalMatchedAssets);
        Assert.Equal(2, page3.PageMatchedAssets);
        Assert.Equal(12, page3.DisplayedMatchedAssets);

        var unboundedZero = index.SearchPage("prop", startIndex: 0, pageSize: 0);
        Assert.Equal(12, unboundedZero.TotalMatchedAssets);
        Assert.Equal(12, unboundedZero.PageMatchedAssets);

        var unboundedNegative = index.SearchPage("prop", startIndex: 0, pageSize: -4);
        Assert.Equal(12, unboundedNegative.TotalMatchedAssets);
        Assert.Equal(12, unboundedNegative.PageMatchedAssets);

        var clampedSearch = index.Search("prop", maxLeafMatches: 0);
        Assert.Equal(12, clampedSearch.TotalMatchedAssets);
        Assert.Equal(1, clampedSearch.PageMatchedAssets);
    }

    [Fact]
    public void WalkController_ComputeCollisionEnvelope_ScalesBeyondLegacyHorizontalAndVerticalCaps()
    {
        var walk = new Scene3DWalkController
        {
            FeetPosition = new NumericsVector3(0f, 100f, 0f),
            Velocity = new NumericsVector3(120f, -300f, 0f),
            BubbleLoadTimeEmaSeconds = 0.5f
        };

        var downEnv = walk.ComputeCollisionEnvelope(isActive: true);
        float horizReach = downEnv.BoundsMax.X - downEnv.Origin.X - downEnv.CoreRadius;
        float downReach = downEnv.Origin.Y - downEnv.BoundsMin.Y;
        Assert.True(horizReach >= 60f, $"Expected horizontal look-ahead >= 60 m, got {horizReach}.");
        Assert.True(downReach >= 150f, $"Expected downward vertical reach >= 150 m, got {downReach}.");

        walk.Velocity = new NumericsVector3(0f, 300f, -120f);
        var upEnv = walk.ComputeCollisionEnvelope(isActive: true);
        float backReach = upEnv.Origin.Z - upEnv.BoundsMin.Z - upEnv.CoreRadius;
        float upReach = upEnv.BoundsMax.Y - upEnv.Origin.Y;
        Assert.True(backReach >= 60f, $"Expected -Z look-ahead >= 60 m, got {backReach}.");
        Assert.True(upReach >= 150f, $"Expected upward vertical reach >= 150 m, got {upReach}.");
    }

    [Fact]
    public void WalkController_GateGravity_PreventsFallThroughAndIgnoresJump()
    {
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var residency = new WalkResidencyConstraint(gateGravity: true);
        var jumpInput = new WalkInputState(moveForward: 0f, moveRight: 0f, jumpPressed: true, jumpHeld: true);

        var walkNoIndex = new Scene3DWalkController();
        walkNoIndex.Teleport(new NumericsVector3(0f, 20f, 0f));
        walkNoIndex.Velocity = new NumericsVector3(0f, -15f, 0f);
        for (int i = 0; i < 60; i++)
        {
            walkNoIndex.Step(null, in jumpInput, 1f / 60f, filter, in residency);
            Assert.True(walkNoIndex.IsGravityGated);
            Assert.Equal(20f, walkNoIndex.FeetPosition.Y);
            Assert.Equal(0f, walkNoIndex.Velocity.Y);
            Assert.False(walkNoIndex.JustJumped);
        }

        using var builder = new Scene3DColliderIndexBuilder(2);
        builder.AddBoxCollider(NumericsVector3.Zero, new NumericsVector3(20f, 0.5f, 20f), NumericsMatrix4x4.CreateTranslation(0f, -100f, 0f));
        using var farFloorIndex = builder.Build();

        var walkWithIndex = new Scene3DWalkController();
        walkWithIndex.Teleport(new NumericsVector3(0f, 20f, 0f));
        walkWithIndex.Velocity = new NumericsVector3(0f, -15f, 0f);
        for (int i = 0; i < 60; i++)
        {
            walkWithIndex.Step(farFloorIndex, in jumpInput, 1f / 60f, filter, in residency);
            Assert.True(walkWithIndex.IsGravityGated);
            Assert.Equal(20f, walkWithIndex.FeetPosition.Y);
            Assert.Equal(0f, walkWithIndex.Velocity.Y);
            Assert.False(walkWithIndex.JustJumped);
        }
    }

    [Fact]
    public void WalkController_ClampFeetToResidentBounds_BlocksOutwardAndAllowsReturningWithoutSnap()
    {
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var residency = new WalkResidencyConstraint(
            gateGravity: true,
            holdHorizontalMovement: false,
            clampToResidentBounds: true,
            residentBoundsMin: new NumericsVector3(-10f, 0f, -10f),
            residentBoundsMax: new NumericsVector3(10f, 10f, 10f),
            boundaryMargin: 0f);

        var movePlusX = new WalkInputState(moveForward: 1f, moveRight: 0f);
        var moveMinusX = new WalkInputState(moveForward: -1f, moveRight: 0f);

        var insideWalk = new Scene3DWalkController();
        insideWalk.Teleport(new NumericsVector3(9.8f, 0f, 0f), yawRadians: MathF.PI * 0.5f, pitchRadians: 0f);
        bool sawClamp = false;
        for (int i = 0; i < 30; i++)
        {
            insideWalk.Step(null, in movePlusX, 1f / 60f, filter, in residency);
            sawClamp |= insideWalk.IsClampedByResidentBoundary;
            Assert.True(insideWalk.FeetPosition.X <= 10.0001f);
        }
        Assert.True(sawClamp);
        Assert.Equal(0f, insideWalk.Velocity.X);

        var outsideWalk = new Scene3DWalkController();
        outsideWalk.Teleport(new NumericsVector3(15f, 0f, 0f), yawRadians: MathF.PI * 0.5f, pitchRadians: 0f);
        outsideWalk.Step(null, in movePlusX, 1f / 60f, filter, in residency);
        Assert.True(outsideWalk.IsClampedByResidentBoundary);
        Assert.Equal(15f, outsideWalk.FeetPosition.X);

        outsideWalk.Step(null, in moveMinusX, 1f / 60f, filter, in residency);
        Assert.True(outsideWalk.FeetPosition.X < 15f, "Walking back toward resident bounds must be allowed.");
        Assert.True(outsideWalk.FeetPosition.X > 10f, "Walking back inward from outside must not snap directly to the boundary.");
    }

    [Fact]
    public void WalkController_HighSpeedSprint_DoesNotTunnelThroughThinWall()
    {
        using var builder = new Scene3DColliderIndexBuilder(4);
        builder.AddBoxCollider(NumericsVector3.Zero, new NumericsVector3(20f, 0.5f, 80f), NumericsMatrix4x4.CreateTranslation(0f, -0.5f, 40f));
        builder.AddBoxCollider(NumericsVector3.Zero, new NumericsVector3(10f, 5f, 0.1f), NumericsMatrix4x4.CreateTranslation(0f, 5f, 60f));
        using var index = builder.Build();

        var walk = new Scene3DWalkController();
        walk.Config.WalkSpeed = 50f;
        walk.Config.SprintMultiplier = 2.0f;
        walk.Config.GroundAcceleration = 200f;
        walk.Teleport(new NumericsVector3(0f, 0.05f, 0f), yawRadians: 0f, pitchRadians: 0f);

        var filter = ColliderQueryFilter.SolidWalkDefault;
        var idle = new WalkInputState(0f, 0f);
        for (int i = 0; i < 10; i++)
        {
            walk.Step(index, in idle, 1f / 60f, filter);
        }

        var sprint = new WalkInputState(moveForward: 1f, moveRight: 0f, sprintHeld: true);
        float maxSpeedObserved = 0f;
        float wallFrontZ = 59.9f;
        float maxAllowedZ = wallFrontZ - walk.Config.SafeRadius() + 0.02f;

        for (int i = 0; i < 120; i++)
        {
            walk.Step(index, in sprint, 1f / 60f, filter);
            if (walk.HorizontalSpeed > maxSpeedObserved)
            {
                maxSpeedObserved = walk.HorizontalSpeed;
            }

            Assert.True(
                walk.FeetPosition.Z <= maxAllowedZ,
                $"Avatar tunneled through thin wall at frame {i}: z={walk.FeetPosition.Z}, maxAllowed={maxAllowedZ}.");
        }

        Assert.True(maxSpeedObserved >= 95f, $"Expected sprint speed to reach >= 95 m/s before wall impact, got {maxSpeedObserved}.");
    }

    [Fact]
    public void WalkCharacterAnimator_FootIk_HoldsSmoothlyAcrossZeroDtAndColliderTransitions()
    {
        string? glbPath = Scene3DWalkCharacterAsset.TryResolveDefaultAssetPath();
        Assert.False(string.IsNullOrWhiteSpace(glbPath));
        using var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(glbPath!);
        asset.ReleaseCpuGeometryAndImageData();

        using var rampBuilder = new Scene3DColliderIndexBuilder(4);
        float slopeRad = 25f * (MathF.PI / 180f);
        var rampMatrix = NumericsMatrix4x4.CreateRotationZ(slopeRad)
            * NumericsMatrix4x4.CreateTranslation(new NumericsVector3(0f, -0.5f / MathF.Cos(slopeRad), 0f));
        rampBuilder.AddBoxCollider(NumericsVector3.Zero, new NumericsVector3(10f, 0.5f, 10f), rampMatrix);
        using var rampIndex = rampBuilder.Build();

        var filter = ColliderQueryFilter.SolidWalkDefault;
        var animator = new Scene3DWalkCharacterAnimator(asset) { EnableFootIk = true };
        var motion = new WalkCharacterMotionInput(
            horizontalSpeed: 0f,
            verticalSpeed: 0f,
            isGrounded: true,
            isSprinting: false,
            hasMoveIntent: false,
            justJumped: false,
            justLanded: false,
            isOnTooSteepSlope: false,
            slopeLimitCos: 0.5735f,
            avatarWorldMatrix: NumericsMatrix4x4.Identity);

        for (int i = 0; i < 45; i++)
        {
            animator.Update(1f / 60f, in motion, rampIndex, filter);
        }

        var settled = animator.LastIkTelemetry;
        Assert.True(MathF.Abs(settled.PelvisOffsetY) > 0.01f);

        animator.Update(0f, in motion, rampIndex, filter);
        var zeroDt = animator.LastIkTelemetry;
        Assert.Equal(settled.PelvisOffsetY, zeroDt.PelvisOffsetY);
        Assert.Equal(settled.LeftFootTargetOffsetY, zeroDt.LeftFootTargetOffsetY);
        Assert.Equal(settled.RightFootTargetOffsetY, zeroDt.RightFootTargetOffsetY);
        Assert.Equal(settled.LeftFootWeight, zeroDt.LeftFootWeight);
        Assert.Equal(settled.RightFootWeight, zeroDt.RightFootWeight);

        animator.NotifyColliderTransition();
        animator.Update(1f / 60f, in motion, colliderIndex: null, filter);
        var firstTransition = animator.LastIkTelemetry;
        Assert.True(MathF.Abs(firstTransition.PelvisOffsetY) > 0.005f, "Foot IK snapped straight to zero on collider transition.");
        Assert.True(MathF.Abs(firstTransition.PelvisOffsetY - settled.PelvisOffsetY) < 0.05f);
    }

    [Fact]
    public async Task SceneRenderingCoordinator_PreparesAndDrawsEachNewSnapshotWithAStationaryCamera()
    {
        string bundle = UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture");
        using var host = new LiveSceneRenderingHost();
        using var glContext = ShaderPreviewRendererFactory.Default.PreferredBackend == ShaderPreviewBackendKind.OpenGL
            ? OpenGlOffscreenContext.Create()
            : null;
        if (glContext != null)
        {
            using var current = glContext.EnterScope();
            host.SharedOpenGlViewport = OpenGlOffscreenContext.Viewport.Capture(glContext.GetProcAddress);
        }
        using var viewport = host.SharedOpenGlViewport;
        host.AssetsManager.LazyLoading = true;
        host.AssetsManager.LoadFiles(bundle);
        var handles = host.AssetsManager.ProjectIndex.GetHandles();
        var material = Assert.Single(handles, h => h.Type == ClassIDType.Material && h.Name == "fixture_mat");
        var mesh = Assert.Single(handles, h => h.Type == ClassIDType.Mesh && h.Name == "fixture_grid");
        host.BundlePaths[material.SerializedFileName] = bundle;
        host.BundlePaths[mesh.SerializedFileName] = bundle;

        var camera = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 3f, 6f),
            YawRadians = MathF.PI,
            PitchRadians = -MathF.PI / 6f,
            NearPlane = 0.1f,
            FarPlane = 50f
        };
        var state = new Scene3DShaderViewSessionState();
        using var coordinator = new SceneRenderingCoordinator(state, host, new ShaderPreviewSceneCache());
        try
        {
            for (int instanceCount = 1; instanceCount <= 2; instanceCount++)
            {
                var items = Enumerable.Range(0, instanceCount).Select(index => new Scene3DRenderItem
                {
                    Index = index,
                    MeshIndex = 0,
                    IsActive = true,
                    MaterialPathId = material.PathID,
                    MaterialSourceFileName = material.SerializedFileName,
                    MaterialName = material.Name,
                    WorldMatrix = NumericsMatrix4x4.CreateTranslation(index * 2f, 0f, -1f),
                    WorldMin = new NumericsVector3(index * 2f - 2f, -0.25f, -1f),
                    WorldMax = new NumericsVector3(index * 2f, 0.25f, 1f)
                }).ToArray();
                var snapshot = new Scene3DPreviewSnapshot
                {
                    SceneTitle = $"StationaryCamera{instanceCount}",
                    Items = items,
                    UniqueMeshes = [new Scene3DUniqueMesh
                    {
                        MeshIndex = 0,
                        MeshSourceFileName = mesh.SerializedFileName,
                        MeshOriginalPath = bundle,
                        MeshPathId = mesh.PathID,
                        Name = mesh.Name
                    }]
                };
                var request = new Scene3DShaderViewRequest(
                    camera.ComputeViewMatrix(), camera.ComputeProjectionMatrix(1f), camera.Position,
                    128, 128, snapshot, items.Select(item => new Scene3DShaderViewItem(
                        item, item.WorldMatrix, 5f, item.WorldMin, item.WorldMax)).ToArray(),
                    NearPlane: camera.NearPlane, FarPlane: camera.FarPlane);
                host.CurrentSnapshot = snapshot;
                host.ViewRequestFactory = () => request;
                host.DirtyVersion++;
                if (instanceCount == 1)
                {
                    host.RunOnUi(coordinator.Start);
                }
                else
                {
                    host.RunOnUi(coordinator.Tick);
                    while (state.PendingTransitionSnapshot != null)
                    {
                        await host.DispatchNextUiActionAsync();
                    }
                }

                Assert.Same(snapshot, state.Snapshot);
                Assert.True(state.Preparing);
                while (state.Preparing || state.HasMoreToPrepare || state.LastAppliedRenderSequence < state.RenderSequence)
                {
                    await host.DispatchNextUiActionAsync();
                    Assert.False(state.DeviceFailed);
                    Assert.DoesNotContain(state.LoggedWarnings.Keys, entry => entry.Key.StartsWith("render-", StringComparison.Ordinal));
                }

                Assert.True(state.PreparationOrder?.IsValueCreated);
                Assert.Equal(Scene3DShaderAssetState.Ready, Assert.Single(state.MaterialStates).Value);
                Assert.Equal(Scene3DShaderMeshTier.FullReady, state.MeshTiers[0]);
                Assert.True(state.HasRenderedUnifiedFrame);
                Assert.Equal(instanceCount, state.LastRealDrawCount);
                Assert.Equal(instanceCount, state.LastRenderedCount);
                Assert.Equal(0, state.LastFallbackDrawCount);
            }
        }
        finally
        {
            coordinator.Stop(synchronousDispose: true);
            await state.TransitionGate.CurrentTeardownTask;
        }
    }

    [Fact]
    public async Task SceneRenderingCoordinator_ThirdPersonWalk360Look_AndPressureEviction_NeverCancelsPrepOrSkipsShaders()
    {
        const int itemCount = 12_000;
        const int meshCount = 32;
        const int materialCount = 300;
        const int distantMeshIndex = meshCount - 1;
        const int distantMaterialKey = 31;
        const int keptMaterialKey = 1;
        const int keptMeshKey = 0;

        var uniqueMeshes = new Scene3DUniqueMesh[meshCount];
        for (int m = 0; m < meshCount; m++)
        {
            uniqueMeshes[m] = new Scene3DUniqueMesh
            {
                MeshIndex = m,
                Name = $"RegionMesh_{m}",
                LocalMin = -NumericsVector3.One,
                LocalMax = NumericsVector3.One
            };
        }

        var items = new Scene3DRenderItem[itemCount];
        var mins = new NumericsVector3[itemCount];
        var maxs = new NumericsVector3[itemCount];
        uint seed = 0x51A7C0DEu;
        var worldMin = new NumericsVector3(float.PositiveInfinity);
        var worldMax = new NumericsVector3(float.NegativeInfinity);

        for (int i = 0; i < itemCount; i++)
        {
            NumericsVector3 mn;
            NumericsVector3 mx;
            int meshIndex;
            int matIndex = i % materialCount;
            if (i == 0)
            {
                meshIndex = keptMeshKey;
                mn = new NumericsVector3(31f, 0f, 34f);
                mx = new NumericsVector3(33f, 2f, 36f);
            }
            else if (i == itemCount - 1)
            {
                meshIndex = distantMeshIndex;
                mn = new NumericsVector3(1999f, -1f, 1999f);
                mx = new NumericsVector3(2001f, 1f, 2001f);
            }
            else
            {
                meshIndex = i % distantMeshIndex;
                int rx = (int)(NextUInt(ref seed) % 9u) - 4;
                int rz = (int)(NextUInt(ref seed) % 9u) - 4;
                float cx = rx * TestRegionSize + NextFloat(ref seed) * (TestRegionSize - 4f) + 2f;
                float cy = NextFloat(ref seed) * 18f;
                float cz = rz * TestRegionSize + NextFloat(ref seed) * (TestRegionSize - 4f) + 2f;
                mn = new NumericsVector3(cx - 1f, cy - 1f, cz - 1f);
                mx = new NumericsVector3(cx + 1f, cy + 1f, cz + 1f);
            }

            mins[i] = mn;
            maxs[i] = mx;
            worldMin = NumericsVector3.Min(worldMin, mn);
            worldMax = NumericsVector3.Max(worldMax, mx);
            var center = (mn + mx) * 0.5f;
            items[i] = new Scene3DRenderItem
            {
                Index = i,
                MeshIndex = meshIndex,
                Name = $"WorldItem_{i}",
                HierarchyPath = $"World/WorldItem_{i}",
                Layer = i % 8,
                IsActive = true,
                IsCollider = false,
                WorldMatrix = NumericsMatrix4x4.CreateTranslation(center),
                WorldMin = mn,
                WorldMax = mx,
                GameObjectPathId = 100_000L + i,
                MaterialPathId = 10_000L + matIndex,
                MaterialSourceFileName = "world_mats.assets",
                SourceFileName = "world_scene.assets"
            };
        }

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "MultiRegionWalk360",
            UniqueMeshes = uniqueMeshes,
            Items = items,
            BoundsMin = worldMin,
            BoundsMax = worldMax
        };

        var spatial = new Scene3DSpatialIndex(TestRegionSize);
        spatial.Build(mins, maxs);

        using var colliderBuilder = new Scene3DColliderIndexBuilder(2);
        colliderBuilder.AddBoxCollider(
            NumericsVector3.Zero,
            new NumericsVector3(160f, 0.5f, 160f),
            NumericsMatrix4x4.CreateTranslation(32f, -0.5f, 32f));
        using var colliderIndex = colliderBuilder.Build();

        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Config.ThirdPersonDistance = 3.5f;
        walk.Teleport(new NumericsVector3(32f, 0.05f, 32f), yawRadians: 0f, pitchRadians: 0f);
        var filter = ColliderQueryFilter.SolidWalkDefault;
        var idle = new WalkInputState(0f, 0f);
        for (int s = 0; s < 10; s++)
        {
            walk.Step(colliderIndex, in idle, 1f / 60f, filter);
        }

        var capturedWarnings = new ConcurrentQueue<string>();
        var prevLogger = Logger.Default;
        Scene3DShaderViewWorker? worker = null;
        LiveSceneRenderingHost? host = null;
        Scene3DShaderViewSessionState? state = null;
        SceneRenderingCoordinator? coordinator = null;
        bool bodySucceeded = false;

        try
        {
            Logger.Default = new CapturingWarningLogger(capturedWarnings);

            ShaderPreviewBackendKind workerBackendKind = ResolveLiveGpuBackendKind();
            worker = new Scene3DShaderViewWorker(() =>
            {
                var device = CreateLiveGpuDevice(workerBackendKind);
                var actualBackendKind = ResolveDeviceBackendKind(device);
                if (actualBackendKind != workerBackendKind)
                {
                    device.Dispose();
                    throw new InvalidOperationException(
                        $"Created preview device backend {actualBackendKind} did not match expected {workerBackendKind}.");
                }
                return new ShaderPreviewRenderer.SceneRenderer(device);
            });
            host = new LiveSceneRenderingHost
            {
                CurrentSnapshot = snapshot,
                IsWalkModeActive = true,
                DirtyVersion = 1L
            };
            state = new Scene3DShaderViewSessionState
            {
                Worker = worker,
                WorkerBackendKind = ShaderPreviewRendererFactory.Default.PreferredBackend,
                WorkerCreatedWithSharedPresent = false,
                WorkerUsesVulkanZeroCopy = false,
                AssetSession = new Scene3DShaderAssetSession(host.AssetsManager, host.ResolveDiskPath),
                Snapshot = snapshot,
                EnvironmentLoadCompleted = true,
                HasRenderedUnifiedFrame = false,
                HasMoreToPrepare = false
            };

            var visibleScratch = new List<int>(512);
            var viewItemsScratch = new List<Scene3DShaderViewItem>(512);
            const int viewportW = 128;
            const int viewportH = 128;
            const float nearPlane = 0.2f;
            const float farPlane = 200f;

            Scene3DShaderViewRequest BuildLiveRequest()
            {
                walk.ComputeCameraPose(colliderIndex, filter, out var eye, out var target, out _);
                var view = NumericsMatrix4x4.CreateLookAt(eye, target, NumericsVector3.UnitY);
                var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, nearPlane, farPlane);
                var frustum = ViewFrustum.FromViewProjection(view * proj);

                visibleScratch.Clear();
                spatial.QuerySphere(eye, farPlane, visibleScratch);
                viewItemsScratch.Clear();
                for (int v = 0; v < visibleScratch.Count; v++)
                {
                    int idx = visibleScratch[v];
                    var item = items[idx];
                    if (frustum.IntersectsAabb(item.WorldMin, item.WorldMax))
                    {
                        float dist = NumericsVector3.Distance(eye, (item.WorldMin + item.WorldMax) * 0.5f);
                        viewItemsScratch.Add(new Scene3DShaderViewItem(item, item.WorldMatrix, dist, item.WorldMin, item.WorldMax));
                    }
                }

                return new Scene3DShaderViewRequest(
                    ViewRightHanded: view,
                    ProjectionOpenGl: proj,
                    EyeRightHanded: eye,
                    PixelWidth: viewportW,
                    PixelHeight: viewportH,
                    Snapshot: snapshot,
                    Items: viewItemsScratch.ToArray(),
                    IsInteractiveQuality: true,
                    NearPlane: nearPlane,
                    FarPlane: farPlane);
            }

            host.ViewRequestFactory = BuildLiveRequest;
            coordinator = new SceneRenderingCoordinator(state, host);

            coordinator.UpdateWalkCollisionEnvelope(walk.ComputeCollisionEnvelope(isActive: true));
            coordinator.Tick();
            host.DrainUiQueue();

            Assert.Same(worker, state.Worker);
            var prepToken = state.GetOrCreatePrepToken();
            var order = state.PreparationOrder = new(() => Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot));
            state.NextPrepItem = itemCount / 2;
            state.Preparing = true;

            for (int tick = 0; tick < 180; tick++)
            {
                float yawDelta = (tick / 15) % 2 == 0 ? 0.42f : -0.42f;
                float pitchDelta = MathF.Sin(tick * 0.2f) * 0.04f;
                walk.RotateLook(yawDelta, pitchDelta);
                walk.Step(colliderIndex, in idle, 1f / 60f, filter);
                walk.ComputeCameraPose(colliderIndex, filter, out _, out _, out _);

                coordinator.UpdateWalkCollisionEnvelope(walk.ComputeCollisionEnvelope(isActive: true));
                host.DirtyVersion++;
                coordinator.Tick();
                host.DrainUiQueue();

                Assert.False(prepToken.IsCancellationRequested);
                Assert.Equal(prepToken, state.GetOrCreatePrepToken());
                Assert.Same(order, state.PreparationOrder);
                Assert.Equal(itemCount / 2, state.NextPrepItem);
                Assert.Equal(0L, state.EvictionRevision);
                Assert.True(walk.FeetPosition.Y >= -0.2f, $"Avatar fell through floor at tick {tick}: y={walk.FeetPosition.Y}.");
            }

            Assert.Same(worker, state.Worker);
            coordinator.UpdateWalkCollisionEnvelope(default);
            foreach (float x in new[] { 5000f, -5000f, 0f })
            {
                var eye = new NumericsVector3(x, 2f, 0f);
                host.ViewRequestFactory = () => BuildLiveRequest() with
                {
                    EyeRightHanded = eye,
                    ViewRightHanded = NumericsMatrix4x4.CreateLookAt(eye, eye + NumericsVector3.UnitZ, NumericsVector3.UnitY)
                };
                host.DirtyVersion++;
                coordinator.Tick();
                host.DrainUiQueue();
                Assert.Same(order, state.PreparationOrder);
                Assert.Equal(itemCount / 2, state.NextPrepItem);
                Assert.Equal(prepToken, state.GetOrCreatePrepToken());
                Assert.False(prepToken.IsCancellationRequested);
                Assert.Equal(0L, state.EvictionRevision);
            }
            state.Preparing = false;
            host.ViewRequestFactory = BuildLiveRequest;
            coordinator.UpdateWalkCollisionEnvelope(walk.ComputeCollisionEnvelope(isActive: true));

            Assert.True(SpinWait.SpinUntil(() =>
            {
                host.DrainUiQueue();
                return !worker.IsRenderBusy;
            }, TimeSpan.FromSeconds(5)));
            host.DrainUiQueue();
            await worker.InvokeAsync(static _ => 0).WaitAsync(TimeSpan.FromSeconds(5));
            host.DrainUiQueue();

            var evictableTex = CreateQuadrantRgba8Texture(size: 4) with
            {
                AssetCacheKey = "urp:coord-evict-31",
                Filter = 2,
                Wrap = 0,
                WrapV = 0,
                WrapW = 0,
                Anisotropy = 8,
                MipBias = 0f,
                Srgb = true
            };
            var renderCam = new FreeFlyCameraState
            {
                Position = new NumericsVector3(0f, 0f, 5.5f),
                PitchRadians = 0f,
                YawRadians = MathF.PI,
                NearPlane = 0.2f,
                FarPlane = 50f
            };
            var (renderView, renderProj, renderEye) = ShaderPreviewRenderer.ConvertSceneCamera(
                renderCam.ComputeViewMatrix(),
                renderCam.ComputeProjectionMatrix(1f),
                renderCam.Position);
            var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
            var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 1.5f, 0f, true);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, renderEye);
            var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
            var keptWorld = NumericsMatrix4x4.CreateScale(0.9f, 0.9f, 1f) * NumericsMatrix4x4.CreateTranslation(-1.4f, 0f, 0f);
            var distantWorld = NumericsMatrix4x4.CreateScale(0.9f, 0.9f, 1f) * NumericsMatrix4x4.CreateTranslation(1.4f, 0f, 0f);
            var nearOnlyDraws = new Scene3DShaderDraw[distantMeshIndex];
            for (int m = 0; m < distantMeshIndex; m++)
            {
                nearOnlyDraws[m] = new(m, MaterialKey: keptMaterialKey, MeshKey: m, WorldUnity: keptWorld, ViewDepth: 5.5f, IsFallbackPbr: false);
            }
            var bothDraws = new Scene3DShaderDraw[distantMeshIndex + 1];
            Array.Copy(nearOnlyDraws, bothDraws, distantMeshIndex);
            bothDraws[distantMeshIndex] = new(distantMeshIndex, MaterialKey: distantMaterialKey, MeshKey: distantMeshIndex, WorldUnity: distantWorld, ViewDepth: 5.5f, IsFallbackPbr: false);

            int rightDiff = await worker.InvokeAsync(r =>
            {
                r.AddMaterial(keptMaterialKey, BuildUrpUnlitColorMaterial("Synthetic/CoordKeptGreen", new NumericsVector4(0.1f, 0.85f, 0.2f, 1f)));
                r.AddMaterial(distantMaterialKey, BuildUrpTexturedUnlitMaterial("Synthetic/CoordEvictableUrp", evictableTex));
                for (int m = 0; m < distantMeshIndex; m++)
                {
                    AddUnitQuadMesh(r, m);
                }
                AddUnitQuadMesh(r, distantMeshIndex);

                var empty = r.Render([], renderView, renderProj, renderEye, viewportW, viewportH, 0f, CancellationToken.None, renderOptions, lighting, renderCam.NearPlane, renderCam.FarPlane);
                var baseline = r.Render(bothDraws, renderView, renderProj, renderEye, viewportW, viewportH, 0f, CancellationToken.None, renderOptions, lighting, renderCam.NearPlane, renderCam.FarPlane);
                int diff = CountDiffPixelsInRightHalf(baseline.RgbaPixels, empty.RgbaPixels, viewportW);

                r.UpdateMeshResidencySignal(distantMeshIndex, new GpuResidencySignals(IsCurrentlyVisible: false, IsUsedBySelectedObject: false, ActiveOperationCount: 0, CameraDistanceSq: 4_000_000f));
                r.Render(nearOnlyDraws, renderView, renderProj, renderEye, viewportW, viewportH, 0f, CancellationToken.None, renderOptions, lighting, renderCam.NearPlane, renderCam.FarPlane);
                return diff;
            });
            Assert.True(rightDiff > 100, $"Expected baseline distant URP material to render, got {rightDiff} pixels.");

            state.MaterialStates[keptMaterialKey] = Scene3DShaderAssetState.Ready;
            state.MaterialStates[distantMaterialKey] = Scene3DShaderAssetState.Ready;
            state.AnimatedMaterials.Add(distantMaterialKey);
            state.MaterialsRequiringFullMesh.Add(distantMaterialKey);
            state.MeshTiers[keptMeshKey] = Scene3DShaderMeshTier.FullReady;
            state.MeshTiers[distantMeshIndex] = Scene3DShaderMeshTier.FullReady;
            state.DrawStateDirty = true;
            state.HasMoreToPrepare = false;
            state.NeedsFrameRefresh = false;
            state.AssetsChanged = false;
            state.LastCapturedDirtyVersion = host.DirtyVersion;

            long evictionRevBefore = state.EvictionRevision;
            int ensureLoopCountBefore = Volatile.Read(ref host.EnsureFrameLoopRunningCount);

            state.HasRenderedUnifiedFrame = true;
            coordinator.TriggerDistantResourceEviction(BuildLiveRequest(), targetBytesToFree: 0L);

            var evictionSw = Stopwatch.StartNew();
            while (evictionSw.Elapsed < TimeSpan.FromSeconds(5))
            {
                host.DrainUiQueue();
                bool completed = Volatile.Read(ref host.EnsureFrameLoopRunningCount) > ensureLoopCountBefore
                    && !state.MaterialStates.ContainsKey(distantMaterialKey)
                    && !state.MeshTiers.ContainsKey(distantMeshIndex)
                    && state.HasMoreToPrepare
                    && state.NeedsFrameRefresh
                    && state.EvictionRevision > evictionRevBefore;
                if (completed)
                {
                    break;
                }
                await Task.Delay(20);
            }
            host.DrainUiQueue();

            Assert.True(state.MaterialStates.ContainsKey(keptMaterialKey));
            Assert.True(state.MeshTiers.ContainsKey(keptMeshKey));
            Assert.False(state.MaterialStates.ContainsKey(distantMaterialKey));
            Assert.False(state.MeshTiers.ContainsKey(distantMeshIndex));
            Assert.DoesNotContain(distantMaterialKey, state.AnimatedMaterials);
            Assert.DoesNotContain(distantMaterialKey, state.MaterialsRequiringFullMesh);
            Assert.True(state.HasMoreToPrepare);
            Assert.True(state.NeedsFrameRefresh);
            Assert.True(state.EvictionRevision > 0L);
            Assert.True(state.EvictionRevision > evictionRevBefore);
            Assert.True(Volatile.Read(ref host.EnsureFrameLoopRunningCount) > 0);
            Assert.True(Volatile.Read(ref host.EnsureFrameLoopRunningCount) > ensureLoopCountBefore);

            Assert.True(SpinWait.SpinUntil(() =>
            {
                host.DrainUiQueue();
                return !worker.IsRenderBusy;
            }, TimeSpan.FromSeconds(5)));
            host.DrainUiQueue();

            host.IsWalkModeActive = false;
            state.HasMoreToPrepare = false;
            state.Preparing = false;
            state.NeedsFrameRefresh = false;
            state.AssetsChanged = false;
            state.HasUnconvergedTemporalState = false;
            state.DeferredPresentRetry = false;
            state.PendingTransitionSnapshot = null;
            state.UrgentFullMeshUpgrades.Clear();
            state.LastCapturedDirtyVersion = host.DirtyVersion;

            Volatile.Write(ref state.ActivePresentToken, 123L);
            int presentDelay = coordinator.GetNextFrameLoopDelayMs();
            Assert.InRange(presentDelay, 1, 16);

            var watchdogSw = Stopwatch.StartNew();
            while (watchdogSw.Elapsed < TimeSpan.FromSeconds(4) && Volatile.Read(ref state.ActivePresentToken) != 0L)
            {
                _ = coordinator.GetNextFrameLoopDelayMs();
                host.DrainUiQueue();
                await Task.Delay(50);
            }
            host.DrainUiQueue();

            Assert.Equal(0L, Volatile.Read(ref state.ActivePresentToken));
            Assert.True(state.NeedsFrameRefresh);
            Assert.Equal(0, coordinator.GetNextFrameLoopDelayMs());

            bodySucceeded = true;
        }
        finally
        {
            try
            {
                try
                {
                    if (coordinator != null)
                    {
                        coordinator.Stop(synchronousDispose: true);
                    }
                    else
                    {
                        worker?.Dispose();
                    }

                    if (worker != null)
                    {
                        await worker.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
                finally
                {
                    if (coordinator != null)
                    {
                        coordinator.Dispose();
                    }
                    else
                    {
                        state?.Dispose();
                    }
                    host?.Dispose();
                }
            }
            finally
            {
                Logger.Default = prevLogger;
            }
        }

        if (bodySucceeded)
        {
            AssertNoSkippedOrInvalidSamplerWarnings(capturedWarnings, "SceneRenderingCoordinator");
        }
    }

    [Fact]
    public void RealUnityFixtures_LoadIntoScene3DStreamingPipeline_AndSurviveWalkAndSpatialQueries()
    {
        string fixturesRoot = Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests", "Fixtures", "Unity");
        string fixture2022Path = Path.Combine(fixturesRoot, "2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture");
        string streamBundlePath = Path.Combine(fixturesRoot, "6000.5", "mesh-streaming", "stream.bundle");
        string sailBundlePath = Path.Combine(fixturesRoot, "6000.5", "animated-mesh", "sail.bundle");

        Assert.True(File.Exists(fixture2022Path), $"Missing fixture: {fixture2022Path}");
        Assert.True(File.Exists(streamBundlePath), $"Missing fixture: {streamBundlePath}");
        Assert.True(File.Exists(sailBundlePath), $"Missing fixture: {sailBundlePath}");

        using var amFixture = new AssetsManager();
        amFixture.LoadFiles(fixture2022Path);
        var fixtureObjects = amFixture.assetsFileList.SelectMany(static f => f.Objects).ToList();
        Assert.NotEmpty(fixtureObjects.OfType<GameObject>());
        Assert.NotEmpty(fixtureObjects.OfType<Mesh>());
        Assert.NotEmpty(fixtureObjects.OfType<Material>());

        var fixtureSnapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(amFixture.assetsFileList, "Fixture2022_3");
        Assert.NotEmpty(fixtureSnapshot.Items);
        Assert.NotEmpty(fixtureSnapshot.UniqueMeshes);
        Assert.True(
            fixtureSnapshot.BoundsMax.X > fixtureSnapshot.BoundsMin.X
            || fixtureSnapshot.BoundsMax.Y > fixtureSnapshot.BoundsMin.Y
            || fixtureSnapshot.BoundsMax.Z > fixtureSnapshot.BoundsMin.Z);

        using var amStream = new AssetsManager();
        amStream.LoadFiles(streamBundlePath);
        var streamMeshes = amStream.assetsFileList.SelectMany(static f => f.Objects).OfType<Mesh>().ToList();
        Assert.True(streamMeshes.Count >= 3);
        foreach (var mesh in streamMeshes)
        {
            var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh);
            Assert.True(payload.IsValid, $"Expected valid geometry payload for streamed mesh '{mesh.m_Name}'.");
            Assert.True(payload.InterleavedPosNormUv.Length > 0);
            Assert.True(payload.Indices.Length >= 3);
        }

        using var amSail = new AssetsManager();
        amSail.LoadFiles(sailBundlePath);
        var sailObjects = amSail.assetsFileList.SelectMany(static f => f.Objects).ToList();
        Assert.NotEmpty(sailObjects.OfType<GameObject>());
        Assert.NotEmpty(sailObjects.OfType<Mesh>());
        Assert.NotEmpty(sailObjects.OfType<Material>());

        var sailSnapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(amSail.assetsFileList, "Sail6000_5");
        Assert.NotEmpty(sailSnapshot.Items);
        Assert.NotEmpty(sailSnapshot.UniqueMeshes);
        Assert.True(
            sailSnapshot.BoundsMax.X > sailSnapshot.BoundsMin.X
            || sailSnapshot.BoundsMax.Y > sailSnapshot.BoundsMin.Y
            || sailSnapshot.BoundsMax.Z > sailSnapshot.BoundsMin.Z);

        AssertSnapshotSpatialPipelineAndBoundsRoundtrip(fixtureSnapshot, "fixture-2022-3");
        AssertSnapshotSpatialPipelineAndBoundsRoundtrip(sailSnapshot, "sail-6000-5");

        Scene3DRepresentationGuard.EnsureExportable(Scene3DRepresentationKind.FullQuality, "real-fixture-export");
        Assert.Throws<InvalidOperationException>(() => Scene3DRepresentationGuard.EnsureExportable(Scene3DRepresentationKind.CoarseLod, "real-fixture-export"));
        Assert.Throws<InvalidOperationException>(() => Scene3DRepresentationGuard.EnsureExportable(Scene3DRepresentationKind.SimplifiedProxy, "real-fixture-export"));
        Assert.Throws<InvalidOperationException>(() => Scene3DRepresentationGuard.EnsureExportable(Scene3DRepresentationKind.BoundsPlaceholder, "real-fixture-export"));
        Assert.Throws<InvalidOperationException>(() => Scene3DRepresentationGuard.EnsureExportable(Scene3DRepresentationKind.ReducedMipTexture, "real-fixture-export"));
    }

    private static void AssertSnapshotSpatialPipelineAndBoundsRoundtrip(Scene3DPreviewSnapshot snapshot, string label)
    {
        var validItems = new List<Scene3DRenderItem>(snapshot.Items.Count);
        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            if (float.IsFinite(item.WorldMin.X) && float.IsFinite(item.WorldMin.Y) && float.IsFinite(item.WorldMin.Z)
                && float.IsFinite(item.WorldMax.X) && float.IsFinite(item.WorldMax.Y) && float.IsFinite(item.WorldMax.Z)
                && item.WorldMax.X >= item.WorldMin.X
                && item.WorldMax.Y >= item.WorldMin.Y
                && item.WorldMax.Z >= item.WorldMin.Z)
            {
                validItems.Add(item);
            }
        }
        Assert.NotEmpty(validItems);

        int count = validItems.Count;
        var mins = new NumericsVector3[count];
        var maxs = new NumericsVector3[count];
        var minX = new float[count];
        var minY = new float[count];
        var minZ = new float[count];
        var maxX = new float[count];
        var maxY = new float[count];
        var maxZ = new float[count];
        var flags = new uint[count];
        var origIndices = new int[count];

        var aggMin = new NumericsVector3(float.PositiveInfinity);
        var aggMax = new NumericsVector3(float.NegativeInfinity);
        for (int i = 0; i < count; i++)
        {
            var mn = validItems[i].WorldMin;
            var mx = validItems[i].WorldMax;
            mins[i] = mn;
            maxs[i] = mx;
            minX[i] = mn.X;
            minY[i] = mn.Y;
            minZ[i] = mn.Z;
            maxX[i] = mx.X;
            maxY[i] = mx.Y;
            maxZ[i] = mx.Z;
            flags[i] = Scene3DCullingAccelerator.FlagIsActive | Scene3DCullingAccelerator.FlagHasMesh;
            origIndices[i] = i;
            aggMin = NumericsVector3.Min(aggMin, mn);
            aggMax = NumericsVector3.Max(aggMax, mx);
        }

        var spatial = new Scene3DSpatialIndex(TestRegionSize);
        spatial.Build(mins, maxs);
        var lbvh = Scene3DFlatLbvh.BuildFromSoA(count, minX, minY, minZ, maxX, maxY, maxZ, flags, origIndices);

        var center = (aggMin + aggMax) * 0.5f;
        float radius = MathF.Max(1f, NumericsVector3.Distance(aggMin, aggMax) * 0.6f);
        var expectedSphere = BruteForceSphere(mins, maxs, center, radius);
        var spatialSphere = new List<int>(count);
        var lbvhSphere = new List<int>(count);
        spatial.QuerySphere(center, radius, spatialSphere);
        lbvh.QuerySphere(center, radius, lbvhSphere, shadowCastersOnly: false);
        AssertExactUniqueSet(expectedSphere, spatialSphere);
        AssertExactUniqueSet(expectedSphere, lbvhSphere);

        var qMin = aggMin - new NumericsVector3(1f);
        var qMax = aggMax + new NumericsVector3(1f);
        var expectedBox = BruteForceBox(mins, maxs, qMin, qMax);
        var spatialBox = new List<int>(count);
        var lbvhBox = new List<int>(count);
        spatial.QueryBox(qMin, qMax, spatialBox);
        lbvh.QueryOrthoBox(
            NumericsVector3.UnitX, NumericsVector3.UnitY, NumericsVector3.UnitZ,
            qMin.X, qMax.X, qMin.Y, qMax.Y, qMin.Z, qMax.Z,
            lbvhBox, out _, shadowCastersOnly: false);
        AssertExactUniqueSet(expectedBox, spatialBox);
        AssertExactUniqueSet(expectedBox, lbvhBox);

        var subCenter = validItems[0].WorldMin;
        var item0Extent = validItems[0].WorldMax - validItems[0].WorldMin;
        float subRadius = MathF.Max(0.25f, MathF.Min(1f, item0Extent.Length() * 0.25f));
        var expectedSubSphere = BruteForceSphere(mins, maxs, subCenter, subRadius);
        Assert.Contains(0, expectedSubSphere);
        var spatialSubSphere = new List<int>(count);
        var lbvhSubSphere = new List<int>(count);
        spatial.QuerySphere(subCenter, subRadius, spatialSubSphere);
        lbvh.QuerySphere(subCenter, subRadius, lbvhSubSphere, shadowCastersOnly: false);
        AssertExactUniqueSet(expectedSubSphere, spatialSubSphere);
        AssertExactUniqueSet(expectedSubSphere, lbvhSubSphere);

        var subHalf = new NumericsVector3(subRadius);
        var subMin = subCenter - subHalf;
        var subMax = subCenter + subHalf;
        var expectedSubBox = BruteForceBox(mins, maxs, subMin, subMax);
        Assert.Contains(0, expectedSubBox);
        var spatialSubBox = new List<int>(count);
        var lbvhSubBox = new List<int>(count);
        spatial.QueryBox(subMin, subMax, spatialSubBox);
        lbvh.QueryOrthoBox(
            NumericsVector3.UnitX, NumericsVector3.UnitY, NumericsVector3.UnitZ,
            subMin.X, subMax.X, subMin.Y, subMax.Y, subMin.Z, subMax.Z,
            lbvhSubBox, out _, shadowCastersOnly: false);
        AssertExactUniqueSet(expectedSubBox, spatialSubBox);
        AssertExactUniqueSet(expectedSubBox, lbvhSubBox);

        using var colliderIndex = Scene3DColliderIndex.BuildFromSnapshot(snapshot, includeVisualMeshFallbackWhenNoColliders: true);
        Assert.True(colliderIndex.HasAnyColliders, $"Expected colliders or visual mesh fallback colliders for {label}.");

        var walk = new Scene3DWalkController { IsThirdPerson = true };
        walk.Teleport(new NumericsVector3(center.X, aggMax.Y + 2f, center.Z));
        var idle = new WalkInputState(0f, 0f);
        for (int i = 0; i < 30; i++)
        {
            walk.Step(colliderIndex, in idle, 1f / 60f, ColliderQueryFilter.SolidWalkDefault);
            Assert.True(float.IsFinite(walk.FeetPosition.X) && float.IsFinite(walk.FeetPosition.Y) && float.IsFinite(walk.FeetPosition.Z));
        }

        using var temp = new ScopedTempDir($"bounds-{label}");
        string projectDir = Directory.CreateDirectory(Path.Combine(temp.Root, "Project")).FullName;
        File.WriteAllBytes(Path.Combine(projectDir, $"{label}.assets"), new byte[32]);

        using var cache = new SQLiteProjectIndexCache(Path.Combine(temp.Root, "Cache"));
        var scan = ProjectScanner.ScanFolder(projectDir);
        string signature = cache.GetFolderSignature(scan);
        Assert.True(cache.SaveIndexCache(projectDir, signature, scan, "6000.5.10f1", [], preserveSemanticRelations: false));

        var records = new List<SpatialBoundItemRecord>(count);
        for (int i = 0; i < count; i++)
        {
            var item = validItems[i];
            var mn = item.WorldMin;
            var mx = item.WorldMax;
            float maxExtent = MathF.Max(mx.X - mn.X, MathF.Max(mx.Y - mn.Y, mx.Z - mn.Z));
            bool isOutlier = maxExtent > TestRegionSize;
            var itemCenter = (mn + mx) * 0.5f;
            int rx = isOutlier ? 0 : (int)MathF.Floor(itemCenter.X / TestRegionSize);
            int rz = isOutlier ? 0 : (int)MathF.Floor(itemCenter.Z / TestRegionSize);
            records.Add(new SpatialBoundItemRecord(
                RegionX: rx,
                RegionZ: rz,
                IsOutlier: isOutlier,
                ItemIndex: item.Index,
                GameObjectPathId: item.GameObjectPathId,
                MeshKey: item.MeshIndex,
                MaterialKey: item.TextureIndex,
                Min: new AssetStudio.Vector3(mn.X, mn.Y, mn.Z),
                Max: new AssetStudio.Vector3(mx.X, mx.Y, mx.Z),
                LodMask: 1u,
                Flags: item.IsCollider ? Scene3DSpatialBoundsStore.FlagIsCollider : 0u));
        }

        string sceneKey = $"scene:{label}";
        Assert.True(Scene3DSpatialBoundsStore.WriteSceneSpatialBounds(
            cache, projectDir, signature, sceneKey, records, replaceExisting: true,
            itemByteEstimator: static _ => 128L));

        var summaries = new List<SpatialRegionSummary>();
        Scene3DSpatialBoundsStore.ReadRegionSummaries(cache, projectDir, signature, sceneKey, summaries, includeOutliers: true);
        Assert.Equal(count, summaries.Sum(static s => s.ItemCount));

        var regionKeys = summaries.Where(static s => !s.IsOutlier).Select(static s => (s.RegionX, s.RegionZ)).Distinct().ToList();
        var streamed = new List<SpatialBoundItemRecord>(count);
        int streamedCount = Scene3DSpatialBoundsStore.StreamRegionItems(
            cache, projectDir, signature, sceneKey, regionKeys, streamed.Add, includeOutliers: true);
        Assert.Equal(count, streamedCount);
        Assert.Equal(count, streamed.Count);
    }

    private static void AssertNoSkippedOrInvalidSamplerWarnings(ConcurrentQueue<string> warnings, string context)
    {
        var offending = warnings
            .Where(static w =>
                w.Contains("was skipped", StringComparison.OrdinalIgnoreCase)
                || w.Contains("Invalid sampler", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.True(offending.Length == 0, $"Unexpected warning(s) in {context}: {string.Join(" | ", offending)}");
    }

    private sealed class CapturingWarningLogger(ConcurrentQueue<string> messages) : ILogger
    {
        public void Log(LoggerEvent loggerEvent, string message)
        {
            if (loggerEvent is LoggerEvent.Warning or LoggerEvent.Error)
            {
                messages.Enqueue(message);
            }
        }
    }

    private sealed class LiveSceneRenderingHost : SynchronizationContext, ISceneRenderingHost, IDisposable
    {
        private readonly Channel<Action> _uiQueue = Channel.CreateUnbounded<Action>();
        public Dictionary<string, string> BundlePaths { get; } = new(StringComparer.OrdinalIgnoreCase);

        public object UiSync { get; } = new();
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
        public bool EnableShadows { get; set; }
        public bool EnableSkybox { get; set; }
        public bool EnableSceneFog { get; set; }
        public bool IsWalkModeActive { get; set; }
        public bool IsAssetStreamingActive { get; set; }
        public bool IsMeshStreamingActive { get; set; }
        public bool NativeScenePresentationActive { get; set; }
        public bool IsGpuPreviewHostVisible { get; set; }
        public Scene3DPreviewSnapshot? CurrentSnapshot { get; set; }
        public AssetsManager AssetsManager { get; } = new();
        public OpenGlOffscreenContext.Viewport? SharedOpenGlViewport { get; set; }
        public bool SupportsZeroCopyD3D11Interop => false;
        public long? PreferredD3D11AdapterLuid => null;
        public long DirtyVersion { get; set; }
        public int EnsureFrameLoopRunningCount;
        public Func<Scene3DShaderViewRequest?>? ViewRequestFactory { get; set; }

        public Scene3DDisplayMode GetActiveDisplayMode() => Scene3DDisplayMode.LitPbr;
        public bool IsCompositeAllowed(Scene3DDisplayMode mode) => true;
        public long GetDirtyVersion() => DirtyVersion;
        public (int Width, int Height) GetPendingTargetPixelSize() => (128, 128);
        public Scene3DShaderViewRequest? CaptureViewRequest() => ViewRequestFactory?.Invoke();
        public bool ShouldRetainCpuOccluderMeshes() => false;
        public bool IsRequestedVulkanSize(VulkanZeroCopyFramePacket packet) => false;
        public bool IsProjectScanComplete() => true;
        public string? ResolveDiskPath(string serializedFileName) => BundlePaths.GetValueOrDefault(serializedFileName);
        public void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal)
        {
            ArgumentNullException.ThrowIfNull(action);
            _uiQueue.Writer.TryWrite(action);
        }

        public override void Post(SendOrPostCallback callback, object? state) => PostToUi(() => callback(state));

        public void RunOnUi(Action action)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { action(); }
            finally { SetSynchronizationContext(previous); }
        }

        public async Task DispatchNextUiActionAsync() => RunOnUi(await _uiQueue.Reader.ReadAsync());

        public int DrainUiQueue()
        {
            int executed = 0;
            while (_uiQueue.Reader.TryRead(out var action))
            {
                action();
                executed++;
            }
            return executed;
        }
        public void StartFrameLoop() { }
        public void EnsureFrameLoopRunning() => Interlocked.Increment(ref EnsureFrameLoopRunningCount);
        public void StopFrameLoop() { }
        public void SetShaderFrame(Scene3DShaderFrame? frame, NumericsMatrix4x4? renderedViewProj = null)
            => frame?.OpenGlPresentPacket?.Release();
        public void SetOverlayHostVisible(bool visible) { }
        public void SyncOverlayHostVisibility(bool allowOverlay, bool invalidate = true) { }
        public void ClearVulkanZeroCopyCallbacks() { }
        public void SetGpuHiZActive(bool active) { }
        public void NotifyShaderOptionsChanged() { }
        public void RequestDeferredGlFallbackSyncIfNeeded() { }
        public void SuspendForHiddenTab() { }
        public void ResumeAfterHiddenTab() { }
        public void SetSceneShaderOccluders(Scene3DPreviewSnapshot snapshot, (int MeshIndex, Scene3DOccluderMesh Occluder)[] occluders) { }
        public void SetShaderViewStatusText(string text) { }
        public bool CanPreInitializeGpuSurface(ShaderPreviewBackendKind backend) => false;
        public bool IsGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend) => false;
        public long? GetGpuSurfaceAdapterLuid(ShaderPreviewBackendKind backend) => null;
        public Task<bool> TryPrepareGpuSurfaceAsync(ShaderPreviewBackendKind backend) => Task.FromResult(false);
        public void InvalidatePendingSurfacePresents() { }
        public Task ResetGpuSurfaceImportsAsync() => Task.CompletedTask;
        public Task ResetGpuSurfaceAsync() => Task.CompletedTask;
        public Task PresentD3D11FrameAsync(Scene3DShaderFrame frame, long? rendererAdapterLuid, int generation, long presentSeq) => Task.CompletedTask;
        public Task PresentVulkanFrameAsync(VulkanZeroCopyFramePacket packet, Scene3DShaderViewWorker worker, int generation, long presentSeq)
            => worker.DiscardVulkanPresentFrameAsync(packet);
        public void StreamTexturesForFallbackEdits(Scene3DPreviewSnapshot snapshot, Func<bool> shouldCancel, Func<int, bool> textureIndexFilter, Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>> onTextureBatch, Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>> onHighPrecisionTextureBatch, CancellationToken cancellationToken) { }
        public void Dispose() => AssetsManager.Dispose();
    }

    private static ShaderPreviewBackendKind ResolveLiveGpuBackendKind()
    {
        if (ShaderPreviewRendererFactory.Default.PreferredBackend is { } preferred
            && preferred is ShaderPreviewBackendKind.Direct3D11
                or ShaderPreviewBackendKind.Vulkan
                or ShaderPreviewBackendKind.OpenGL)
        {
            return preferred;
        }
        if (D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return ShaderPreviewBackendKind.Direct3D11;
        }
        if (VulkanPreviewDevice.IsAvailable(out _, forceSoftware: false))
        {
            return ShaderPreviewBackendKind.Vulkan;
        }
        return ShaderPreviewBackendKind.OpenGL;
    }

    private static IShaderPreviewDevice CreateLiveGpuDevice(ShaderPreviewBackendKind backendKind) => backendKind switch
    {
        ShaderPreviewBackendKind.Direct3D11 => new D3D11PreviewDevice(),
        ShaderPreviewBackendKind.Vulkan => new VulkanPreviewDevice(),
        ShaderPreviewBackendKind.OpenGL => new OpenGlPreviewDevice(),
        _ => throw new NotSupportedException($"Unsupported preview backend: {backendKind}.")
    };

    private static IShaderPreviewDevice CreateLiveGpuDevice() =>
        CreateLiveGpuDevice(ResolveLiveGpuBackendKind());

    private static ShaderPreviewBackendKind ResolveDeviceBackendKind(IShaderPreviewDevice device) => device switch
    {
        D3D11PreviewDevice => ShaderPreviewBackendKind.Direct3D11,
        VulkanPreviewDevice => ShaderPreviewBackendKind.Vulkan,
        OpenGlPreviewDevice => ShaderPreviewBackendKind.OpenGL,
        _ => throw new NotSupportedException($"Unsupported preview device type: {device.GetType().Name}.")
    };

    private static ShaderPreviewScene BuildUrpUnlitColorMaterial(string name, NumericsVector4 color)
    {
        var vsStage = MinimalDxbc.BuildWorldTransformVsStage();
        var psStage = new ShaderPreviewStage(MinimalDxbc.BuildSolidColorPs(color), [], []);
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var pass = new LegacyShaderPreviewPass(name, "Main", "UniversalForward", [], state, vsStage, psStage);
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));
        return new ShaderPreviewScene(
            name, ShaderPreviewGeometry.Plane, IsAnimated: false, [draw],
            AmbientLinear: new NumericsVector3(0.2f, 0.2f, 0.2f),
            Lights: [], Values: new Dictionary<string, NumericsVector4>(),
            Textures: new Dictionary<string, ShaderPreviewTexture>(),
            UnusedMaterialKeywords: [], BuiltInLightingPass.None, ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance
        };
    }

    private static ShaderPreviewScene BuildUrpTexturedUnlitMaterial(string name, ShaderPreviewTexture texture)
    {
        var vsStage = MinimalDxbc.BuildWorldTransformUvVsStage();
        var psStage = new ShaderPreviewStage(
            MinimalDxbc.BuildSampledTexturePs(),
            [],
            [new ShaderPreviewTextureBinding("_BaseMap", Slot: 0, SamplerSlot: 0, ShaderPreviewTextureDimension.Texture2D)]);
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var pass = new LegacyShaderPreviewPass(name, "Main", "UniversalForward", [], state, vsStage, psStage);
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(new NumericsVector3(0f, 0f, -1f), NumericsVector3.One));
        return new ShaderPreviewScene(
            name, ShaderPreviewGeometry.Plane, IsAnimated: false, [draw],
            AmbientLinear: new NumericsVector3(0.2f, 0.2f, 0.2f),
            Lights: [], Values: new Dictionary<string, NumericsVector4>(),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal) { ["_BaseMap"] = texture },
            UnusedMaterialKeywords: [], BuiltInLightingPass.None, ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance
        };
    }

    private static int CountDiffPixelsInRightHalf(byte[] frame, byte[] background, int size)
    {
        int count = 0;
        int halfX = size / 2;
        for (int y = 0; y < size; y++)
        {
            for (int x = halfX; x < size; x++)
            {
                int o = (y * size + x) * 4;
                if (frame[o] != background[o]
                    || frame[o + 1] != background[o + 1]
                    || frame[o + 2] != background[o + 2]
                    || frame[o + 3] != background[o + 3])
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static void AddUnitQuadMesh(ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-1f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        renderer.AddMesh(meshKey, vertices, indices);
    }

    private static ShaderPreviewTexture CreateSolidRgba8Texture(byte r, byte g, byte b, byte a, int size)
    {
        var pixels = new byte[size * size * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = a;
        }
        return new ShaderPreviewTexture(
            Width: size, Height: size, MipCount: 1,
            Format: PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4, BlockCompressed: false,
            Pixels: pixels, Filter: 2, Wrap: 0, Anisotropy: 1, MipBias: 0f, Srgb: true);
    }

    private static ShaderPreviewTexture CreateQuadrantRgba8Texture(int size)
    {
        var pixels = new byte[size * size * 4];
        int half = size / 2;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int o = (y * size + x) * 4;
                if (y < half && x < half)
                {
                    pixels[o] = 240; pixels[o + 1] = 40; pixels[o + 2] = 40; pixels[o + 3] = 255;
                }
                else if (y < half)
                {
                    pixels[o] = 40; pixels[o + 1] = 240; pixels[o + 2] = 220; pixels[o + 3] = 255;
                }
                else if (x < half)
                {
                    pixels[o] = 250; pixels[o + 1] = 230; pixels[o + 2] = 40; pixels[o + 3] = 255;
                }
                else
                {
                    pixels[o] = 40; pixels[o + 1] = 80; pixels[o + 2] = 250; pixels[o + 3] = 255;
                }
            }
        }
        return new ShaderPreviewTexture(
            Width: size, Height: size, MipCount: 1,
            Format: PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4, BlockCompressed: false,
            Pixels: pixels, Filter: 2, Wrap: 0, Anisotropy: 1, MipBias: 0f, Srgb: true);
    }

    private static string WriteSyntheticAssetsFile(string directory, string fileName, long pathId, string assetName)
    {
        byte[] bytes = SyntheticSerializedFile.BuildTextAssets([(pathId, assetName, assetName)], out _);
        string fullPath = Path.Combine(directory, fileName);
        File.WriteAllBytes(fullPath, bytes);
        return fullPath;
    }

    private static HashSet<int> BruteForceSphere(NumericsVector3[] mins, NumericsVector3[] maxs, NumericsVector3 center, float radius)
    {
        float rSq = radius * radius;
        var hits = new HashSet<int>();
        for (int i = 0; i < mins.Length; i++)
        {
            var mn = mins[i];
            var mx = maxs[i];
            float dx = center.X < mn.X ? mn.X - center.X : (center.X > mx.X ? center.X - mx.X : 0f);
            float dy = center.Y < mn.Y ? mn.Y - center.Y : (center.Y > mx.Y ? center.Y - mx.Y : 0f);
            float dz = center.Z < mn.Z ? mn.Z - center.Z : (center.Z > mx.Z ? center.Z - mx.Z : 0f);
            if (dx * dx + dy * dy + dz * dz <= rSq)
            {
                hits.Add(i);
            }
        }
        return hits;
    }

    private static HashSet<int> BruteForceBox(NumericsVector3[] mins, NumericsVector3[] maxs, NumericsVector3 qMin, NumericsVector3 qMax)
    {
        var hits = new HashSet<int>();
        for (int i = 0; i < mins.Length; i++)
        {
            var mn = mins[i];
            var mx = maxs[i];
            if (mx.X >= qMin.X && mn.X <= qMax.X
                && mx.Y >= qMin.Y && mn.Y <= qMax.Y
                && mx.Z >= qMin.Z && mn.Z <= qMax.Z)
            {
                hits.Add(i);
            }
        }
        return hits;
    }

    private static HashSet<int> BruteForceSweptEnvelope(
        NumericsVector3[] mins,
        NumericsVector3[] maxs,
        NumericsVector3 origin,
        NumericsVector3 velocity,
        float lookAheadSeconds,
        float baseRadius,
        float verticalPad)
    {
        var end = origin + velocity * lookAheadSeconds;
        float qMinY = MathF.Min(origin.Y, end.Y) - verticalPad;
        float qMaxY = MathF.Max(origin.Y, end.Y) + verticalPad;
        float rSq = baseRadius * baseRadius;

        var hits = new HashSet<int>();
        for (int i = 0; i < mins.Length; i++)
        {
            var mn = mins[i];
            var mx = maxs[i];
            if (mx.Y < qMinY || mn.Y > qMaxY)
            {
                continue;
            }
            if (Segment2DIntersectsRect2DExpanded(origin.X, origin.Z, end.X, end.Z, mn.X, mn.Z, mx.X, mx.Z, rSq))
            {
                hits.Add(i);
            }
        }
        return hits;
    }

    private static bool Segment2DIntersectsRect2DExpanded(
        float ax, float az, float bx, float bz,
        float rMinX, float rMinZ, float rMaxX, float rMaxZ,
        float radiusSq)
    {
        if (Segment2DIntersectsRect2D(ax, az, bx, bz, rMinX, rMinZ, rMaxX, rMaxZ))
        {
            return true;
        }

        double rSqD = radiusSq;
        if (PointToRect2DDistanceSq(ax, az, rMinX, rMinZ, rMaxX, rMaxZ) <= rSqD
            || PointToRect2DDistanceSq(bx, bz, rMinX, rMinZ, rMaxX, rMaxZ) <= rSqD)
        {
            return true;
        }

        double dx = (double)bx - ax;
        double dz = (double)bz - az;
        double lenSq = dx * dx + dz * dz;
        if (lenSq <= 1e-18 || !double.IsFinite(lenSq))
        {
            return false;
        }

        return PointToSegment2DDistanceSq(rMinX, rMinZ, ax, az, dx, dz, lenSq) <= rSqD
            || PointToSegment2DDistanceSq(rMaxX, rMinZ, ax, az, dx, dz, lenSq) <= rSqD
            || PointToSegment2DDistanceSq(rMinX, rMaxZ, ax, az, dx, dz, lenSq) <= rSqD
            || PointToSegment2DDistanceSq(rMaxX, rMaxZ, ax, az, dx, dz, lenSq) <= rSqD;
    }

    private static bool Segment2DIntersectsRect2D(float ax, float az, float bx, float bz, float rMinX, float rMinZ, float rMaxX, float rMaxZ)
    {
        double tMin = 0.0;
        double tMax = 1.0;
        double dx = (double)bx - ax;
        if (Math.Abs(dx) <= 1e-12)
        {
            if (ax < rMinX || ax > rMaxX) return false;
        }
        else
        {
            double invDx = 1.0 / dx;
            double t1 = ((double)rMinX - ax) * invDx;
            double t2 = ((double)rMaxX - ax) * invDx;
            if (t1 > t2) (t1, t2) = (t2, t1);
            if (t1 > tMin) tMin = t1;
            if (t2 < tMax) tMax = t2;
            if (tMin > tMax) return false;
        }

        double dz = (double)bz - az;
        if (Math.Abs(dz) <= 1e-12)
        {
            return az >= rMinZ && az <= rMaxZ;
        }

        double invDz = 1.0 / dz;
        double tz1 = ((double)rMinZ - az) * invDz;
        double tz2 = ((double)rMaxZ - az) * invDz;
        if (tz1 > tz2) (tz1, tz2) = (tz2, tz1);
        if (tz1 > tMin) tMin = tz1;
        if (tz2 < tMax) tMax = tz2;
        return tMin <= tMax;
    }

    private static double PointToRect2DDistanceSq(float px, float pz, float rMinX, float rMinZ, float rMaxX, float rMaxZ)
    {
        double dx = px < rMinX ? (double)rMinX - px : (px > rMaxX ? (double)px - rMaxX : 0.0);
        double dz = pz < rMinZ ? (double)rMinZ - pz : (pz > rMaxZ ? (double)pz - rMaxZ : 0.0);
        return dx * dx + dz * dz;
    }

    private static double PointToSegment2DDistanceSq(float px, float pz, float ax, float az, double dx, double dz, double lenSq)
    {
        double t = Math.Clamp((((double)px - ax) * dx + ((double)pz - az) * dz) / lenSq, 0.0, 1.0);
        double cx = ax + dx * t;
        double cz = az + dz * t;
        double ex = px - cx;
        double ez = pz - cz;
        return ex * ex + ez * ez;
    }

    private static void AssertExactUniqueSet(HashSet<int> expected, List<int> actual)
    {
        var seen = new HashSet<int>(actual.Count);
        for (int i = 0; i < actual.Count; i++)
        {
            int id = actual[i];
            Assert.True(seen.Add(id), $"Duplicate hit {id} returned by spatial query.");
        }
        Assert.Equal(expected.Count, seen.Count);
        Assert.True(seen.SetEquals(expected), "Spatial query result set does not match exact brute-force reference.");
    }

    private static uint NextUInt(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }

    private static float NextFloat(ref uint state) => (NextUInt(ref state) & 0x00FFFFFFu) / (float)0x01000000u;

    private sealed class ScopedTempDir : IDisposable
    {
        public string Root { get; }

        public ScopedTempDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"assetstudio-{prefix}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static class MinimalDxbc
    {
        private readonly record struct SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

        private static uint FloatBits(float f) => BitConverter.SingleToUInt32Bits(f);

        public static ShaderPreviewStage BuildWorldTransformVsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 8)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);

            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 0), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 1), OpCbSrc(0, 1), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 2), OpCbSrc(0, 2), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 3), OpCbSrc(0, 3), OpSrc(DxbcOperandType.Temp, 0)]);

            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpCbSrc(0, 4)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 1), OpCbSrc(0, 5), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 2), OpCbSrc(0, 6), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 3), OpCbSrc(0, 7), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            var bytecode = Assemble(DxbcShaderStage.Vertex, 5, 0,
                [new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [
                    new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 128,
                    [
                        new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                        new("unity_MatrixVP", 0, 4, 4, true, 1, 64)
                    ])
                ],
                []);
        }

        public static ShaderPreviewStage BuildWorldTransformUvVsStage()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 8)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);

            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 0), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 1), OpCbSrc(0, 1), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 2), OpCbSrc(0, 2), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 3), OpCbSrc(0, 3), OpSrc(DxbcOperandType.Temp, 0)]);

            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpCbSrc(0, 4)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 1), OpCbSrc(0, 5), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 2), OpCbSrc(0, 6), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 3), OpCbSrc(0, 7), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);

            var bytecode = Assemble(DxbcShaderStage.Vertex, 5, 0,
                [
                    new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                    new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
                ],
                [
                    new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                    new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
                ],
                body);
            return new ShaderPreviewStage(
                bytecode,
                [
                    new ShaderPreviewBuffer("UnityPerDraw", Slot: 0, Size: 128,
                    [
                        new("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                        new("unity_MatrixVP", 0, 4, 4, true, 1, 64)
                    ])
                ],
                []);
        }

        public static byte[] BuildSampledTexturePs()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [
                    new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                    new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
                ],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
        }

        public static byte[] BuildSolidColorPs(NumericsVector4 color)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF),
                OpImm4(FloatBits(color.X), FloatBits(color.Y), FloatBits(color.Z), FloatBits(color.W))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0,
                [new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)],
                [new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)],
                body);
        }

        private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSimple(DxbcOperandType type, uint slot) =>
            [((uint)type << 12) | (1u << 20), slot];

        private static uint[] OpCb(uint slot, uint vecCount) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, vecCount];

        private static uint[] OpCbSrc(uint slot, uint index) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];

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
            UrpRenderPipelineProvider.ComputeDxbcChecksum(result, result.AsSpan(4, 16));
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
