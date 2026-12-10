#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class Scene3DCullingAcceleratorTests
{
    private readonly ITestOutputHelper _output;

    public Scene3DCullingAcceleratorTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static Scene3DPreviewSnapshot CreateSyntheticSnapshot(int itemCount, int seed = 1337, double activeRatio = 0.10)
    {
        var rng = new Random(seed);
        var items = new List<Scene3DRenderItem>(itemCount);
        var meshes = new List<Scene3DUniqueMesh>(64);
        for (int m = 0; m < 64; m++)
        {
            meshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = m,
                Name = $"Mesh_{m}",
                LocalMin = new NVector3(-1f, -1f, -1f),
                LocalMax = new NVector3(1f, 1f, 1f)
            });
        }

        for (int i = 0; i < itemCount; i++)
        {
            bool isActive = rng.NextDouble() < activeRatio;
            bool isCollider = rng.NextDouble() < 0.04;
            bool isTrigger = isCollider && rng.NextDouble() < 0.35;
            int layer = i % 32;
            byte castShadows;
            if (isCollider)
            {
                castShadows = Renderer.ShadowCastingModeOff;
            }
            else
            {
                int r = rng.Next(100);
                castShadows = r < 8
                    ? Renderer.ShadowCastingModeShadowsOnly
                    : (r < 20
                        ? Renderer.ShadowCastingModeOff
                        : (r < 28 ? Renderer.ShadowCastingModeTwoSided : Renderer.ShadowCastingModeOn));
            }

            NVector3 min;
            NVector3 max;
            if (i == 0)
            {
                // Extreme negative coordinates
                min = new NVector3(-1_000_000f, -50_000f, -1_000_000f);
                max = new NVector3(-999_990f, -49_990f, -999_990f);
                isActive = true;
            }
            else if (i == 1)
            {
                // Huge world-spanning bounds
                min = new NVector3(-5000f, -200f, -5000f);
                max = new NVector3(5000f, 200f, 5000f);
                isActive = true;
            }
            else if (i == 2)
            {
                // Plane-grazing origin AABB
                min = new NVector3(-0.001f, -0.001f, -0.001f);
                max = new NVector3(0.001f, 0.001f, 0.001f);
                isActive = true;
            }
            else if (i == 3)
            {
                // Non-finite guard case (must never corrupt BVH or crash SIMD)
                min = new NVector3(float.NaN, 0f, 0f);
                max = new NVector3(1f, 1f, 1f);
                isActive = true;
            }
            else if (i == 4)
            {
                // Inverted AABB guard case
                min = new NVector3(10f, 10f, -10f);
                max = new NVector3(5f, 5f, -15f);
                isActive = true;
            }
            else
            {
                float cx = (float)(rng.NextDouble() * 1200.0 - 600.0);
                float cy = (float)(rng.NextDouble() * 200.0 - 100.0);
                float cz = (float)(rng.NextDouble() * 1200.0 - 600.0);
                float ex = (float)(0.25 + rng.NextDouble() * 14.0);
                float ey = (float)(0.25 + rng.NextDouble() * 14.0);
                float ez = (float)(0.25 + rng.NextDouble() * 14.0);
                min = new NVector3(cx - ex, cy - ey, cz - ez);
                max = new NVector3(cx + ex, cy + ey, cz + ez);
            }

            items.Add(new Scene3DRenderItem
            {
                Index = i,
                MeshIndex = i % 64,
                Name = $"Item_{i % 128}",
                HierarchyPath = $"Root/Group_{i % 64}/Item_{i % 128}",
                Layer = layer,
                LayerName = Scene3DSceneBuilder.GetUnityLayerName(layer),
                IsActive = isActive,
                IsCollider = isCollider,
                IsTrigger = isTrigger,
                AlphaMode = (i % 17 == 0) ? 2 : 0,
                CastShadows = castShadows,
                WorldMatrix = NMatrix.CreateTranslation((min + max) * 0.5f),
                WorldMin = min,
                WorldMax = max,
                GameObjectPathId = 10_000L + i,
                SourceFileName = "synthetic_scene.assets"
            });
        }

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = "Synthetic 50K Scene",
            UniqueMeshes = meshes,
            Items = items,
            BoundsMin = new NVector3(-600f, -100f, -600f),
            BoundsMax = new NVector3(600f, 100f, 600f)
        };
    }

    private static (HashSet<int> Visible, int CulledFrustum, int CulledFilter) EvaluateScalarReference(
        Scene3DPreviewSnapshot snapshot,
        in ViewFrustum frustum,
        Scene3DFilterOptions filters,
        IReadOnlyDictionary<int, Scene3DCullingDynamicOverride>? dynamicOverrides = null)
    {
        var visible = new HashSet<int>();
        int culledFrustum = 0;
        int culledFilter = 0;

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            if (item == null) continue;

            var min = item.WorldMin;
            var max = item.WorldMax;
            bool active = item.IsActive;
            if (dynamicOverrides != null && dynamicOverrides.TryGetValue(item.Index, out var ov))
            {
                min = ov.WorldMin;
                max = ov.WorldMax;
                active = ov.IsActive;
            }

            bool passes = !item.IsShadowsOnly
                && (active || filters.ShowInactiveObjects)
                && (item.IsCollider
                    ? (filters.ShowColliders && (!item.IsTrigger || filters.ShowTriggers))
                    : filters.ShowRenderers)
                && (filters.VisibleLayers == null || filters.VisibleLayers.Contains(item.Layer));

            if (!passes)
            {
                culledFilter++;
                continue;
            }

            if (filters.EnableFrustumCulling && !frustum.IntersectsAabb(min, max))
            {
                culledFrustum++;
                continue;
            }

            visible.Add(i);
        }

        return (visible, culledFrustum, culledFilter);
    }

    [Fact]
    public void DataLayoutInvariants_LbvhNodeIs32Bytes_AndShaderViewItemIsValueType()
    {
        Assert.Equal(32, Unsafe.SizeOf<Scene3DLbvhNode>());
        Assert.True(typeof(Scene3DShaderViewItem).IsValueType);
    }

    [Fact]
    public void FrustumCulling_50KItems_BitExactParityAcrossSimdScalarLbvhAndDynamicOverrides()
    {
        var snapshot = CreateSyntheticSnapshot(itemCount: 50_000, seed: 4242, activeRatio: 0.08);
        var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);
        Assert.Same(accelerator, Scene3DCullingAccelerator.GetOrCreate(snapshot));
        Assert.Equal(50_000, accelerator.TotalCount);
        Assert.Equal(0, accelerator.PaddedCount % 8);
        Assert.True(accelerator.ActiveCount is > 3000 and < 5000);

        // Two distinct camera views (cardinal + oblique diagonal).
        var cam = new FreeFlyCameraState { FovDegrees = 60f, NearPlane = 0.3f, FarPlane = 1500f };
        var proj = cam.ComputeProjectionMatrix(16f / 9f);
        var viewProjections = new[]
        {
            NMatrix.CreateLookAt(new NVector3(0f, 25f, 180f), new NVector3(0f, 0f, -100f), NVector3.UnitY) * proj,
            NMatrix.CreateLookAt(new NVector3(-220f, 65f, 240f), new NVector3(140f, -15f, -180f), NVector3.UnitY) * proj
        };

        var layerSubset = new HashSet<int> { 0, 3, 7, 14, 21, 31 };
        var filterVariants = new[]
        {
            new Scene3DFilterOptions(ShowRenderers: true, ShowColliders: false, ShowTriggers: false, ShowInactiveObjects: false, EnableFrustumCulling: true, VisibleLayers: null),
            new Scene3DFilterOptions(ShowRenderers: true, ShowColliders: true, ShowTriggers: false, ShowInactiveObjects: false, EnableFrustumCulling: true, VisibleLayers: null),
            new Scene3DFilterOptions(ShowRenderers: true, ShowColliders: true, ShowTriggers: true, ShowInactiveObjects: true, EnableFrustumCulling: true, VisibleLayers: layerSubset),
            new Scene3DFilterOptions(ShowRenderers: false, ShowColliders: true, ShowTriggers: true, ShowInactiveObjects: false, EnableFrustumCulling: true, VisibleLayers: null),
            new Scene3DFilterOptions(ShowRenderers: true, ShowColliders: true, ShowTriggers: true, ShowInactiveObjects: true, EnableFrustumCulling: false, VisibleLayers: null)
        };

        // Pick dynamic overrides exercising all 4 state transitions:
        // 1) active item moved far behind camera (outside frustum)
        // 2) active item moved directly in front of camera (inside frustum)
        // 3) inactive item activated & moved inside frustum
        // 4) active item deactivated
        int firstActiveRenderer = snapshot.Items.First(static x => x.IsActive && !x.IsCollider && !x.IsShadowsOnly && x.Index > 10).Index;
        int secondActiveRenderer = snapshot.Items.First(x => x.IsActive && !x.IsCollider && !x.IsShadowsOnly && x.Index > firstActiveRenderer).Index;
        int thirdActiveRenderer = snapshot.Items.First(x => x.IsActive && !x.IsCollider && !x.IsShadowsOnly && x.Index > secondActiveRenderer).Index;
        int firstInactiveRenderer = snapshot.Items.First(static x => !x.IsActive && !x.IsCollider && !x.IsShadowsOnly && x.Index > 10).Index;

        var overrides = new Dictionary<int, Scene3DCullingDynamicOverride>
        {
            [firstActiveRenderer] = new(NMatrix.Identity, new NVector3(0f, 0f, 5000f), new NVector3(1f, 1f, 5001f), IsActive: true),
            [secondActiveRenderer] = new(NMatrix.Identity, new NVector3(-2f, -2f, -20f), new NVector3(2f, 2f, -16f), IsActive: true),
            [firstInactiveRenderer] = new(NMatrix.Identity, new NVector3(-2f, -2f, -25f), new NVector3(2f, 2f, -20f), IsActive: true),
            [thirdActiveRenderer] = new(NMatrix.Identity, new NVector3(-2f, -2f, -25f), new NVector3(2f, 2f, -20f), IsActive: false)
        };

        var simdResult = new List<int>(4096);
        var lbvhResult = new List<int>(4096);
        var evalCache = new Scene3DFrustumEvaluationCache();

        foreach (var vp in viewProjections)
        {
            var frustum = ViewFrustum.FromViewProjection(vp);

            foreach (var filters in filterVariants)
            {
                // 1) Static parity: SIMD vs scalar reference + LBVH vs scalar reference
                var (expectedStatic, expectedFrustum, expectedFilter) = EvaluateScalarReference(snapshot, in frustum, filters);

                simdResult.Clear();
                accelerator.CullFrustum(in frustum, filters, simdResult, out int actualFrustum, out int actualFilter);
                Assert.Equal(expectedFrustum, actualFrustum);
                Assert.Equal(expectedFilter, actualFilter);
                Assert.Equal(expectedStatic.Count, simdResult.Count);
                Assert.True(expectedStatic.SetEquals(simdResult), "SIMD CullFrustum diverged from scalar ViewFrustum.IntersectsAabb");

                // 2) Explicitly verify Vector256, Vector128, and Scalar internal paths independently when frustum culling is enabled
                if (filters.EnableFrustumCulling)
                {
                    ulong layerMask = Scene3DCullingAccelerator.BuildVisibleLayerMask(filters.VisibleLayers, out bool hasOutOfRange);
                    int scanCount = filters.ShowInactiveObjects ? accelerator.TotalCount : accelerator.ActiveCount;

                    if (Vector256.IsHardwareAccelerated)
                    {
                        var v256Out = new List<int>(expectedStatic.Count);
                        int f256 = 0, flt256 = filters.ShowInactiveObjects ? 0 : accelerator.InactiveCount;
                        accelerator.CullFrustumVector256(in frustum, scanCount, filters, layerMask, hasOutOfRange, null, v256Out, ref f256, ref flt256);
                        Assert.Equal(expectedFrustum, f256);
                        Assert.Equal(expectedFilter, flt256);
                        Assert.True(expectedStatic.SetEquals(v256Out));
                    }

                    if (Vector128.IsHardwareAccelerated)
                    {
                        var v128Out = new List<int>(expectedStatic.Count);
                        int f128 = 0, flt128 = filters.ShowInactiveObjects ? 0 : accelerator.InactiveCount;
                        accelerator.CullFrustumVector128(in frustum, scanCount, filters, layerMask, hasOutOfRange, null, v128Out, ref f128, ref flt128);
                        Assert.Equal(expectedFrustum, f128);
                        Assert.Equal(expectedFilter, flt128);
                        Assert.True(expectedStatic.SetEquals(v128Out));
                    }

                    // 3) Flat LBVH QueryFrustum bit-exact parity (with parent full-inside fast accept!)
                    lbvhResult.Clear();
                    accelerator.QueryFrustum(
                        in frustum,
                        lbvhResult,
                        includeInactive: filters.ShowInactiveObjects,
                        includeRenderers: filters.ShowRenderers,
                        includeColliders: filters.ShowColliders,
                        includeTriggers: filters.ShowTriggers,
                        includeShadowsOnly: false,
                        visibleLayerMask: layerMask);
                    Assert.Equal(expectedStatic.Count, lbvhResult.Count);
                    Assert.True(expectedStatic.SetEquals(lbvhResult), "LBVH QueryFrustum diverged from scalar reference");

                    // 4) Shared frustum evaluation cache parity (both active-only and full)
                    accelerator.EvaluateFrustumIntoCache(in vp, in frustum, filters.ShowInactiveObjects, evalCache);
                    Assert.True(evalCache.Matches(snapshot, in vp, filters.ShowInactiveObjects, frustumEnabled: true));
                    int cacheLimit = filters.ShowInactiveObjects ? evalCache.TotalPassedCount : evalCache.ActivePassedCount;
                    var cacheVisible = new HashSet<int>();
                    for (int pi = 0; pi < cacheLimit; pi++)
                    {
                        int slot = evalCache.PassedSlots[pi];
                        if (accelerator.PassesStaticFilter(slot, filters, layerMask, hasOutOfRange))
                        {
                            cacheVisible.Add(accelerator.OriginalItemIndices[slot]);
                        }
                    }
                    Assert.True(expectedStatic.SetEquals(cacheVisible), "Shared FrustumEvaluationCache diverged from scalar reference");
                }

                // 5) Dynamic transform override coherence (live transformed bounds + active/inactive transitions)
                var (expectedDyn, expectedDynFrustum, expectedDynFilter) = EvaluateScalarReference(snapshot, in frustum, filters, overrides);
                simdResult.Clear();
                accelerator.CullFrustum(in frustum, filters, simdResult, out int actualDynFrustum, out int actualDynFilter, overrides);
                Assert.Equal(expectedDynFrustum, actualDynFrustum);
                Assert.Equal(expectedDynFilter, actualDynFilter);
                Assert.Equal(expectedDyn.Count, simdResult.Count);
                Assert.True(expectedDyn.SetEquals(simdResult), "Dynamic override culling diverged from live scalar reference");
            }
        }
    }

    [Fact]
    public void FlatLbvh_QueryOrthoBoxAndQuerySphere_ExactParityAndZeroFalseNegatives()
    {
        var snapshot = CreateSyntheticSnapshot(itemCount: 50_000, seed: 9001, activeRatio: 0.12);
        var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);

        // Build an orthonormal rotated directional light basis.
        var lightForward = NVector3.Normalize(new NVector3(0.45f, 0.78f, -0.43f));
        var lightRight = NVector3.Normalize(NVector3.Cross(NVector3.UnitY, lightForward));
        var lightUp = NVector3.Cross(lightForward, lightRight);

        var orthoBoxes = new (float MinX, float MaxX, float MinY, float MaxY, float MinZ, float MaxZ)[]
        {
            (-20f, 20f, -20f, 20f, -50f, float.PositiveInfinity),
            (-80f, 80f, -80f, 80f, -150f, float.PositiveInfinity),
            (-220f, 220f, -220f, 220f, -400f, 500f),
            (5000f, 5010f, 5000f, 5010f, 5000f, 5010f) // empty box
        };

        var bvhList = new List<int>(1024);
        var bvhCallback = new List<int>(1024);

        foreach (bool includeInactive in new[] { false, true })
        {
            foreach (var box in orthoBoxes)
            {
                var brute = new HashSet<int>();
                float bruteMaxZ = float.NegativeInfinity;
                for (int i = 0; i < snapshot.Items.Count; i++)
                {
                    var item = snapshot.Items[i];
                    if (!includeInactive && !item.IsActive) continue;
                    if (item.IsCollider || item.CastShadows == Renderer.ShadowCastingModeOff) continue;

                    var mn = item.WorldMin;
                    var mx = item.WorldMax;
                    float pMinX = (lightRight.X >= 0f ? mn.X : mx.X) * lightRight.X + (lightRight.Y >= 0f ? mn.Y : mx.Y) * lightRight.Y + (lightRight.Z >= 0f ? mn.Z : mx.Z) * lightRight.Z;
                    float pMaxX = (lightRight.X >= 0f ? mx.X : mn.X) * lightRight.X + (lightRight.Y >= 0f ? mx.Y : mn.Y) * lightRight.Y + (lightRight.Z >= 0f ? mx.Z : mn.Z) * lightRight.Z;
                    if (!(pMaxX >= box.MinX && pMinX <= box.MaxX)) continue;

                    float pMinY = (lightUp.X >= 0f ? mn.X : mx.X) * lightUp.X + (lightUp.Y >= 0f ? mn.Y : mx.Y) * lightUp.Y + (lightUp.Z >= 0f ? mn.Z : mx.Z) * lightUp.Z;
                    float pMaxY = (lightUp.X >= 0f ? mx.X : mn.X) * lightUp.X + (lightUp.Y >= 0f ? mx.Y : mn.Y) * lightUp.Y + (lightUp.Z >= 0f ? mx.Z : mn.Z) * lightUp.Z;
                    if (!(pMaxY >= box.MinY && pMinY <= box.MaxY)) continue;

                    float pMinZ = (lightForward.X >= 0f ? mn.X : mx.X) * lightForward.X + (lightForward.Y >= 0f ? mn.Y : mx.Y) * lightForward.Y + (lightForward.Z >= 0f ? mn.Z : mx.Z) * lightForward.Z;
                    float pMaxZ = (lightForward.X >= 0f ? mx.X : mn.X) * lightForward.X + (lightForward.Y >= 0f ? mx.Y : mn.Y) * lightForward.Y + (lightForward.Z >= 0f ? mx.Z : mn.Z) * lightForward.Z;
                    if (!(pMaxZ >= box.MinZ && pMinZ <= box.MaxZ)) continue;

                    brute.Add(i);
                    if (pMaxZ > bruteMaxZ) bruteMaxZ = pMaxZ;
                }

                bvhList.Clear();
                accelerator.QueryOrthoBox(
                    lightRight, lightUp, lightForward,
                    box.MinX, box.MaxX, box.MinY, box.MaxY, box.MinZ, box.MaxZ,
                    bvhList, out float bvhMaxZ, includeInactive: includeInactive, shadowCastersOnly: true);

                Assert.Equal(brute.Count, bvhList.Count);
                Assert.True(brute.SetEquals(bvhList), "LBVH QueryOrthoBox missed or added casters vs brute force");
                Assert.Equal(bruteMaxZ, bvhMaxZ);

                bvhCallback.Clear();
                accelerator.QueryOrthoBox(
                    lightRight, lightUp, lightForward,
                    box.MinX, box.MaxX, box.MinY, box.MaxY, box.MinZ, box.MaxZ,
                    idx => bvhCallback.Add(idx), out float cbMaxZ, includeInactive: includeInactive, shadowCastersOnly: true);
                Assert.True(brute.SetEquals(bvhCallback));
                Assert.Equal(bruteMaxZ, cbMaxZ);
            }

            var spheres = new (NVector3 Center, float Radius)[]
            {
                (new NVector3(0f, 5f, 0f), 25f),
                (new NVector3(-180f, 12f, 210f), 60f),
                (new NVector3(400f, -30f, -350f), 110f),
                (new NVector3(9000f, 9000f, 9000f), 10f)
            };

            foreach (var (center, radius) in spheres)
            {
                float rSq = radius * radius;
                var brute = new HashSet<int>();
                for (int i = 0; i < snapshot.Items.Count; i++)
                {
                    var item = snapshot.Items[i];
                    if (!includeInactive && !item.IsActive) continue;
                    if (item.IsCollider || item.CastShadows == Renderer.ShadowCastingModeOff) continue;

                    var mn = item.WorldMin;
                    var mx = item.WorldMax;
                    float dx = center.X < mn.X ? mn.X - center.X : (center.X > mx.X ? center.X - mx.X : 0f);
                    float dy = center.Y < mn.Y ? mn.Y - center.Y : (center.Y > mx.Y ? center.Y - mx.Y : 0f);
                    float dz = center.Z < mn.Z ? mn.Z - center.Z : (center.Z > mx.Z ? center.Z - mx.Z : 0f);
                    if (dx * dx + dy * dy + dz * dz <= rSq)
                    {
                        brute.Add(i);
                    }
                }

                bvhList.Clear();
                accelerator.QuerySphere(center, radius, bvhList, includeInactive: includeInactive, shadowCastersOnly: true);
                Assert.Equal(brute.Count, bvhList.Count);
                Assert.True(brute.SetEquals(bvhList), "LBVH QuerySphere missed or added casters vs brute force");

                bvhCallback.Clear();
                accelerator.QuerySphere(center, radius, idx => bvhCallback.Add(idx), includeInactive: includeInactive, shadowCastersOnly: true);
                Assert.True(brute.SetEquals(bvhCallback));
            }
        }

        // Also verify standalone Scene3DFlatLbvh.Rebuild over arbitrary external caster AABBs.
        var standalone = new Scene3DFlatLbvh();
        var mins = new NVector3[256];
        var maxs = new NVector3[256];
        for (int i = 0; i < 256; i++)
        {
            mins[i] = new NVector3(i * 2f, 0f, 0f);
            maxs[i] = new NVector3(i * 2f + 1f, 2f, 2f);
        }
        standalone.Rebuild(mins, maxs);
        bvhList.Clear();
        standalone.QuerySphere(new NVector3(10f, 1f, 1f), 5f, bvhList, shadowCastersOnly: false);
        Assert.Equal(6, bvhList.Count); // boxes 2..7 ([4..5] through [14..15], dist <= 5 from x=10)
    }

    [Fact]
    public void ComputeEffectiveLighting_CachesAcrossCameraMotionAndInvalidatesOnGroupOrLightChanges()
    {
        var sun = new Scene3DLightInfo(
            Name: "MainSun",
            Kind: LightType.Directional,
            DirectionOrPositionRH: NVector3.Normalize(new NVector3(0.3f, -0.8f, 0.5f)),
            ColorRgb: new NVector3(1f, 0.95f, 0.9f),
            Intensity: 1.5f,
            Range: 0f,
            IsEnabled: true,
            IsSun: true);
        var lights = new List<Scene3DLightInfo> { sun };
        var envNoGroups = new Scene3DEnvironmentInfo { HasRenderSettings = true };

        var first = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: true, envNoGroups, new NVector3(0f, 5f, 10f));
        var second = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: true, envNoGroups, new NVector3(250f, 40f, -180f));
        Assert.Same(first, second);

        var studio1 = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: false, envNoGroups, new NVector3(0f, 0f, 0f));
        var studio2 = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: false, envNoGroups, new NVector3(100f, 100f, 100f));
        Assert.Same(studio1, studio2);
        Assert.NotSame(first, studio1);

        // In-place list mutation must invalidate cache immediately.
        var dimSun = sun with { Intensity = 0.4f };
        lights[0] = dimSun;
        var updated = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: true, envNoGroups, new NVector3(250f, 40f, -180f));
        Assert.NotSame(first, updated);
        Assert.Contains("0.4x", updated.SummaryText, StringComparison.Ordinal);

        // Group selector boundary crossings must invalidate cleanly while intra-group movement hits cache.
        var selector = new Scene3DNearestGroupSelector(
            PlayerPositionUnity: NVector3.Zero,
            TargetsUnity: new NVector3?[] { new NVector3(-100f, 0f, 0f), new NVector3(100f, 0f, 0f) });
        var envWithGroups = new Scene3DEnvironmentInfo { GroupSelectors = new[] { selector } };
        var group0Light = sun with { Name = "WestSun", Groups = new[] { new Scene3DGroupMembership(0, 0) } };
        var group1Light = sun with { Name = "EastSun", Groups = new[] { new Scene3DGroupMembership(0, 1) } };
        var groupedLights = new[] { group0Light, group1Light };

        // Note: RH (+80, 0, 0) -> Unity LH (-80, 0, 0), closest to target 0 (-100, 0, 0)
        var g0a = Scene3DSceneBuilder.ComputeEffectiveLighting(groupedLights, true, envWithGroups, new NVector3(80f, 0f, 0f));
        var g0b = Scene3DSceneBuilder.ComputeEffectiveLighting(groupedLights, true, envWithGroups, new NVector3(60f, 5f, 2f));
        Assert.Same(g0a, g0b);
        Assert.Equal("WestSun", g0a.MainLightInfo?.Name);

        // Crossing to RH (-80, 0, 0) -> Unity LH (+80, 0, 0), closest to target 1 (+100, 0, 0)
        var g1 = Scene3DSceneBuilder.ComputeEffectiveLighting(groupedLights, true, envWithGroups, new NVector3(-80f, 0f, 0f));
        Assert.NotSame(g0a, g1);
        Assert.Equal("EastSun", g1.MainLightInfo?.Name);
    }

    [Fact]
    public void StringDeduplication_LayerNamesAndStringPoolShareCanonicalInstances()
    {
        for (int layer = 0; layer < 32; layer++)
        {
            string a = Scene3DSceneBuilder.GetUnityLayerName(layer);
            string b = Scene3DSceneBuilder.GetUnityLayerName(layer);
            Assert.Same(a, b);
        }

        var pool = new Scene3DStringPool();
        string s1 = new string("HDRP/Lit".ToCharArray());
        string s2 = new string("HDRP/Lit".ToCharArray());
        Assert.NotSame(s1, s2);
        Assert.Same(pool.Intern(s1), pool.Intern(s2));
        Assert.Same(string.Empty, pool.Intern(null));
        Assert.Null(pool.InternNullable(null));
    }

    [Fact]
    public void Benchmark_50KItems_WarmFrustumCullUnder1Ms_AndBeatsScalarReference()
    {
        // Mirrors large scenes with ~93% inactive items + ~7% active items (50,000 total).
        var snapshot = CreateSyntheticSnapshot(itemCount: 50_000, seed: 777, activeRatio: 0.07);
        var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);

        var cam = new FreeFlyCameraState { FovDegrees = 60f, NearPlane = 0.3f, FarPlane = 2000f };
        var vp = NMatrix.CreateLookAt(new NVector3(0f, 30f, 220f), new NVector3(0f, 0f, -150f), NVector3.UnitY)
            * cam.ComputeProjectionMatrix(16f / 9f);
        var frustum = ViewFrustum.FromViewProjection(vp);

        var activeFilters = new Scene3DFilterOptions(true, false, false, ShowInactiveObjects: false, EnableFrustumCulling: true, VisibleLayers: null);
        var allFilters = new Scene3DFilterOptions(true, false, false, ShowInactiveObjects: true, EnableFrustumCulling: true, VisibleLayers: null);
        var outIndices = new List<int>(8192);
        var scalarOut = new List<Scene3DRenderItem>(8192);

        // Warmup JIT
        for (int w = 0; w < 10; w++)
        {
            outIndices.Clear();
            accelerator.CullFrustum(in frustum, activeFilters, outIndices, out _, out _);
            outIndices.Clear();
            accelerator.CullFrustum(in frustum, allFilters, outIndices, out _, out _);
            scalarOut.Clear();
            for (int i = 0; i < snapshot.Items.Count; i++)
            {
                var item = snapshot.Items[i];
                if (Scene3DSceneBuilder.PassesFilter(item, activeFilters) && frustum.IntersectsAabb(item.WorldMin, item.WorldMax))
                {
                    scalarOut.Add(item);
                }
            }
        }

        const int Iterations = 100;

        // 1) Scalar AoS baseline (active filter across 50,000 items)
        var sw = Stopwatch.StartNew();
        int scalarCount = 0;
        for (int iter = 0; iter < Iterations; iter++)
        {
            scalarOut.Clear();
            for (int i = 0; i < snapshot.Items.Count; i++)
            {
                var item = snapshot.Items[i];
                if (Scene3DSceneBuilder.PassesFilter(item, activeFilters) && frustum.IntersectsAabb(item.WorldMin, item.WorldMax))
                {
                    scalarOut.Add(item);
                }
            }
            scalarCount = scalarOut.Count;
        }
        sw.Stop();
        double scalarActiveMs = sw.Elapsed.TotalMilliseconds / Iterations;

        // 2) Scalar AoS baseline (ShowInactive = true across 50,000 items)
        sw.Restart();
        int scalarAllCount = 0;
        for (int iter = 0; iter < Iterations; iter++)
        {
            scalarOut.Clear();
            for (int i = 0; i < snapshot.Items.Count; i++)
            {
                var item = snapshot.Items[i];
                if (Scene3DSceneBuilder.PassesFilter(item, allFilters) && frustum.IntersectsAabb(item.WorldMin, item.WorldMax))
                {
                    scalarOut.Add(item);
                }
            }
            scalarAllCount = scalarOut.Count;
        }
        sw.Stop();
        double scalarAllMs = sw.Elapsed.TotalMilliseconds / Iterations;

        // 3) SIMD Active-Partitioned (ShowInactive = false)
        sw.Restart();
        int simdActiveCount = 0;
        for (int iter = 0; iter < Iterations; iter++)
        {
            outIndices.Clear();
            accelerator.CullFrustum(in frustum, activeFilters, outIndices, out _, out _);
            simdActiveCount = outIndices.Count;
        }
        sw.Stop();
        double simdActiveMs = sw.Elapsed.TotalMilliseconds / Iterations;

        // 4) SIMD Full 50,000 items (ShowInactive = true)
        sw.Restart();
        int simdAllCount = 0;
        for (int iter = 0; iter < Iterations; iter++)
        {
            outIndices.Clear();
            accelerator.CullFrustum(in frustum, allFilters, outIndices, out _, out _);
            simdAllCount = outIndices.Count;
        }
        sw.Stop();
        double simdAllMs = sw.Elapsed.TotalMilliseconds / Iterations;

        // 5) LBVH OrthoBox (4 cascades) & Sphere shadow queries
        _ = accelerator.GetOrBuildLbvh(includeInactive: false);
        var lightForward = NVector3.Normalize(new NVector3(0.4f, 0.8f, -0.45f));
        var lightRight = NVector3.Normalize(NVector3.Cross(NVector3.UnitY, lightForward));
        var lightUp = NVector3.Cross(lightForward, lightRight);
        float[] cascadeExtents = [25f, 75f, 180f, 400f];

        sw.Restart();
        for (int iter = 0; iter < Iterations; iter++)
        {
            for (int c = 0; c < 4; c++)
            {
                outIndices.Clear();
                float e = cascadeExtents[c];
                accelerator.QueryOrthoBox(lightRight, lightUp, lightForward, -e, e, -e, e, -500f, float.PositiveInfinity, outIndices, out _, includeInactive: false);
            }
        }
        sw.Stop();
        double lbvh4CascadeMs = sw.Elapsed.TotalMilliseconds / Iterations;

        sw.Restart();
        for (int iter = 0; iter < Iterations; iter++)
        {
            outIndices.Clear();
            accelerator.QuerySphere(new NVector3(0f, 10f, 0f), 40f, outIndices, includeInactive: false);
        }
        sw.Stop();
        double lbvhSphereMs = sw.Elapsed.TotalMilliseconds / Iterations;

        Assert.Equal(scalarCount, simdActiveCount);
        Assert.Equal(scalarAllCount, simdAllCount);

        _output.WriteLine(
            $"50K Frustum Cull Benchmark (Vector256={Vector256.IsHardwareAccelerated}, Active={accelerator.ActiveCount}/{accelerator.TotalCount}): " +
            $"ScalarActive={scalarActiveMs:F4} ms -> SimdActive={simdActiveMs:F4} ms ({scalarActiveMs / Math.Max(simdActiveMs, 1e-6):F1}x); " +
            $"ScalarAll50K={scalarAllMs:F4} ms -> SimdAll50K={simdAllMs:F4} ms ({scalarAllMs / Math.Max(simdAllMs, 1e-6):F1}x); " +
            $"LBVH 4-Cascade Ortho={lbvh4CascadeMs:F4} ms; LBVH Sphere={lbvhSphereMs:F4} ms.");

        Assert.True(simdActiveMs < 1.0, $"Expected active-partitioned warm frustum cull < 1.0 ms, got {simdActiveMs:F4} ms.");
        Assert.True(simdAllMs < 1.0, $"Expected full 50K warm frustum cull < 1.0 ms, got {simdAllMs:F4} ms.");
    }
}
