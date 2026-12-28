#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Models;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVec2 = System.Numerics.Vector2;
using NVec3 = System.Numerics.Vector3;
using NVec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class TerrainAndColliderAlignmentFidelityTests
{
    [Fact]
    public void TerrainGeometry_AndTerrainShaderPreview_MatchTerrainColliderHeightRaycastAndCapsule_BothDiagonalsAndHoles()
    {
        const int res = 5;
        const int cells = res - 1;
        var scale = new Vector3(2.5f, 40f, 3.2f);
        var heights = new short[res * res];
        for (int gz = 0; gz < res; gz++)
        {
            for (int gx = 0; gx < res; gx++)
            {
                float ridge = MathF.Sin(gx * 0.9f) * MathF.Cos(gz * 1.1f);
                float saddle = ((gx - 2f) * (gz - 2f)) * 0.14f;
                float valley = ((gx - 2f) * (gx - 2f) + (gz - 2f) * (gz - 2f)) * 0.04f;
                float norm = Math.Clamp(0.45f + 0.25f * ridge + saddle + valley * 0.1f, 0.05f, 0.95f);
                heights[gz * res + gx] = (short)MathF.Round(norm * 32766f);
            }
        }

        // Paint one interior hole (1,1) and one edge hole (3,0).
        var holes = new byte[cells * cells];
        Array.Fill(holes, (byte)1);
        holes[1 * cells + 1] = 0;
        holes[0 * cells + 3] = 0;

        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSerializedFile(am, "CAB-terrain-align", "2022.3.62f2");
        var td = CreateSyntheticTerrainData(sf, 100L, "RidgeSaddleTerrain", res, res, scale, heights, holes);

        var meshData = TerrainMeshConverter.BuildTerrainMeshData(
            td,
            new TerrainConversionOptions { MaxGridResolution = 257, CompositeSplatmap = false });
        Assert.NotNull(meshData);
        Assert.Equal(2, meshData!.SkippedHoleCellCount);
        Assert.Equal((cells * cells - 2) * 6, meshData.Indices.Length);

        var sceneGeom = Scene3DTerrainGeometry.Build(td, new TerrainPatch(0, 0, res, res));
        Assert.True(sceneGeom.IsValid);
        Assert.Equal(meshData.Indices.Length, sceneGeom.Indices.Length);

        using var colliderAsset = Scene3DTerrainColliderAsset.TryCreateFromTerrainData(td, copyIntoPool: true);
        Assert.NotNull(colliderAsset);

        var terrainMesh = new Scene3DUniqueMesh
        {
            MeshIndex = 0,
            Name = td.m_Name,
            MeshSourceFileName = sf.fileName,
            MeshOriginalPath = sf.originalPath,
            MeshPathId = td.m_PathID,
            TerrainPatch = new TerrainPatch(0, 0, res, res),
            SourceTerrain = td
        };
        var terrainDataId = terrainMesh.TerrainDataId;
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "TerrainAlignment",
            UniqueMeshes = [terrainMesh],
            TerrainColliders =
            [
                new Scene3DTerrainColliderInfo(
                    Name: "TerrainColliderObj",
                    HierarchyPath: "Terrain",
                    SourceFileName: sf.fileName,
                    GameObjectPathId: 200L,
                    Layer: 0,
                    IsActive: true,
                    IsEnabled: true,
                    IsTrigger: false,
                    EnableTreeColliders: false,
                    WorldMatrix: NMatrix.Identity,
                    WorldMin: colliderAsset!.LocalMin,
                    WorldMax: colliderAsset.LocalMax,
                    TerrainDataSourceFileName: sf.fileName,
                    TerrainDataOriginalPath: sf.originalPath,
                    TerrainDataPathId: td.m_PathID,
                    TerrainDataId: terrainDataId)
            ]
        };

        using var colliderIndex = Scene3DColliderIndex.BuildFromSnapshot(
            snapshot,
            includeVisualMeshFallbackWhenNoColliders: false,
            occluderMeshes: null,
            resolveTerrainData: null,
            skipNativeColliders: false,
            resolveMesh: null,
            liveTransformOverrides: null,
            resolveTerrainDataWithPath: null,
            resolveTreePrototypeColliders: null);
        Assert.Equal(1, colliderIndex.TerrainColliderCount);

        var filter = ColliderQueryFilter.SolidWalkDefault;
        Span<ColliderContact> contacts = stackalloc ColliderContact[16];
        var fractionalSamples = new (float Tx, float Tz)[]
        {
            (0.0f, 0.0f), (1.0f, 0.0f), (0.0f, 1.0f), (1.0f, 1.0f),
            (0.18f, 0.82f), (0.31f, 0.69f), (0.12f, 0.55f),
            (0.82f, 0.18f), (0.69f, 0.31f), (0.55f, 0.12f),
            (0.50f, 0.50f), (0.25f, 0.75f), (0.75f, 0.25f)
        };

        for (int gz = 0; gz < cells; gz++)
        {
            for (int gx = 0; gx < cells; gx++)
            {
                bool isHole = holes[gz * cells + gx] == 0;
                if (isHole)
                {
                    float cx = -(gx + 0.5f) * scale.X;
                    float cz = (gz + 0.5f) * scale.Z;
                    Assert.False(colliderAsset.TrySampleLocalHeight(cx, cz, out _, out _));
                    Assert.False(colliderIndex.Raycast(new NVec3(cx, 100f, cz), -NVec3.UnitY, 200f, out _, filter));
                    Assert.False(TrySampleMeshHeightRh(meshData, cx, cz, out _, out _));
                    Assert.False(TrySampleSceneGeometryHeightRh(sceneGeom, cx, cz, out _, out _));

                    int holeContacts = colliderIndex.ComputeCapsuleContacts(
                        new NVec3(cx, -0.5f, cz),
                        new NVec3(cx, 0.5f, cz),
                        capsuleRadius: 0.15f,
                        contacts,
                        filter);
                    Assert.Equal(0, holeContacts);
                    continue;
                }

                foreach (var (tx, tz) in fractionalSamples)
                {
                    float px = -(gx + tx) * scale.X;
                    float pz = (gz + tz) * scale.Z;
                    if (tx is 0f or 1f || tz is 0f or 1f)
                    {
                        float epsX = tx == 0f ? -1e-4f : (tx == 1f ? 1e-4f : 0f);
                        float epsZ = tz == 0f ? 1e-4f : (tz == 1f ? -1e-4f : 0f);
                        float probeX = Math.Clamp(px + epsX, -(cells * scale.X), 0f);
                        float probeZ = Math.Clamp(pz + epsZ, 0f, cells * scale.Z);
                        Assert.True(colliderAsset.TrySampleLocalHeight(probeX, probeZ, out float cornerColY, out _));
                        Assert.True(TrySampleMeshHeightRh(meshData, probeX, probeZ, out float cornerMeshY, out _));
                        Assert.True(MathF.Abs(cornerMeshY - cornerColY) < 1e-3f);
                        continue;
                    }

                    Assert.True(TrySampleMeshHeightRh(meshData, px, pz, out float meshY, out var meshN));
                    Assert.True(TrySampleSceneGeometryHeightRh(sceneGeom, px, pz, out float geomY, out var geomN));
                    Assert.True(colliderAsset.TrySampleLocalHeight(px, pz, out float colY, out var colN));

                    Assert.True(MathF.Abs(meshY - colY) < 1e-4f,
                        $"Cell ({gx},{gz}) ({tx},{tz}): TerrainMeshConverter Y={meshY:F6} vs Collider Y={colY:F6}");
                    Assert.True(MathF.Abs(geomY - colY) < 1e-4f,
                        $"Cell ({gx},{gz}) ({tx},{tz}): Scene3DTerrainGeometry Y={geomY:F6} vs Collider Y={colY:F6}");
                    Assert.True(NVec3.Dot(meshN, colN) > 0.9999f,
                        $"Cell ({gx},{gz}) ({tx},{tz}): mesh normal {meshN} vs collider normal {colN}");
                    Assert.True(NVec3.Dot(geomN, colN) > 0.9999f,
                        $"Cell ({gx},{gz}) ({tx},{tz}): scene geom normal {geomN} vs collider normal {colN}");

                    Assert.True(colliderIndex.Raycast(new NVec3(px, 100f, pz), -NVec3.UnitY, 200f, out var vertHit, filter));
                    Assert.Equal(Scene3DColliderShapeType.Terrain, vertHit.ShapeType);
                    Assert.True(MathF.Abs(vertHit.Point.Y - colY) < 1e-4f,
                        $"Vertical raycast Y={vertHit.Point.Y:F6} vs expected {colY:F6}");
                    Assert.True(NVec3.Dot(vertHit.Normal, colN) > 0.9999f);

                    var angledOrigin = new NVec3(px + 0.12f, colY + 1.5f, pz - 0.10f);
                    var angledTarget = new NVec3(px, colY, pz);
                    var angledDir = NVec3.Normalize(angledTarget - angledOrigin);
                    Assert.True(colliderIndex.Raycast(angledOrigin, angledDir, 10f, out var angledHit, filter));
                    Assert.Equal(Scene3DColliderShapeType.Terrain, angledHit.ShapeType);
                    Assert.True(MathF.Abs(angledHit.Point.Y - colY) < 1e-4f,
                        $"Angled raycast Y={angledHit.Point.Y:F6} vs expected {colY:F6}");
                    Assert.True(NVec3.Distance(angledHit.Point, angledTarget) < 1e-3f);
                }

                // Exercise both halves of the diagonal (tx < tz and tx > tz) with capsule contacts.
                foreach (var (tx, tz) in new[] { (0.20f, 0.78f), (0.78f, 0.20f) })
                {
                    float px = -(gx + tx) * scale.X;
                    float pz = (gz + tz) * scale.Z;
                    Assert.True(colliderAsset.TrySampleLocalHeight(px, pz, out float surfY, out var surfN));
                    const float radius = 0.08f;
                    const float sink = 0.03f;
                    var p0 = new NVec3(px, surfY + radius - sink, pz);
                    var p1 = new NVec3(px, surfY + radius - sink + 0.5f, pz);
                    int contactCount = colliderIndex.ComputeCapsuleContacts(p0, p1, radius, contacts, filter);
                    Assert.True(contactCount > 0, $"Expected capsule terrain contact at cell ({gx},{gz}) ({tx},{tz}).");
                    Assert.Equal(Scene3DColliderShapeType.Terrain, contacts[0].ShapeType);
                    Assert.True(NVec3.Dot(contacts[0].SurfaceNormal, surfN) > 0.995f,
                        $"Capsule surface normal {contacts[0].SurfaceNormal} diverged from diagonal normal {surfN}.");
                    Assert.True(contacts[0].PenetrationDepth > 0f);
                }
            }
        }

        // Verify TerrainShaderPreview.Prepare emits identical 00-11 diagonal topology and omits painted holes.
        string tempDir = Path.Combine(Path.GetTempPath(), $"as-terrain-preview-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            VerifyTerrainShaderPreviewDiagonalAndHoles(tempDir, heights, holes, res, scale);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void DisabledTerrainCollider_SuppressesVisualHeightfieldFallback_InBuildAndProximityBubble()
    {
        const int res = 5;
        var scale = new Vector3(2f, 20f, 2f);
        var heights = new short[res * res];
        Array.Fill(heights, (short)16383);

        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSerializedFile(am, "CAB-disabled-tc", "2022.3.62f2");
        var td = CreateSyntheticTerrainData(sf, 10L, "FlatTerrain", res, res, scale, heights);
        var wMin = new NVec3(-8f, 0f, 0f);
        var wMax = new NVec3(0f, 10f, 8f);
        var terrainMesh = new Scene3DUniqueMesh
        {
            MeshIndex = 0,
            Name = td.m_Name,
            MeshSourceFileName = sf.fileName,
            MeshOriginalPath = sf.originalPath,
            MeshPathId = td.m_PathID,
            TerrainPatch = new TerrainPatch(0, 0, res, res),
            SourceTerrain = td,
            LocalMin = wMin,
            LocalMax = wMax
        };
        var terrainDataId = terrainMesh.TerrainDataId;

        Scene3DPreviewSnapshot CreateSnapshot(bool enabled) => new()
        {
            SceneTitle = enabled ? "EnabledTC" : "DisabledTC",
            UniqueMeshes = [terrainMesh],
            Items =
            [
                new Scene3DRenderItem
                {
                    Index = 0,
                    MeshIndex = 0,
                    Name = "VisualTerrain",
                    HierarchyPath = "Terrain",
                    SourceFileName = sf.fileName,
                    GameObjectPathId = 50L,
                    MeshSourceFileName = sf.fileName,
                    MeshPathId = td.m_PathID,
                    TerrainDataId = terrainDataId,
                    Layer = 0,
                    IsActive = true,
                    IsCollider = false,
                    WorldMatrix = NMatrix.Identity,
                    WorldMin = wMin,
                    WorldMax = wMax
                }
            ],
            TerrainColliders =
            [
                new Scene3DTerrainColliderInfo(
                    Name: "StandaloneTC",
                    HierarchyPath: "Terrain",
                    SourceFileName: sf.fileName,
                    GameObjectPathId: 50L,
                    Layer: 0,
                    IsActive: true,
                    IsEnabled: enabled,
                    IsTrigger: false,
                    EnableTreeColliders: false,
                    WorldMatrix: NMatrix.Identity,
                    WorldMin: wMin,
                    WorldMax: wMax,
                    TerrainDataSourceFileName: sf.fileName,
                    TerrainDataOriginalPath: sf.originalPath,
                    TerrainDataPathId: td.m_PathID,
                    TerrainDataId: terrainDataId)
            ]
        };

        var disabledSnapshot = CreateSnapshot(enabled: false);
        var enabledSnapshot = CreateSnapshot(enabled: true);

        using (var disabledIdx = Scene3DColliderIndex.BuildFromSnapshot(
                   disabledSnapshot,
                   includeVisualMeshFallbackWhenNoColliders: true,
                   occluderMeshes: null,
                   resolveTerrainData: null,
                   skipNativeColliders: false,
                   resolveMesh: null,
                   liveTransformOverrides: null,
                   resolveTerrainDataWithPath: null,
                   resolveTreePrototypeColliders: null))
        {
            Assert.Equal(0, disabledIdx.TerrainColliderCount);
            Assert.False(disabledIdx.Raycast(new NVec3(-4f, 50f, 4f), -NVec3.UnitY, 100f, out _, ColliderQueryFilter.SolidWalkDefault));
            Assert.False(disabledIdx.Raycast(new NVec3(-4f, 50f, 4f), -NVec3.UnitY, 100f, out _, ColliderQueryFilter.All));
        }

        using (var emptyBuilder = new Scene3DColliderIndexBuilder(0))
        using (var bubbleHost = emptyBuilder.Build())
        {
            using var preparedDisabled = bubbleHost.PrepareVisualMeshProximityBubble(
                disabledSnapshot,
                centerPosition: new NVec3(-4f, 10f, 4f),
                bubbleRadius: 32f,
                occluderMeshes: null,
                resolveMesh: null,
                includeInactive: false,
                layerMask: uint.MaxValue,
                resolveTerrainData: null,
                cancellationToken: CancellationToken.None,
                envelopeBoundsMin: null,
                envelopeBoundsMax: null,
                lookAheadVelocity: null,
                lookAheadSeconds: 0f,
                cullingAccelerator: null,
                liveTransformOverrides: null,
                resolveTerrainDataWithPath: null,
                resolveTreePrototypeColliders: null);
            if (preparedDisabled != null)
            {
                bubbleHost.ApplyPreparedVisualMeshProximityBubble(preparedDisabled);
            }
            Assert.False(bubbleHost.Raycast(new NVec3(-4f, 50f, 4f), -NVec3.UnitY, 100f, out _, ColliderQueryFilter.SolidWalkDefault));
            Assert.False(bubbleHost.Raycast(new NVec3(-4f, 50f, 4f), -NVec3.UnitY, 100f, out _, ColliderQueryFilter.VisualMeshOnlyDefault));
        }

        using (var enabledIdx = Scene3DColliderIndex.BuildFromSnapshot(
                   enabledSnapshot,
                   includeVisualMeshFallbackWhenNoColliders: true,
                   occluderMeshes: null,
                   resolveTerrainData: null,
                   skipNativeColliders: false,
                   resolveMesh: null,
                   liveTransformOverrides: null,
                   resolveTerrainDataWithPath: null,
                   resolveTreePrototypeColliders: null))
        {
            Assert.Equal(1, enabledIdx.TerrainColliderCount);
            Assert.True(enabledIdx.Raycast(new NVec3(-4f, 50f, 4f), -NVec3.UnitY, 100f, out var hit, ColliderQueryFilter.SolidWalkDefault));
            Assert.Equal(Scene3DColliderShapeType.Terrain, hit.ShapeType);
        }

        using (var enabledEmptyBuilder = new Scene3DColliderIndexBuilder(0))
        using (var enabledBubbleHost = enabledEmptyBuilder.Build())
        {
            using var preparedEnabled = enabledBubbleHost.PrepareVisualMeshProximityBubble(
                enabledSnapshot,
                centerPosition: new NVec3(-4f, 10f, 4f),
                bubbleRadius: 32f,
                occluderMeshes: null,
                resolveMesh: null,
                includeInactive: false,
                layerMask: uint.MaxValue,
                resolveTerrainData: null,
                cancellationToken: CancellationToken.None,
                envelopeBoundsMin: null,
                envelopeBoundsMax: null,
                lookAheadVelocity: null,
                lookAheadSeconds: 0f,
                cullingAccelerator: null,
                liveTransformOverrides: null,
                resolveTerrainDataWithPath: null,
                resolveTreePrototypeColliders: null);
            Assert.NotNull(preparedEnabled);
            Assert.True(enabledBubbleHost.ApplyPreparedVisualMeshProximityBubble(preparedEnabled!));
            Assert.True(enabledBubbleHost.Raycast(new NVec3(-4f, 50f, 4f), -NVec3.UnitY, 100f, out var bHit, ColliderQueryFilter.SolidWalkDefault));
            Assert.Equal(Scene3DColliderShapeType.Terrain, bHit.ShapeType);
        }
    }

    [Fact]
    public void TerrainFoliageBuilder_GeneratesTreesGrassAndDetailMeshes_SkipsHoles_HonorsZeroDensity_AndRespectsTreeCollidersFlag()
    {
        const int res = 5;
        const int cells = res - 1;
        var scale = new Vector3(4f, 20f, 4f);
        var heights = new short[res * res];
        Array.Fill(heights, (short)8192);
        var holes = new byte[cells * cells];
        Array.Fill(holes, (byte)1);
        holes[0] = 0;

        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSerializedFile(am, "CAB-foliage", "2022.3.62f2");
        var td = CreateSyntheticTerrainData(sf, 20L, "FoliageTerrain", res, res, scale, heights, holes);

        var treePrefabPtr = new PPtr<GameObject>(0, 500L, sf);
        var detailMeshPtr = new PPtr<GameObject>(0, 600L, sf);
        var grassTexPtr = new PPtr<Texture2D>(0, 700L, sf);

        var db = new TerrainDetailDatabase
        {
            m_PatchCount = 2,
            m_PatchSamples = 2,
            m_DetailScatterMode = 0,
            m_TreePrototypes =
            [
                new TerrainTreePrototype { prefab = treePrefabPtr, bendFactor = 0.2f, navMeshLod = 1 }
            ],
            m_TreeInstances =
            [
                // Inside hole cell (0,0).
                new TerrainTreeInstance { index = 0, position = new Vector3(0.125f, 0.25f, 0.125f), widthScale = 1f, heightScale = 1f, rotation = 0f, color = 0xFFFFFFFFu, lightmapColor = 0xFFFFFFFFu },
                // Solid cell (2,2).
                new TerrainTreeInstance { index = 0, position = new Vector3(0.625f, 0.25f, 0.625f), widthScale = 1.5f, heightScale = 2.0f, rotation = MathF.PI * 0.25f, color = 0xFFFFFFFFu, lightmapColor = 0xFFFFFFFFu }
            ],
            m_DetailPrototypes =
            [
                new TerrainDetailPrototype { prototypeTexture = grassTexPtr, usePrototypeMesh = 0, density = 4f, minWidth = 1f, maxWidth = 1f, minHeight = 1f, maxHeight = 1f, positionJitter = 0f },
                new TerrainDetailPrototype { prototypeTexture = grassTexPtr, usePrototypeMesh = 0, density = 0f, minWidth = 1f, maxWidth = 1f, minHeight = 1f, maxHeight = 1f, positionJitter = 0f },
                new TerrainDetailPrototype { prototype = detailMeshPtr, usePrototypeMesh = 1, density = 3f, minWidth = 0.8f, maxWidth = 1.2f, minHeight = 0.8f, maxHeight = 1.2f, positionJitter = 0f }
            ]
        };

        // Planar patches: 3 layers (< 256) * (2 * 2) coverage bytes per patch = 12 bytes.
        var patch0 = new TerrainDetailPatch
        {
            layerIndices = [0, 1, 2],
            numberOfObjects =
            [
                255, 255, 255, 255,
                255, 255, 255, 255,
                200, 200, 200, 200
            ]
        };
        db.m_Patches.Add(patch0);
        db.m_Patches.Add(TerrainDetailPatch.Empty);
        db.m_Patches.Add(TerrainDetailPatch.Empty);
        db.m_Patches.Add(TerrainDetailPatch.Empty);
        td.m_DetailDatabase = db;

        var boxShape = new TerrainTreePrototypeCollider(
            Kind: ColliderKind.Box,
            LocalCenter: new NVec3(0f, 3f, 0f),
            LocalSize: new NVec3(1.2f, 6f, 1.2f),
            LocalRadius: 0f,
            LocalHeight: 0f,
            Direction: 1,
            IsTrigger: false,
            LocalTransform: NMatrix.Identity,
            MeshPtr: null,
            MeshGeometry: null);

        var terrainWorld = NMatrix.CreateTranslation(10f, 2f, -5f);
        var foliage = Scene3DTerrainFoliageBuilder.BuildFoliage(
            td,
            in terrainWorld,
            new TerrainFoliageBuildOptions { DrawTreesAndFoliage = true, DetailObjectDensity = 1f },
            resolveTreePrototype: _ => new TerrainTreePrototypeAssets([], [boxShape]));

        Assert.Single(foliage.TreeBatches);
        var solidTree = Assert.Single(foliage.TreeBatches[0].Instances);
        var expectedLocalTree = new NVec3(-0.625f * 16f, 0.25f * 20f, 0.625f * 16f);
        var expectedWorldTree = NVec3.Transform(expectedLocalTree, terrainWorld);
        Assert.True(NVec3.Distance(expectedWorldTree, solidTree.WorldPosition) < 1e-4f);
        Assert.Equal(1.5f, solidTree.WidthScale, 4);
        Assert.Equal(2.0f, solidTree.HeightScale, 4);
        Assert.True(foliage.SkippedHoleInstanceCount >= 3);

        // Zero-density prototype 1 must emit zero grass batches.
        var grassBatch = Assert.Single(foliage.GrassCardBatches);
        Assert.Equal(0, grassBatch.PrototypeIndex);
        Assert.True(grassBatch.Vertices.Length > 0 && grassBatch.Vertices.Length % 8 == 0);
        Assert.True(grassBatch.Indices.Length > 0 && grassBatch.Indices.Length % 12 == 0);

        // Confirm no grass card landed in hole cell (0,0) (world X in [6, 10], Z in [-5, -1]).
        for (int i = 0; i < grassBatch.Vertices.Length; i++)
        {
            var vp = grassBatch.Vertices[i].Position;
            bool inHole = vp.X > 6.1f && vp.X < 9.9f && vp.Z > -4.9f && vp.Z < -1.1f;
            Assert.False(inHole, $"Grass vertex unexpectedly spawned inside hole cell at {vp}.");
        }

        var detailMeshBatch = Assert.Single(foliage.DetailMeshBatches);
        Assert.Equal(2, detailMeshBatch.PrototypeIndex);
        Assert.NotEmpty(detailMeshBatch.Instances);
        foreach (var dm in detailMeshBatch.Instances)
        {
            bool inHole = dm.WorldPosition.X > 6.1f && dm.WorldPosition.X < 9.9f
                && dm.WorldPosition.Z > -4.9f && dm.WorldPosition.Z < -1.1f;
            Assert.False(inHole, $"Detail mesh unexpectedly spawned inside hole cell at {dm.WorldPosition}.");
        }

        var treeTerrainMesh = new Scene3DUniqueMesh
        {
            MeshIndex = 0,
            Name = td.m_Name,
            MeshSourceFileName = sf.fileName,
            MeshOriginalPath = sf.originalPath,
            MeshPathId = td.m_PathID,
            TerrainPatch = new TerrainPatch(0, 0, res, res),
            SourceTerrain = td
        };
        var terrainDataId = treeTerrainMesh.TerrainDataId;
        var wMin = NVec3.Transform(new NVec3(-16f, 0f, 0f), terrainWorld);
        var wMax = NVec3.Transform(new NVec3(0f, 20f, 16f), terrainWorld);
        Scene3DPreviewSnapshot BuildTreeSnapshot(bool enableTreeColliders) => new()
        {
            SceneTitle = "TreeColliders",
            UniqueMeshes = [treeTerrainMesh],
            TerrainColliders =
            [
                new Scene3DTerrainColliderInfo(
                    Name: "TC",
                    HierarchyPath: "Terrain",
                    SourceFileName: sf.fileName,
                    GameObjectPathId: 90L,
                    Layer: 0,
                    IsActive: true,
                    IsEnabled: true,
                    IsTrigger: false,
                    EnableTreeColliders: enableTreeColliders,
                    WorldMatrix: terrainWorld,
                    WorldMin: NVec3.Min(wMin, wMax),
                    WorldMax: NVec3.Max(wMin, wMax),
                    TerrainDataSourceFileName: sf.fileName,
                    TerrainDataOriginalPath: sf.originalPath,
                    TerrainDataPathId: td.m_PathID,
                    TerrainDataId: terrainDataId)
            ]
        };

        var solidTrunkRayOrigin = new NVec3(expectedWorldTree.X - 5f, expectedWorldTree.Y + 6f, expectedWorldTree.Z);
        var holeTreeWorld = NVec3.Transform(new NVec3(-0.125f * 16f, 0.25f * 20f, 0.125f * 16f), terrainWorld);
        var holeTrunkRayOrigin = new NVec3(holeTreeWorld.X - 5f, holeTreeWorld.Y + 6f, holeTreeWorld.Z);

        using (var noTreesIdx = Scene3DColliderIndex.BuildFromSnapshot(
                   BuildTreeSnapshot(false), false, null, null, false, null, null, null,
                   resolveTreePrototypeColliders: (_, _, _) => [boxShape]))
        {
            Assert.False(noTreesIdx.Raycast(solidTrunkRayOrigin, NVec3.UnitX, 10f, out _, ColliderQueryFilter.SolidWalkDefault));
        }

        using (var withTreesIdx = Scene3DColliderIndex.BuildFromSnapshot(
                   BuildTreeSnapshot(true), false, null, null, false, null, null, null,
                   resolveTreePrototypeColliders: (_, _, _) => [boxShape]))
        {
            Assert.True(withTreesIdx.Raycast(solidTrunkRayOrigin, NVec3.UnitX, 10f, out var treeHit, ColliderQueryFilter.SolidWalkDefault));
            Assert.Equal(Scene3DColliderShapeType.Box, treeHit.ShapeType);
            Assert.False(withTreesIdx.Raycast(holeTrunkRayOrigin, NVec3.UnitX, 10f, out _, ColliderQueryFilter.SolidWalkDefault));
        }
    }

    [Fact]
    public void TerrainLod_DisabledAlwaysLod0_AndHeightmapMaximumLodFloorSemantics()
    {
        const int res = 17;
        var scale = new Vector3(1f, 30f, 1f);
        var heights = new short[res * res];
        for (int z = 0; z < res; z++)
        {
            for (int x = 0; x < res; x++)
            {
                float h = 0.5f + 0.3f * MathF.Sin(x * 0.6f) * MathF.Cos(z * 0.6f);
                heights[z * res + x] = (short)MathF.Round(h * 32766f);
            }
        }

        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSerializedFile(am, "CAB-lod", "2022.3.62f2");
        var td = CreateSyntheticTerrainData(sf, 30L, "CurvedLodTerrain", res, res, scale, heights);
        var patch = new TerrainPatch(0, 0, res, res);
        var world = NMatrix.Identity;

        var disabledSpec = Scene3DTerrainGeometry.SelectPatchLod(
            td, patch, in world,
            cameraWorldPos: new NVec3(-8f, 15f, 5000f),
            viewportHeightPixels: 1080f,
            verticalFovRadians: MathF.PI / 3f,
            heightmapPixelError: 5f,
            minLodSimplification: 0,
            maxLod: 2,
            enableLod: false);
        Assert.False(disabledSpec.EnableLod);
        Assert.Equal(0, disabledSpec.LodLevel);

        var disabledChain = Scene3DTerrainGeometry.BuildPatchLodChain(td, patch, neighbors: null, enableLod: false);
        Assert.Single(disabledChain);
        Assert.Equal(16 * 16 * 6, disabledChain[0].Indices.Length);

        var enabledChain = Scene3DTerrainGeometry.BuildPatchLodChain(td, patch, neighbors: null, enableLod: true);
        Assert.True(enabledChain.Length >= 3);
        Assert.Equal(16 * 16 * 6, enabledChain[0].Indices.Length);
        Assert.True(enabledChain[1].Indices.Length < enabledChain[0].Indices.Length);

        var graphFloor0 = Scene3DTerrainNeighborGraph.Build([
            new TerrainTileNode(0, td, world, GroupingId: 1, AllowAutoConnect: true, HeightmapPixelError: 1f, HeightmapMinimumLodSimplification: 0, HeightmapMaximumLod: 0)
        ]);
        var graphFloor1 = Scene3DTerrainNeighborGraph.Build([
            new TerrainTileNode(0, td, world, GroupingId: 1, AllowAutoConnect: true, HeightmapPixelError: 1f, HeightmapMinimumLodSimplification: 0, HeightmapMaximumLod: 1)
        ]);

        // Even with HeightmapMaximumLOD=2, enableLod=false must return LOD0.
        var graphFloor2 = Scene3DTerrainNeighborGraph.Build([
            new TerrainTileNode(0, td, world, GroupingId: 1, AllowAutoConnect: true, HeightmapPixelError: 1f, HeightmapMinimumLodSimplification: 0, HeightmapMaximumLod: 2)
        ]);
        Assert.Equal(0, graphFloor2.SelectTileLodLevel(0, new NVec3(-8f, 15f, 5000f), 1080f, MathF.PI / 3f, enableLod: false));

        var nearCam = new NVec3(-8f, 16f, 8f);
        Assert.Equal(0, graphFloor0.SelectTileLodLevel(0, nearCam, 1080f, MathF.PI / 3f, enableLod: true));
        Assert.True(graphFloor1.SelectTileLodLevel(0, nearCam, 1080f, MathF.PI / 3f, enableLod: true) >= 1);

        var patchFloor0 = Scene3DTerrainGeometry.SelectPatchLod(td, patch, in world, nearCam, 1080f, MathF.PI / 3f, 1f, 0, maxLod: 0, enableLod: true);
        var patchFloor1 = Scene3DTerrainGeometry.SelectPatchLod(td, patch, in world, nearCam, 1080f, MathF.PI / 3f, 1f, 0, maxLod: 1, enableLod: true);
        Assert.Equal(0, patchFloor0.LodLevel);
        Assert.True(patchFloor1.LodLevel >= 1);
    }

    [Fact]
    public void TerrainNeighborGraph_TwoByTwoGrid_AlignsEdgesAndNormals_StitchesMismatchedLods_AndUsesHoleAwareSkirts()
    {
        const int res = 9;
        const int cells = res - 1;
        const float tileSpan = cells * 2f;
        var scale = new Vector3(2f, 20f, 2f);

        short[] BuildTileHeights(int tx, int tz, float borderBias)
        {
            var h = new short[res * res];
            for (int lz = 0; lz < res; lz++)
            {
                for (int lx = 0; lx < res; lx++)
                {
                    float wx = tx * cells + lx;
                    float wz = tz * cells + lz;
                    float baseNorm = 0.4f + 0.15f * MathF.Sin(wx * 0.35f) + 0.15f * MathF.Cos(wz * 0.35f);
                    bool isBorder = lx == 0 || lx == cells || lz == 0 || lz == cells;
                    float norm = Math.Clamp(baseNorm + (isBorder ? borderBias : 0f), 0.05f, 0.95f);
                    h[lz * res + lx] = (short)MathF.Round(norm * 32766f);
                }
            }
            return h;
        }

        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSerializedFile(am, "CAB-grid", "2022.3.62f2");

        // Paint holes on tile (0,0) right border (cx=cells-1, cz=2) to verify hole-aware skirts.
        var holes00 = new byte[cells * cells];
        Array.Fill(holes00, (byte)1);
        holes00[2 * cells + (cells - 1)] = 0;

        var td00 = CreateSyntheticTerrainData(sf, 1L, "T00", res, res, scale, BuildTileHeights(0, 0, -0.02f), holes00);
        var td10 = CreateSyntheticTerrainData(sf, 2L, "T10", res, res, scale, BuildTileHeights(1, 0, 0.03f));
        var td01 = CreateSyntheticTerrainData(sf, 3L, "T01", res, res, scale, BuildTileHeights(0, 1, 0.01f));
        var td11 = CreateSyntheticTerrainData(sf, 4L, "T11", res, res, scale, BuildTileHeights(1, 1, -0.01f));

        // RH layout: tile Right is -X, tile Top is +Z.
        var nodes = new[]
        {
            new TerrainTileNode(0, td00, NMatrix.CreateTranslation(0f, 0f, 0f), GroupingId: 7, AllowAutoConnect: true),
            new TerrainTileNode(1, td10, NMatrix.CreateTranslation(-tileSpan, 0f, 0f), GroupingId: 7, AllowAutoConnect: true),
            new TerrainTileNode(2, td01, NMatrix.CreateTranslation(0f, 0f, tileSpan), GroupingId: 7, AllowAutoConnect: true),
            new TerrainTileNode(3, td11, NMatrix.CreateTranslation(-tileSpan, 0f, tileSpan), GroupingId: 7, AllowAutoConnect: true)
        };

        var graph = Scene3DTerrainNeighborGraph.Build(nodes, isRightHandedWorld: true);
        Assert.Equal(4, graph.TileCount);
        Assert.Equal(1, graph.GetNeighbors(0).RightIndex);
        Assert.Equal(2, graph.GetNeighbors(0).TopIndex);
        Assert.Equal(3, graph.GetNeighbors(0).TopRightIndex);
        Assert.Equal(0, graph.GetNeighbors(3).BottomLeftIndex);

        var fullPatch = new TerrainPatch(0, 0, res, res);
        var lod0Specs = graph.BuildLodSpecs([0, 0, 0, 0], enableLod: false);
        var meshesLod0 = Enumerable.Range(0, 4)
            .Select(i => TerrainMeshConverter.BuildTerrainMeshData(
                nodes[i].Data,
                new TerrainConversionOptions { MaxGridResolution = 257, CompositeSplatmap = false },
                null, null, fullPatch,
                graph.GetNeighborHeightmaps(i, alignBoundaryHeights: true),
                lod0Specs[i])!)
            .ToArray();

        // 4-way center corner alignment (tile00 right-top == tile10 left-top == tile01 right-bottom == tile11 left-bottom).
        float c00 = meshesLod0[0].Positions[cells * res + cells].Y;
        float c10 = meshesLod0[1].Positions[cells * res + 0].Y;
        float c01 = meshesLod0[2].Positions[0 * res + cells].Y;
        float c11 = meshesLod0[3].Positions[0 * res + 0].Y;
        Assert.True(MathF.Abs(c00 - c10) < 1e-4f && MathF.Abs(c00 - c01) < 1e-4f && MathF.Abs(c00 - c11) < 1e-4f,
            $"4-way center corner mismatch: c00={c00}, c10={c10}, c01={c01}, c11={c11}");

        // Continuous cross-tile heights and normals across all four seams.
        for (int k = 0; k < res; k++)
        {
            Assert.True(MathF.Abs(meshesLod0[0].Positions[k * res + cells].Y - meshesLod0[1].Positions[k * res + 0].Y) < 1e-4f);
            Assert.True(NVec3.Dot(ToNumerics(meshesLod0[0].Normals[k * res + cells]), ToNumerics(meshesLod0[1].Normals[k * res + 0])) > 0.9999f);

            Assert.True(MathF.Abs(meshesLod0[0].Positions[cells * res + k].Y - meshesLod0[2].Positions[0 * res + k].Y) < 1e-4f);
            Assert.True(NVec3.Dot(ToNumerics(meshesLod0[0].Normals[cells * res + k]), ToNumerics(meshesLod0[2].Normals[0 * res + k])) > 0.9999f);

            Assert.True(MathF.Abs(meshesLod0[2].Positions[k * res + cells].Y - meshesLod0[3].Positions[k * res + 0].Y) < 1e-4f);
            Assert.True(NVec3.Dot(ToNumerics(meshesLod0[2].Normals[k * res + cells]), ToNumerics(meshesLod0[3].Normals[k * res + 0])) > 0.9999f);

            Assert.True(MathF.Abs(meshesLod0[1].Positions[cells * res + k].Y - meshesLod0[3].Positions[0 * res + k].Y) < 1e-4f);
            Assert.True(NVec3.Dot(ToNumerics(meshesLod0[1].Normals[cells * res + k]), ToNumerics(meshesLod0[3].Normals[0 * res + k])) > 0.9999f);
        }

        Assert.True(graph.TrySampleWorldHeightAndNormal(new NVec3(-tileSpan, 0f, tileSpan), out float sampleY, out _, out _));
        Assert.True(MathF.Abs(sampleY - c00) < 1e-4f);

        // Mismatched LOD stitching with hole-aware skirts.
        const float skirtDepth = 5f;
        var mixedSpecs = graph.BuildLodSpecs([0, 1, 2, 1], enableLod: true, addTransitionSkirts: true, skirtDepth: skirtDepth);
        var mesh00Mixed = TerrainMeshConverter.BuildTerrainMeshData(
            td00, new TerrainConversionOptions { MaxGridResolution = 257, CompositeSplatmap = false },
            null, null, fullPatch, graph.GetNeighborHeightmaps(0, alignBoundaryHeights: true), mixedSpecs[0])!;
        var mesh10Mixed = TerrainMeshConverter.BuildTerrainMeshData(
            td10, new TerrainConversionOptions { MaxGridResolution = 257, CompositeSplatmap = false },
            null, null, fullPatch, graph.GetNeighborHeightmaps(1, alignBoundaryHeights: true), mixedSpecs[1])!;

        // Right edge of tile (0,0) (LOD0) snapped onto linear segments of tile (1,0) (LOD1).
        for (int z = 0; z <= cells; z += 2)
        {
            Assert.True(MathF.Abs(mesh00Mixed.Positions[z * res + cells].Y - mesh10Mixed.Positions[(z / 2) * mesh10Mixed.GridWidth + 0].Y) < 1e-4f);
            if (z + 2 <= cells)
            {
                float yA = mesh00Mixed.Positions[z * res + cells].Y;
                float yB = mesh00Mixed.Positions[(z + 2) * res + cells].Y;
                float yMid = mesh00Mixed.Positions[(z + 1) * res + cells].Y;
                Assert.True(MathF.Abs(yMid - 0.5f * (yA + yB)) < 1e-4f,
                    $"T-junction snap mismatch at z={z + 1}: mid={yMid}, linear={0.5f * (yA + yB)}");
            }
        }

        // Verify skirt triangles exist on solid right-edge cells and do NOT exist beneath hole cell cz=2.
        int baseVertCount = res * res;
        Assert.True(mesh00Mixed.Positions.Length > baseVertCount);
        bool foundHoleSkirt = false;
        bool foundSolidSkirt = false;
        float holeEdgeZMin = 2f * scale.Z + 0.05f;
        float holeEdgeZMax = 3f * scale.Z - 0.05f;
        for (int t = 0; t < mesh00Mixed.Indices.Length; t += 3)
        {
            int i0 = mesh00Mixed.Indices[t];
            int i1 = mesh00Mixed.Indices[t + 1];
            int i2 = mesh00Mixed.Indices[t + 2];
            if (i0 < baseVertCount && i1 < baseVertCount && i2 < baseVertCount)
            {
                continue;
            }
            var p0 = mesh00Mixed.Positions[i0];
            var p1 = mesh00Mixed.Positions[i1];
            var p2 = mesh00Mixed.Positions[i2];
            if (MathF.Abs(p0.X - tileSpan) < 1e-3f && MathF.Abs(p1.X - tileSpan) < 1e-3f && MathF.Abs(p2.X - tileSpan) < 1e-3f)
            {
                float avgZ = (p0.Z + p1.Z + p2.Z) / 3f;
                if (avgZ > holeEdgeZMin && avgZ < holeEdgeZMax)
                {
                    foundHoleSkirt = true;
                }
                else
                {
                    foundSolidSkirt = true;
                }
            }
        }
        Assert.True(foundSolidSkirt, "Expected transition skirt triangles on solid mismatched seam edges.");
        Assert.False(foundHoleSkirt, "Expected no transition skirt triangles beneath painted hole cell.");
    }

    [Fact]
    public void TerrainMaterialLayers_PreservesSmoothnessFromDiffuseAlphaSpecularRemapAndLinearDataMaps_AndCompositedHdrp()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSerializedFile(am, "CAB-terrain-layers", "6000.3.0f1");

        var diffuse0 = CreateSolidRgbaTexture2D(sf, 100L, "Diffuse0", 120, 160, 80, 210);
        var normal0 = CreateSolidRgbaTexture2D(sf, 101L, "Normal0", 128, 128, 255, 255);
        var mask0 = CreateSolidRgbaTexture2D(sf, 102L, "Mask0", 60, 200, 0, 140);
        var control0 = CreateSolidRgbaTexture2D(sf, 200L, "Control0", 255, 0, 0, 0);
        diffuse0.m_ColorSpace = 1;
        normal0.m_ColorSpace = 1;
        mask0.m_ColorSpace = 1;
        control0.m_ColorSpace = 1;

        var layer0 = CreateSyntheticTerrainLayer(sf, 300L, "Layer0", diffuse0);
        layer0.m_NormalMapTexture = MakePPtr<Texture2D>(sf, 0, normal0.m_PathID);
        layer0.m_MaskMapTexture = MakePPtr<Texture2D>(sf, 0, mask0.m_PathID);
        layer0.m_SmoothnessFromDiffuseAlpha = true;
        layer0.m_Specular = new Color(0.35f, 0.45f, 0.55f, 1f);
        layer0.m_DiffuseRemapMin = new Vector4(0.1f, 0.2f, 0.3f, 0f);
        layer0.m_DiffuseRemapMax = new Vector4(0.9f, 0.8f, 0.7f, 1f);
        layer0.m_MaskMapRemapMin = new Vector4(0f, 0.1f, 0f, 0.2f);
        layer0.m_MaskMapRemapMax = new Vector4(1f, 0.9f, 1f, 0.8f);
        layer0.m_TileSize = new Vector2(10f, 10f);

        var td = CreateSyntheticTerrainData(sf, 50L, "MaterialTerrain", 3, 3, new Vector3(10f, 5f, 10f), new short[9], [1, 1, 1, 1]);
        td.m_SplatDatabase.m_TerrainLayers.Add(MakePPtr<TerrainLayer>(sf, 0, layer0.m_PathID));
        td.m_SplatDatabase.m_AlphaTextures.Add(MakePPtr<Texture2D>(sf, 0, control0.m_PathID));
        td.m_SplatDatabase.m_AlphamapResolution = 2;

        var shader = CreateSyntheticShader(sf, 10L, "Universal Render Pipeline/Terrain/Lit");
        shader.m_ParsedForm!.m_PropInfo = new SerializedProperties { m_Props = [new SerializedProperty { m_Name = "_Control" }] };
        var mat = CreateSyntheticMaterial(sf, 11L, "TerrainMat", shader);

        var emptyStage = new ShaderPreviewStage([], [], []);
        using var session = new Scene3DShaderAssetSession(am, static _ => null);
        Scene3DTerrainLayerBindings? urpBindings = null;
        session.PrepareTerrainMaterial(
            shader,
            mat,
            Scene3DShaderPrepareOptions.Default with
            {
                ScenePipeline = RenderPipelineKind.Urp,
                ProjectLinearColorSpace = true,
                TerrainMesh = new Scene3DUniqueMesh { MeshIndex = 0, Name = "T", SourceTerrain = td }
            },
            new ShaderPreviewSceneCache(),
            (_, _, opts) =>
            {
                urpBindings = opts!.TerrainLayers;
                var pass = new LegacyShaderPreviewPass(shader.m_Name, "ForwardLit", "UniversalForward", [], new ShaderPreviewState(), emptyStage, emptyStage);
                var light = new ShaderPreviewLight(NVec3.UnitY, NVec3.One);
                return new ShaderPreviewScene(
                    shader.m_Name, ShaderPreviewGeometry.Terrain, false, [new ShaderPreviewDraw(pass, light)],
                    NVec3.Zero, [light], new Dictionary<string, NVec4>(urpBindings!.Values, StringComparer.Ordinal),
                    new Dictionary<string, ShaderPreviewTexture>(urpBindings.Textures, StringComparer.Ordinal),
                    [], BuiltInLightingPass.None, null, new HashSet<string>(StringComparer.Ordinal));
            },
            CancellationToken.None);

        Assert.NotNull(urpBindings);
        Assert.Equal(new NVec4(1f), urpBindings!.Values["_SmoothnessFromDiffuseAlpha0"]);
        Assert.Equal(new NVec4(0.35f, 0.45f, 0.55f, 1f), urpBindings.Values["_Specular0"]);
        Assert.Equal(new NVec4(0.1f, 0.2f, 0.3f, 0f), urpBindings.Values["_DiffuseRemapOffset0"]);
        Assert.True(NVec4.Distance(new NVec4(0.8f, 0.6f, 0.4f, 1f), urpBindings.Values["_DiffuseRemapScale0"]) < 1e-5f);
        Assert.False(urpBindings.Textures["_Control"].Srgb);
        Assert.False(urpBindings.Textures["_Normal0"].Srgb);
        Assert.False(urpBindings.Textures["_Mask0"].Srgb);
        Assert.True(urpBindings.Textures["_Splat0"].Srgb);

        // Verify HDRP terrain with 9 layers composites cleanly with <= 5 distinct terrain samplers.
        var layerPtrs = new List<PPtr<TerrainLayer>>(9) { MakePPtr<TerrainLayer>(sf, 0, layer0.m_PathID) };
        for (int i = 1; i < 9; i++)
        {
            var diff = CreateSolidRgbaTexture2D(sf, 110L + i, $"Diffuse{i}", (byte)(30 + i * 20), (byte)(200 - i * 15), 90, 255);
            var lay = CreateSyntheticTerrainLayer(sf, 310L + i, $"Layer{i}", diff);
            lay.m_TileSize = new Vector2(10f, 10f);
            layerPtrs.Add(MakePPtr<TerrainLayer>(sf, 0, lay.m_PathID));
        }
        var ctrl1 = CreateSolidRgbaTexture2D(sf, 201L, "Control1", 0, 255, 0, 0);
        var ctrl2 = CreateSolidRgbaTexture2D(sf, 202L, "Control2", 255, 0, 0, 0);
        var td9 = CreateSyntheticTerrainData(sf, 51L, "HdrpNineLayer", 3, 3, new Vector3(10f, 5f, 10f), new short[9], [1, 1, 1, 1]);
        td9.m_SplatDatabase.m_TerrainLayers = layerPtrs;
        td9.m_SplatDatabase.m_AlphaTextures =
        [
            MakePPtr<Texture2D>(sf, 0, control0.m_PathID),
            MakePPtr<Texture2D>(sf, 0, ctrl1.m_PathID),
            MakePPtr<Texture2D>(sf, 0, ctrl2.m_PathID)
        ];
        td9.m_SplatDatabase.m_AlphamapResolution = 2;

        var hdrpShader = CreateSyntheticShader(sf, 12L, HdrpTerrainLit.ShaderName);
        var hdrpMat = CreateSyntheticMaterial(sf, 13L, "HdrpTerrainMat", hdrpShader);
        Scene3DTerrainLayerBindings? hdrpBindings = null;
        session.PrepareTerrainMaterial(
            hdrpShader,
            hdrpMat,
            Scene3DShaderPrepareOptions.Default with
            {
                ScenePipeline = RenderPipelineKind.Hdrp,
                ProjectLinearColorSpace = true,
                TerrainMesh = new Scene3DUniqueMesh { MeshIndex = 0, Name = "T9", SourceTerrain = td9 }
            },
            new ShaderPreviewSceneCache(),
            (_, _, opts) =>
            {
                hdrpBindings = opts!.TerrainLayers;
                var pass = new LegacyShaderPreviewPass(HdrpTerrainLit.ShaderName, "Forward", "Forward", [], new ShaderPreviewState(), emptyStage, emptyStage);
                var light = new ShaderPreviewLight(NVec3.UnitY, NVec3.One);
                return new ShaderPreviewScene(
                    HdrpTerrainLit.ShaderName, ShaderPreviewGeometry.Terrain, false, [new ShaderPreviewDraw(pass, light)],
                    NVec3.Zero, [light], new Dictionary<string, NVec4>(hdrpBindings!.Values, StringComparer.Ordinal),
                    new Dictionary<string, ShaderPreviewTexture>(hdrpBindings.Textures, StringComparer.Ordinal),
                    [], BuiltInLightingPass.None, null, new HashSet<string>(StringComparer.Ordinal));
            },
            CancellationToken.None);

        Assert.NotNull(hdrpBindings);
        Assert.Equal(new NVec4(1f, 1f, 0f, 0f), hdrpBindings!.Values["_Splat0_ST"]);
        Assert.False(hdrpBindings.Textures["_Control0"].Srgb);
        Assert.False(hdrpBindings.Textures["_Normal0"].Srgb);
        Assert.False(hdrpBindings.Textures["_Mask0"].Srgb);
        Assert.True(hdrpBindings.Textures.Values.Distinct(ReferenceEqualityComparer.Instance).Count() <= 5);
    }

    private static void VerifyTerrainShaderPreviewDiagonalAndHoles(
        string tempDir,
        short[] heights,
        byte[] holes,
        int resolution,
        Vector3 scale)
    {
        var tdNodes = BuildMinimalTerrainDataTypeTree();
        var tdBytes = EncodeMinimalTerrainDataPayload(layerPathIds: [200L], alphaPathIds: [300L], heights, holes, resolution, scale);
        string tdPath = Path.Combine(tempDir, "terrain_preview.assets");
        File.WriteAllBytes(tdPath, SyntheticSerializedFile.BuildStrippedNativeObjects(
            (int)ClassIDType.TerrainData, new byte[16], [(50L, tdBytes)], out _, unityVersion: "2022.3.62f2"));

        using var am = new AssetsManager { LazyLoading = false };
        am.LoadFiles([tdPath]);
        var tdFile = Assert.Single(am.assetsFileList);
        AttachTypeTree(tdFile, tdNodes, ClassIDType.TerrainData);
        var tdObj = tdFile.ObjectsDic[50L];
        am.ProjectIndex.Arena.AddRecord(
            serializedFileName: tdFile.fileName,
            originalPath: tdFile.originalPath ?? tdPath,
            pathId: 50L,
            name: "PreviewAlignTerrain",
            type: ClassIDType.TerrainData,
            container: string.Empty,
            byteStart: 0L,
            byteSize: tdBytes.Length,
            sourceHash: string.Empty,
            unityVersion: "2022.3.62f2");

        var layerNodes = BuildMinimalTerrainLayerTypeTree();
        var layerBytes = EncodeMinimalTerrainLayerPayload(diffusePathId: 100L);
        string layerPath = Path.Combine(tempDir, "terrain_preview_layer.assets");
        File.WriteAllBytes(layerPath, SyntheticSerializedFile.BuildStrippedNativeObjects(
            (int)ClassIDType.TerrainLayer, new byte[16], [(200L, layerBytes)], out _, unityVersion: "2022.3.62f2"));

        using var layerAm = new AssetsManager { LazyLoading = false };
        layerAm.LoadFiles([layerPath]);
        var layerFile = Assert.Single(layerAm.assetsFileList);
        AttachTypeTree(layerFile, layerNodes, ClassIDType.TerrainLayer);

        var dummyShader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        dummyShader.assetsFile = tdFile;
        dummyShader.version = [2022, 3, 0];

        var values = new Dictionary<string, NVec4>(StringComparer.Ordinal);
        var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal);
        var tex2D = CreateDetachedRgbaTexture2D(2, 2, 200, 180, 120, 255);
        var previewMesh = TerrainShaderPreview.Prepare(
            dummyShader,
            TerrainPreviewPass.Surface,
            values,
            textures,
            resolveAsset: _ => tdObj,
            resolveObject: (_, ptr) => layerFile.ObjectsDic[ptr.m_PathID],
            resolveTexture: (_, _) => tex2D,
            CancellationToken.None,
            out _);

        Assert.NotNull(previewMesh);
        int cells = resolution - 1;
        Assert.Equal((cells * cells - 2) * 6, previewMesh!.Indices.Length);

        // Verify every triangle diagonal connects (gx,gz) to (gx+1,gz+1) (00-11 split).
        for (int t = 0; t < previewMesh.Indices.Length; t += 6)
        {
            uint v0 = previewMesh.Indices[t];
            uint v1 = previewMesh.Indices[t + 1];
            uint v2 = previewMesh.Indices[t + 2];
            uint v3 = previewMesh.Indices[t + 3];
            uint v4 = previewMesh.Indices[t + 4];
            uint v5 = previewMesh.Indices[t + 5];
            Assert.Equal(v0, v3);
            Assert.Equal(v2, v4);
            Assert.Equal(v0 + (uint)resolution + 1u, v2);
            Assert.Equal(v0 + (uint)resolution, v1);
            Assert.Equal(v0 + 1u, v5);
        }
    }

    private static bool TrySampleMeshHeightRh(TerrainMeshData mesh, float rhX, float rhZ, out float heightY, out NVec3 normalRh)
    {
        for (int t = 0; t < mesh.Indices.Length; t += 3)
        {
            var a = ToRh(mesh.Positions[mesh.Indices[t]]);
            var b = ToRh(mesh.Positions[mesh.Indices[t + 2]]);
            var c = ToRh(mesh.Positions[mesh.Indices[t + 1]]);
            if (TryBarycentricXz(a, b, c, rhX, rhZ, out float u, out float v, out float w))
            {
                heightY = u * a.Y + v * b.Y + w * c.Y;
                var n = NVec3.Cross(b - a, c - a);
                if (n.Y < 0f) n = -n;
                normalRh = n.LengthSquared() > 1e-12f ? NVec3.Normalize(n) : NVec3.UnitY;
                return true;
            }
        }
        heightY = 0f;
        normalRh = NVec3.UnitY;
        return false;
    }

    private static bool TrySampleSceneGeometryHeightRh(Scene3DMeshGeometryPayload geom, float rhX, float rhZ, out float heightY, out NVec3 normalRh)
    {
        const int stride = Scene3DMeshGeometryPayload.VertexFloatStride;
        var verts = geom.InterleavedPosNormUv;
        var idxs = geom.Indices;
        for (int t = 0; t < idxs.Length; t += 3)
        {
            int o0 = idxs[t] * stride;
            int o1 = idxs[t + 1] * stride;
            int o2 = idxs[t + 2] * stride;
            var a = new NVec3(verts[o0], verts[o0 + 1], verts[o0 + 2]);
            var b = new NVec3(verts[o1], verts[o1 + 1], verts[o1 + 2]);
            var c = new NVec3(verts[o2], verts[o2 + 1], verts[o2 + 2]);
            if (TryBarycentricXz(a, b, c, rhX, rhZ, out float u, out float v, out float w))
            {
                heightY = u * a.Y + v * b.Y + w * c.Y;
                var n = NVec3.Cross(b - a, c - a);
                if (n.Y < 0f) n = -n;
                normalRh = n.LengthSquared() > 1e-12f ? NVec3.Normalize(n) : NVec3.UnitY;
                return true;
            }
        }
        heightY = 0f;
        normalRh = NVec3.UnitY;
        return false;
    }

    private static bool TryBarycentricXz(NVec3 a, NVec3 b, NVec3 c, float px, float pz, out float u, out float v, out float w)
    {
        float v0x = b.X - a.X, v0z = b.Z - a.Z;
        float v1x = c.X - a.X, v1z = c.Z - a.Z;
        float v2x = px - a.X, v2z = pz - a.Z;
        float det = v0x * v1z - v1x * v0z;
        if (MathF.Abs(det) < 1e-10f)
        {
            u = v = w = 0f;
            return false;
        }
        float invDet = 1f / det;
        v = (v2x * v1z - v1x * v2z) * invDet;
        w = (v0x * v2z - v2x * v0z) * invDet;
        u = 1f - v - w;
        return u >= -1e-5f && v >= -1e-5f && w >= -1e-5f;
    }

    private static NVec3 ToRh(Vector3 lh) => new(-lh.X, lh.Y, lh.Z);
    private static NVec3 ToNumerics(Vector3 v) => new(v.X, v.Y, v.Z);

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager am, string fileName, string unityVersion)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sf, new object());
        sf.assetsManager = am;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = fileName;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.m_Externals = [];
        sf.m_Types = [];
        sf.m_Objects = [];
        sf.Objects = [];
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.SetVersion(unityVersion);
        am.assetsFileList.Add(sf);
        return sf;
    }

    private static T CreateSyntheticObject<T>(SerializedFile sf, long pathId, ClassIDType classId) where T : AssetStudio.Object
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = classId;
        obj.version = sf.version;
        sf.ObjectsDic[pathId] = obj;
        return obj;
    }

    private static TerrainData CreateSyntheticTerrainData(
        SerializedFile sf,
        long pathId,
        string name,
        int width,
        int height,
        Vector3 scale,
        short[] heights,
        byte[]? holes = null)
    {
        var td = CreateSyntheticObject<TerrainData>(sf, pathId, ClassIDType.TerrainData);
        td.m_Name = name;
        td.m_SplatDatabase = new TerrainSplatDatabase();
        td.m_DetailDatabase = new TerrainDetailDatabase();
        td.m_Heightmap = new TerrainHeightmap
        {
            m_Width = width,
            m_Height = height,
            m_Resolution = Math.Max(width, height),
            m_Scale = scale,
            m_Heights = heights,
            m_Holes = holes ?? []
        };
        return td;
    }

    private static TerrainLayer CreateSyntheticTerrainLayer(SerializedFile sf, long pathId, string name, Texture2D diffuse)
    {
        var layer = CreateSyntheticObject<TerrainLayer>(sf, pathId, ClassIDType.TerrainLayer);
        layer.m_Name = name;
        layer.m_DiffuseTexture = MakePPtr<Texture2D>(sf, 0, diffuse.m_PathID);
        layer.m_NormalMapTexture = MakePPtr<Texture2D>(sf, 0, 0L);
        layer.m_MaskMapTexture = MakePPtr<Texture2D>(sf, 0, 0L);
        layer.m_TileSize = new Vector2(10f, 10f);
        layer.m_TileOffset = Vector2.Zero;
        layer.m_DiffuseRemapMax = new Vector4(1f, 1f, 1f, 1f);
        layer.m_MaskMapRemapMax = new Vector4(1f, 1f, 1f, 1f);
        layer.m_NormalScale = 1f;
        return layer;
    }

    private static Texture2D CreateSolidRgbaTexture2D(SerializedFile sf, long pathId, string name, byte r, byte g, byte b, byte a)
    {
        var tex = CreateSyntheticObject<Texture2D>(sf, pathId, ClassIDType.Texture2D);
        PopulateTexture2D(tex, name, 2, 2, r, g, b, a);
        return tex;
    }

    private static Texture2D CreateDetachedRgbaTexture2D(int width, int height, byte r, byte g, byte b, byte a)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.type = ClassIDType.Texture2D;
        tex.version = [2022, 3, 0];
        PopulateTexture2D(tex, "DetachedTex", width, height, r, g, b, a);
        return tex;
    }

    private static void PopulateTexture2D(Texture2D tex, string name, int width, int height, byte r, byte g, byte b, byte a)
    {
        tex.m_Name = name;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        var px = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            px[i * 4 + 0] = r;
            px[i * 4 + 1] = g;
            px[i * 4 + 2] = b;
            px[i * 4 + 3] = a;
        }
        tex.image_data = new ResourceReader(px);
        tex.m_TextureSettings = new GLTextureSettings();
        tex.m_StreamData = new StreamingInfo();
    }

    private static Shader CreateSyntheticShader(SerializedFile sf, long pathId, string shaderName)
    {
        var shader = CreateSyntheticObject<Shader>(sf, pathId, ClassIDType.Shader);
        shader.m_Name = shaderName;
        var parsed = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        parsed.m_Name = shaderName;
        parsed.m_Dependencies = [];
        parsed.m_SubShaders = [];
        shader.m_ParsedForm = parsed;
        shader.m_Dependencies = [];
        return shader;
    }

    private static Material CreateSyntheticMaterial(SerializedFile sf, long pathId, string name, Shader shader)
    {
        var mat = CreateSyntheticObject<Material>(sf, pathId, ClassIDType.Material);
        mat.m_Name = name;
        mat.m_Shader = MakePPtr<Shader>(sf, 0, shader.m_PathID);
        mat.m_SavedProperties = new UnityPropertySheet();
        mat.m_ValidKeywords = [];
        mat.m_InvalidKeywords = [];
        return mat;
    }

    private static PPtr<T> MakePPtr<T>(SerializedFile sf, int fileId, long pathId) where T : AssetStudio.Object =>
        new(fileId, pathId, sf);

    private static void AttachTypeTree(SerializedFile sf, List<TypeTreeNode> nodes, ClassIDType classId)
    {
        typeof(SerializedFile)
            .GetField("m_EnableTypeTree", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sf, true);
        var tree = new TypeTree { m_Nodes = nodes };
        if (sf.m_Types.Count > 0)
        {
            foreach (var existing in sf.m_Types)
            {
                if (existing.classID == (int)classId)
                {
                    existing.m_Type = tree;
                }
            }
        }
        else
        {
            sf.m_Types.Add(new SerializedType
            {
                classID = (int)classId,
                m_Type = tree
            });
        }
    }

    private static TypeTreeNode Node(int level, string type, string name, int byteSize = -1, int metaFlag = 0) => new()
    {
        m_Level = level,
        m_Type = type,
        m_Name = name,
        m_ByteSize = byteSize,
        m_MetaFlag = metaFlag
    };

    private static List<TypeTreeNode> BuildMinimalTerrainDataTypeTree() =>
    [
        Node(0, "TerrainData", "Base"),
        Node(1, "TerrainSplatDatabase", "m_SplatDatabase"),
        Node(2, "vector", "m_TerrainLayers"),
        Node(3, "Array", "Array", metaFlag: 0x4000),
        Node(4, "int", "size", 4),
        Node(4, "PPtr<TerrainLayer>", "data", 12),
        Node(5, "int", "m_FileID", 4),
        Node(5, "SInt64", "m_PathID", 8),
        Node(2, "vector", "m_AlphaTextures"),
        Node(3, "Array", "Array", metaFlag: 0x4000),
        Node(4, "int", "size", 4),
        Node(4, "PPtr<Texture2D>", "data", 12),
        Node(5, "int", "m_FileID", 4),
        Node(5, "SInt64", "m_PathID", 8),
        Node(1, "TerrainHeightmap", "m_Heightmap"),
        Node(2, "vector", "m_Heights"),
        Node(3, "Array", "Array", metaFlag: 0x4000),
        Node(4, "int", "size", 4),
        Node(4, "short", "data", 2),
        Node(2, "vector", "m_Holes"),
        Node(3, "Array", "Array", metaFlag: 0x4000),
        Node(4, "int", "size", 4),
        Node(4, "UInt8", "data", 1),
        Node(2, "int", "m_Resolution", 4),
        Node(2, "Vector3f", "m_Scale", 12),
        Node(3, "float", "x", 4),
        Node(3, "float", "y", 4),
        Node(3, "float", "z", 4)
    ];

    private static List<TypeTreeNode> BuildMinimalTerrainLayerTypeTree() =>
    [
        Node(0, "TerrainLayer", "Base"),
        Node(1, "PPtr<Texture2D>", "m_DiffuseTexture", 12),
        Node(2, "int", "m_FileID", 4),
        Node(2, "SInt64", "m_PathID", 8),
        Node(1, "PPtr<Texture2D>", "m_NormalMapTexture", 12),
        Node(2, "int", "m_FileID", 4),
        Node(2, "SInt64", "m_PathID", 8),
        Node(1, "Vector2f", "m_TileSize", 8),
        Node(2, "float", "x", 4),
        Node(2, "float", "y", 4),
        Node(1, "Vector2f", "m_TileOffset", 8),
        Node(2, "float", "x", 4),
        Node(2, "float", "y", 4),
        Node(1, "float", "m_Metallic", 4),
        Node(1, "float", "m_Smoothness", 4)
    ];

    private static byte[] EncodeMinimalTerrainDataPayload(
        long[] layerPathIds,
        long[] alphaPathIds,
        short[] heights,
        byte[] holes,
        int resolution,
        Vector3 scale)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(layerPathIds.Length);
        foreach (long id in layerPathIds) { bw.Write(0); bw.Write(id); }
        AlignStream(bw);

        bw.Write(alphaPathIds.Length);
        foreach (long id in alphaPathIds) { bw.Write(0); bw.Write(id); }
        AlignStream(bw);

        bw.Write(heights.Length);
        foreach (short h in heights) bw.Write(h);
        AlignStream(bw);

        bw.Write(holes.Length);
        bw.Write(holes);
        AlignStream(bw);

        bw.Write(resolution);
        bw.Write(scale.X);
        bw.Write(scale.Y);
        bw.Write(scale.Z);
        return ms.ToArray();
    }

    private static byte[] EncodeMinimalTerrainLayerPayload(long diffusePathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0); bw.Write(diffusePathId);
        bw.Write(0); bw.Write(0L);
        bw.Write(4f); bw.Write(4f);
        bw.Write(0f); bw.Write(0f);
        bw.Write(0f);
        bw.Write(0.5f);
        return ms.ToArray();
    }

    private static void AlignStream(BinaryWriter bw)
    {
        long rem = bw.BaseStream.Position % 4;
        if (rem != 0)
        {
            for (long i = 0; i < 4 - rem; i++) bw.Write((byte)0);
        }
    }
}
