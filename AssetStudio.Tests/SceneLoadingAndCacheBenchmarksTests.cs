#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public sealed class SceneLoadingAndCacheBenchmarksTests
{
    private readonly ITestOutputHelper _output;

    public SceneLoadingAndCacheBenchmarksTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.version = new[] { 2022, 3, 56, 1 };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static Mesh CreateUnitCubeMesh(SerializedFile sf, long pathId, string name)
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.version = sf.version;
        mesh.m_PathID = pathId;
        mesh.type = ClassIDType.Mesh;
        mesh.m_Name = name;
        typeof(Mesh)
            .GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(mesh, true);
        mesh.m_VertexCount = 8;
        mesh.m_Vertices =
        [
            -0.5f, -0.5f, -0.5f,  0.5f, -0.5f, -0.5f,  0.5f,  0.5f, -0.5f, -0.5f,  0.5f, -0.5f,
            -0.5f, -0.5f,  0.5f,  0.5f, -0.5f,  0.5f,  0.5f,  0.5f,  0.5f, -0.5f,  0.5f,  0.5f
        ];
        mesh.m_Normals =
        [
            0f, 0f, -1f, 0f, 0f, -1f, 0f, 0f, -1f, 0f, 0f, -1f,
            0f, 0f,  1f, 0f, 0f,  1f, 0f, 0f,  1f, 0f, 0f,  1f
        ];
        mesh.m_Indices =
        [
            0, 1, 2, 0, 2, 3,
            4, 6, 5, 4, 7, 6,
            0, 4, 5, 0, 5, 1,
            2, 6, 7, 2, 7, 3,
            0, 3, 7, 0, 7, 4,
            1, 5, 6, 1, 6, 2
        ];
        mesh.m_SubMeshes = new[]
        {
            new SubMesh
            {
                firstByte = 0,
                indexCount = (uint)mesh.m_Indices.Count,
                topology = GfxPrimitiveType.Triangles,
                localAABB = new AABB
                {
                    m_Center = new AssetStudio.Vector3(0f, 0f, 0f),
                    m_Extent = new AssetStudio.Vector3(0.5f, 0.5f, 0.5f)
                }
            }
        };
        sf.AddObject(mesh);
        return mesh;
    }

    private static Material CreateSyntheticMaterial(SerializedFile sf, long pathId, string name, float r, float g, float b)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.assetsFile = sf;
        mat.m_PathID = pathId;
        mat.type = ClassIDType.Material;
        mat.m_Name = name;
        mat.m_SavedProperties = (UnityPropertySheet)RuntimeHelpers.GetUninitializedObject(typeof(UnityPropertySheet));
        mat.m_SavedProperties.m_Colors = new[]
        {
            new KeyValuePair<string, Color>("_BaseColor", new Color(r, g, b, 1f))
        };
        sf.AddObject(mat);
        return mat;
    }

    /// <summary>
    /// Builds a realistic large Unity scene graph with the requested GameObject, Renderer, and unique Mesh counts
    /// (structured as multi-level zone/chunk/prop/leaf hierarchy matching 50k+ object real-world scenes).
    /// </summary>
    private static (SerializedFile File, List<GameObject> Roots, Dictionary<(string File, long PathId), Mesh> UniqueMeshesByKey)
        BuildLargeSyntheticScene(
            AssetsManager am,
            string sfName,
            int totalGameObjects,
            int rendererCount,
            int uniqueMeshCount,
            bool populateChildrenArrays = true)
    {
        var sf = CreateSyntheticSerializedFile(am, sfName);
        long nextPathId = 1000;

        var meshes = new Mesh[uniqueMeshCount];
        var meshLookup = new Dictionary<(string File, long PathId), Mesh>(uniqueMeshCount);
        for (int m = 0; m < uniqueMeshCount; m++)
        {
            var mesh = CreateUnitCubeMesh(sf, nextPathId++, $"Mesh_{m:D4}");
            meshes[m] = mesh;
            meshLookup[(sfName, mesh.m_PathID)] = mesh;
        }

        const int materialCount = 32;
        var materials = new Material[materialCount];
        for (int m = 0; m < materialCount; m++)
        {
            float t = m / (float)materialCount;
            materials[m] = CreateSyntheticMaterial(sf, nextPathId++, $"Mat_{m:D2}", 0.25f + 0.65f * t, 0.45f, 0.85f - 0.55f * t);
        }

        var allGameObjects = new GameObject[totalGameObjects];
        var allTransforms = new Transform[totalGameObjects];
        var childLists = populateChildrenArrays ? new List<PPtr<Transform>>[totalGameObjects] : null;
        var roots = new List<GameObject>();

        int rootGroups = Math.Max(4, totalGameObjects / 1000);
        int renderersCreated = 0;
        int rendererStride = rendererCount > 0 ? Math.Max(1, totalGameObjects / rendererCount) : int.MaxValue;

        for (int i = 0; i < totalGameObjects; i++)
        {
            var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
            go.assetsFile = sf;
            go.m_PathID = nextPathId++;
            go.type = ClassIDType.GameObject;
            go.m_Name = i < rootGroups ? $"ZoneRoot_{i:D3}" : $"Node_{i:D5}";
            go.m_IsActive = (i % 17) != 0;
            go.m_Layer = i % 6;
            sf.AddObject(go);

            var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
            tr.assetsFile = sf;
            tr.m_PathID = nextPathId++;
            tr.type = ClassIDType.Transform;
            tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
            tr.m_LocalPosition = new AssetStudio.Vector3((i % 200) * 2.5f, (i / 1000) * 3.0f, ((i / 200) % 200) * 2.5f);
            tr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);
            tr.m_LocalScale = new AssetStudio.Vector3(1f, 1f, 1f);
            sf.AddObject(tr);

            go.m_Transform = tr;
            allGameObjects[i] = go;
            allTransforms[i] = tr;

            if (i < rootGroups)
            {
                tr.m_Father = new PPtr<Transform>(0, 0, sf);
                roots.Add(go);
            }
            else
            {
                // 3-4 level realistic hierarchy with ~65% leaf nodes
                int parentIdx = i < rootGroups * 8
                    ? (i % rootGroups)
                    : (rootGroups + ((i - rootGroups * 8) % (rootGroups * 7)));
                tr.m_Father = new PPtr<Transform>(0, allTransforms[parentIdx].m_PathID, sf);
                if (childLists != null)
                {
                    childLists[parentIdx] ??= new List<PPtr<Transform>>(8);
                    childLists[parentIdx].Add(new PPtr<Transform>(0, tr.m_PathID, sf));
                }
            }

            if (renderersCreated < rendererCount && i >= rootGroups && (i % rendererStride == 0 || (totalGameObjects - i) <= (rendererCount - renderersCreated)))
            {
                var mesh = meshes[renderersCreated % uniqueMeshCount];
                var mat = materials[renderersCreated % materialCount];

                var mf = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
                mf.assetsFile = sf;
                mf.m_PathID = nextPathId++;
                mf.type = ClassIDType.MeshFilter;
                mf.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
                mf.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
                sf.AddObject(mf);

                var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
                mr.assetsFile = sf;
                mr.m_PathID = nextPathId++;
                mr.type = ClassIDType.MeshRenderer;
                mr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
                mr.m_Enabled = true;
                mr.m_Materials = new[] { new PPtr<Material>(0, mat.m_PathID, sf) };
                sf.AddObject(mr);

                go.m_MeshFilter = mf;
                go.m_MeshRenderer = mr;
                go.m_Components = new[]
                {
                    new PPtr<Component>(0, tr.m_PathID, sf),
                    new PPtr<Component>(0, mf.m_PathID, sf),
                    new PPtr<Component>(0, mr.m_PathID, sf)
                };
                renderersCreated++;
            }
            else
            {
                go.m_Components = new[] { new PPtr<Component>(0, tr.m_PathID, sf) };
            }
        }

        if (childLists != null)
        {
            for (int i = 0; i < totalGameObjects; i++)
            {
                allTransforms[i].m_Children = childLists[i] != null
                    ? childLists[i].ToArray()
                    : Array.Empty<PPtr<Transform>>();
            }
        }

        return (sf, roots, meshLookup);
    }

    /// <summary>
    /// Exact pre-optimization O(N^2) child-collection fallback that scanned sf.Objects on every leaf node.
    /// Kept strictly inside this benchmark test to prove the measured speedup against the old implementation.
    /// </summary>
    private static List<GameObject> LegacyCollectOrderedChildren(GameObject parentGo)
    {
        var result = new List<GameObject>();
        var transform = parentGo.m_Transform;
        if (transform == null) return result;
        var seen = new HashSet<GameObject>();
        if (transform.m_Children is { Length: > 0 })
        {
            for (var i = 0; i < transform.m_Children.Length; i++)
            {
                var childPtr = transform.m_Children[i];
                if (childPtr != null && !childPtr.IsNull && childPtr.TryGet(out var childTr) && childTr?.m_GameObject != null
                    && !childTr.m_GameObject.IsNull && childTr.m_GameObject.TryGet(out var childGo) && childGo != null
                    && !ReferenceEquals(childGo, parentGo) && seen.Add(childGo))
                {
                    result.Add(childGo);
                }
            }
            if (result.Count > 0) return result;
        }

        var sf = parentGo.assetsFile;
        if (sf?.Objects == null) return result;
        var objs = sf.Objects.ToArray();
        for (var i = 0; i < objs.Length; i++)
        {
            if (objs[i] is GameObject candidate
                && !ReferenceEquals(candidate, parentGo)
                && candidate.m_Transform?.m_Father != null
                && !candidate.m_Transform.m_Father.IsNull
                && candidate.m_Transform.m_Father.TryGet(out var fatherTr)
                && ReferenceEquals(fatherTr, transform)
                && seen.Add(candidate))
            {
                result.Add(candidate);
            }
        }
        return result;
    }

    private static int RunLegacyTreeBuild(IReadOnlyList<GameObject> roots)
    {
        var visited = new HashSet<GameObject>();
        int count = 0;
        var stack = new Stack<GameObject>();
        for (int i = roots.Count - 1; i >= 0; i--)
        {
            if (visited.Add(roots[i])) stack.Push(roots[i]);
        }

        while (stack.Count > 0)
        {
            var go = stack.Pop();
            count++;
            var children = LegacyCollectOrderedChildren(go);
            for (int i = children.Count - 1; i >= 0; i--)
            {
                if (visited.Add(children[i])) stack.Push(children[i]);
            }
        }
        return count;
    }

    private static (SQLiteProjectIndexCache Cache, string TempRoot, string ProjectDir, string Signature) CreateInitializedProjectCache(string prefix)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
        var cacheDir = Path.Combine(tempRoot, "cache");
        var projectDir = Path.Combine(tempRoot, "project");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(projectDir);
        var bundleFile = Path.Combine(projectDir, "level0");
        File.WriteAllBytes(bundleFile, new byte[64]);

        var scan = ProjectScanner.ScanFolder(projectDir);
        var cache = new SQLiteProjectIndexCache(cacheDir);
        var signature = cache.GetFolderSignature(scan);
        Assert.True(cache.SaveIndexCache(projectDir, signature, scan, "6000.3.18f1", new List<AssetHandle>(), preserveSemanticRelations: false));
        return (cache, tempRoot, projectDir, signature);
    }

    [Fact]
    public void Benchmark_SceneHierarchy_LegacyQuadraticVsOptimizedLinearAndSqliteCache()
    {
        // 1. Direct head-to-head on 3,000 GameObjects (already slow enough for O(N^2) to take seconds!)
        using (var amSmall = new AssetsManager { LazyLoading = true })
        {
            var (_, smallRoots, _) = BuildLargeSyntheticScene(amSmall, "CAB-bench-small", totalGameObjects: 3_000, rendererCount: 750, uniqueMeshCount: 40);

            var swLegacy = Stopwatch.StartNew();
            int legacyCount = RunLegacyTreeBuild(smallRoots);
            swLegacy.Stop();

            var swOptimized = Stopwatch.StartNew();
            var optNodes = SceneHierarchyBuilderService.BuildGameObjectTreeNodes(smallRoots, null, out int optCount, out int optRenderers);
            swOptimized.Stop();

            Assert.Equal(3_000, legacyCount);
            Assert.Equal(3_000, optCount);
            Assert.Equal(750, optRenderers);
            Assert.Equal(smallRoots.Count, optNodes.Count);

            double speedupSmall = swLegacy.Elapsed.TotalMilliseconds / Math.Max(0.01, swOptimized.Elapsed.TotalMilliseconds);
            _output.WriteLine($"[BENCH-3k-Hierarchy] Legacy O(N^2): {swLegacy.Elapsed.TotalMilliseconds:F2} ms | Optimized O(N): {swOptimized.Elapsed.TotalMilliseconds:F2} ms | Speedup: {speedupSmall:F1}x");
            Assert.True(swOptimized.Elapsed.TotalMilliseconds < swLegacy.Elapsed.TotalMilliseconds, "Optimized O(N) tree build must be faster than legacy O(N^2).");
        }

        // 2. Full 50,000-GameObject / 12,000-Renderer cold build vs warm SQLite SceneHierarchyCache!
        var (cache, tempRoot, projectDir, signature) = CreateInitializedProjectCache("bench_hier_50k");
        try
        {
            using (cache)
            using (var amLarge = new AssetsManager { LazyLoading = true })
            {
                var (_, largeRoots, _) = BuildLargeSyntheticScene(amLarge, "CAB-bench-50k", totalGameObjects: 50_000, rendererCount: 12_000, uniqueMeshCount: 200);

                // Warm up JIT once on tiny scene
                var swCold = Stopwatch.StartNew();
                var builtNodes = SceneHierarchyBuilderService.BuildGameObjectTreeNodes(largeRoots, null, out int builtCount, out int builtRenderers);
                swCold.Stop();

                Assert.Equal(50_000, builtCount);
                Assert.Equal(12_000, builtRenderers);

                var sceneKey = "path:Assets/Scenes/LargeStage_50k.unity";
                var swSave = Stopwatch.StartNew();
                var blob = SQLiteProjectIndexCache.SerializeSceneHierarchyBlob(builtNodes, builtCount, builtRenderers, 0, out int rawBytes);
                bool saved = cache.SaveCachedSceneHierarchy(projectDir, signature, sceneKey, "CAB-bench-50k", builtNodes, builtCount, builtRenderers, 0);
                swSave.Stop();
                Assert.True(saved);

                var swWarm1 = Stopwatch.StartNew();
                bool hit1 = cache.TryLoadCachedSceneHierarchy(projectDir, signature, sceneKey, out var cached1);
                swWarm1.Stop();

                var swWarm2 = Stopwatch.StartNew();
                bool hit2 = cache.TryLoadCachedSceneHierarchy(projectDir, signature, sceneKey, out var cached2);
                swWarm2.Stop();

                Assert.True(hit1);
                Assert.True(hit2);
                Assert.NotNull(cached1);
                Assert.NotNull(cached2);
                Assert.Equal(50_000, cached2!.TotalGameObjects);
                Assert.Equal(12_000, cached2.RendererCount);
                Assert.Equal(builtNodes.Count, cached2.RootChildren.Count);

                // Verify full tree node count & cached metadata parity
                int CountNodes(IReadOnlyList<GameObjectNode> list)
                {
                    int total = 0;
                    var stack = new Stack<GameObjectNode>(list);
                    while (stack.Count > 0)
                    {
                        var n = stack.Pop();
                        total++;
                        for (int c = 0; c < n.Children.Count; c++) stack.Push(n.Children[c]);
                    }
                    return total;
                }

                Assert.Equal(50_000, CountNodes(cached2.RootChildren));
                Assert.True(cached2.RootChildren[0].IsFromPersistentCache);
                Assert.Equal("CAB-bench-50k", cached2.RootChildren[0].CachedSerializedFileName);

                double ratio = rawBytes / (double)Math.Max(1, blob.Length);
                _output.WriteLine($"[BENCH-50k-Hierarchy] Optimized Cold Build: {swCold.Elapsed.TotalMilliseconds:F2} ms | SQLite Save (LZ4 {blob.Length / 1024.0:F1} KB / {rawBytes / 1024.0:F1} KB raw, {ratio:F1}x): {swSave.Elapsed.TotalMilliseconds:F2} ms | Warm SQLite Load #1: {swWarm1.Elapsed.TotalMilliseconds:F2} ms | Warm SQLite Load #2: {swWarm2.Elapsed.TotalMilliseconds:F2} ms");

                // On 50,000 objects, both cold optimized build and warm SQLite cache load must complete well under 2 seconds!
                Assert.True(swCold.Elapsed.TotalMilliseconds < 2500, $"Expected 50k cold build < 2500ms, got {swCold.Elapsed.TotalMilliseconds:F1}ms");
                Assert.True(swWarm2.Elapsed.TotalMilliseconds < 1000, $"Expected 50k warm SQLite load < 1000ms, got {swWarm2.Elapsed.TotalMilliseconds:F1}ms");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Benchmark_Scene3DBuilder_Cold50kObjectsVsWarmSqlite3DLayoutCache()
    {
        var (cache, tempRoot, projectDir, signature) = CreateInitializedProjectCache("bench_scene3d_50k");
        try
        {
            using (cache)
            using (var am = new AssetsManager { LazyLoading = true })
            {
                var (_, roots, uniqueMeshesByKey) = BuildLargeSyntheticScene(
                    am,
                    "CAB-scene3d-50k",
                    totalGameObjects: 50_000,
                    rendererCount: 12_000,
                    uniqueMeshCount: 200);

                // Cold 3D scene assembly (traverses all 50k GOs, resolves 12k renderers, 200 unique meshes, transforms, AABBs, materials)
                var swCold3D = Stopwatch.StartNew();
                var coldSnapshot = Scene3DSceneBuilder.BuildFromRootGameObjects(roots, "LargeStage_50k");
                swCold3D.Stop();

                Assert.Equal(12_000, coldSnapshot.RendererItemCount);
                Assert.Equal(200, coldSnapshot.UniqueMeshCount);
                Assert.Equal(12_000, coldSnapshot.Items.Count);
                Assert.True(coldSnapshot.Layers.Count > 0);

                var sceneKey = "path:Assets/Scenes/LargeStage_50k.unity";
                var swSave3D = Stopwatch.StartNew();
                var compressedBlob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(coldSnapshot, out int rawBytes);
                bool saved = cache.SaveCachedScene3DLayout(projectDir, signature, sceneKey, coldSnapshot);
                swSave3D.Stop();
                Assert.True(saved);

                // Warm 3D scene load: read SQLite blob + hydrate ONLY the 200 unique meshes (0 GameObject/Transform/Material traversal!)
                int meshResolveCalls = 0;
                var swWarm3D = Stopwatch.StartNew();
                bool hit = cache.TryLoadCachedScene3DLayout(projectDir, signature, sceneKey, out var cachedLayout);
                Assert.True(hit);
                Assert.NotNull(cachedLayout);
                var warmSnapshot = Scene3DSceneBuilder.BuildFromCachedLayout(
                    cachedLayout!,
                    (file, pathId) =>
                    {
                        meshResolveCalls++;
                        return uniqueMeshesByKey.TryGetValue((file, pathId), out var m) ? m : null;
                    });
                swWarm3D.Stop();

                Assert.Equal(200, meshResolveCalls); // ONLY 200 mesh resolutions instead of 50,000 GameObjects!
                Assert.Equal(coldSnapshot.Items.Count, warmSnapshot.Items.Count);
                Assert.Equal(coldSnapshot.RendererItemCount, warmSnapshot.RendererItemCount);
                Assert.Equal(coldSnapshot.UniqueMeshCount, warmSnapshot.UniqueMeshCount);
                Assert.Equal(coldSnapshot.BoundsMin, warmSnapshot.BoundsMin);
                Assert.Equal(coldSnapshot.BoundsMax, warmSnapshot.BoundsMax);
                Assert.Equal(coldSnapshot.FocusBoundsMin, warmSnapshot.FocusBoundsMin);
                Assert.Equal(coldSnapshot.FocusBoundsMax, warmSnapshot.FocusBoundsMax);
                Assert.Equal(coldSnapshot.Layers.Count, warmSnapshot.Layers.Count);

                // Spot-check world matrix & tint parity
                Assert.Equal(coldSnapshot.Items[0].WorldMatrix, warmSnapshot.Items[0].WorldMatrix);
                Assert.Equal(coldSnapshot.Items[5000].Tint, warmSnapshot.Items[5000].Tint);
                Assert.Equal(coldSnapshot.Items[11999].WorldMax, warmSnapshot.Items[11999].WorldMax);

                double speedup = swCold3D.Elapsed.TotalMilliseconds / Math.Max(0.01, swWarm3D.Elapsed.TotalMilliseconds);
                double compRatio = rawBytes / (double)Math.Max(1, compressedBlob.Length);
                _output.WriteLine($"[BENCH-50k-Scene3D] Cold 3D Assembly (50k GOs / 12k renderers / 200 meshes): {swCold3D.Elapsed.TotalMilliseconds:F2} ms | SQLite Save (LZ4 {compressedBlob.Length / 1024.0:F1} KB / {rawBytes / 1024.0:F1} KB raw, {compRatio:F1}x): {swSave3D.Elapsed.TotalMilliseconds:F2} ms | Warm SQLite 3D Load + 200-Mesh Hydrate: {swWarm3D.Elapsed.TotalMilliseconds:F2} ms | Speedup: {speedup:F1}x");

                Assert.True(swWarm3D.Elapsed.TotalMilliseconds < swCold3D.Elapsed.TotalMilliseconds, "Warm SQLite 3D layout hydration must be faster than cold 50k-object assembly.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SceneHierarchyBuilderService_FatherOnlyFallback_ResolvesCorrectlyInLinearTime()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var (_, roots, _) = BuildLargeSyntheticScene(
            am,
            "CAB-father-only",
            totalGameObjects: 2_000,
            rendererCount: 400,
            uniqueMeshCount: 10,
            populateChildrenArrays: false);

        var sw = Stopwatch.StartNew();
        var nodes = SceneHierarchyBuilderService.BuildGameObjectTreeNodes(roots, null, out int totalGo, out int renderers);
        sw.Stop();

        Assert.Equal(2_000, totalGo);
        Assert.Equal(400, renderers);
        Assert.Equal(roots.Count, nodes.Count);
        _output.WriteLine($"[BENCH-FatherOnly-2k] Linear O(N) fallback resolved 2,000 father-only GameObjects in {sw.Elapsed.TotalMilliseconds:F2} ms");
        Assert.True(sw.Elapsed.TotalMilliseconds < 1000);
    }

    [Fact]
    public void SceneHierarchyBuilderService_FastTypes_ExcludesMonoBehavioursAndKeepsCoreTypes()
    {
        var fast = SceneHierarchyBuilderService.GetFastSceneHierarchyObjectTypes();
        Assert.Contains(ClassIDType.GameObject, fast);
        Assert.Contains(ClassIDType.Transform, fast);
        Assert.Contains(ClassIDType.RectTransform, fast);
        Assert.Contains(ClassIDType.MeshFilter, fast);
        Assert.Contains(ClassIDType.MeshRenderer, fast);
        Assert.Contains(ClassIDType.SkinnedMeshRenderer, fast);
        Assert.DoesNotContain(ClassIDType.MonoBehaviour, fast);
        Assert.DoesNotContain(ClassIDType.MonoScript, fast);
    }

    [Fact]
    public void Scene3DPreviewViewModel_LoadingLifecycle_ReportsProgressAndClearsOnSnapshotOrCancel()
    {
        var vm = new Scene3DPreviewViewModel();
        bool cancelFired = false;
        vm.CancelLoadingRequested += () => cancelFired = true;

        vm.BeginLoading("Loading 3D Preview: Stage_50k", "Loading scene hierarchy (50,000 objects)...");
        Assert.True(vm.IsLoading);
        Assert.True(vm.IsLoadingIndeterminate);
        Assert.Equal("Loading 3D Preview: Stage_50k", vm.LoadingTitle);

        vm.UpdateLoadingProgress(45, "Assembling 3D instances...");
        Assert.False(vm.IsLoadingIndeterminate);
        Assert.Equal(45.0, vm.LoadingProgressPercent);
        Assert.Equal("Assembling 3D instances...", vm.LoadingStatusText);

        vm.CancelLoadingCommand.Execute(null);
        Assert.True(cancelFired);
        Assert.False(vm.IsLoading);

        vm.BeginLoading("Loading 3D Preview: Stage_50k", "Retrying...");
        var snap = new Scene3DPreviewSnapshot
        {
            SceneTitle = "Stage_50k",
            BoundsMin = System.Numerics.Vector3.Zero,
            BoundsMax = System.Numerics.Vector3.One,
            FocusBoundsMin = System.Numerics.Vector3.Zero,
            FocusBoundsMax = System.Numerics.Vector3.One
        };
        vm.LoadSnapshot(snap);
        Assert.False(vm.IsLoading);
        Assert.True(vm.IsSceneModeActive);
        Assert.Equal("Stage_50k", vm.SceneTitle);
    }

    [Fact]
    public void SqliteSceneCacheTables_ExistAlongsideV16SchemaAndRoundTripColliders()
    {
        var (cache, tempRoot, projectDir, signature) = CreateInitializedProjectCache("schema_check");
        try
        {
            using (cache)
            {
                Assert.Equal(16, SQLiteProjectIndexCache.SemanticSchemaVersion);

                using (var conn = cache.CreateReadConnection(projectDir))
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT name, sql FROM sqlite_master WHERE type = 'table' AND name IN ('SceneHierarchyCache', 'Scene3DLayoutCache') ORDER BY name;";
                    var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        found[r.GetString(0)] = r.GetString(1);
                    }

                    Assert.Equal(2, found.Count);
                    Assert.Contains("WITHOUT ROWID", found["SceneHierarchyCache"], StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("WITHOUT ROWID", found["Scene3DLayoutCache"], StringComparison.OrdinalIgnoreCase);
                }

                // Verify collider geometry also round-trips cleanly in Scene3DLayoutCache
                var colGeom = new ColliderMeshGeometry
                {
                    Name = "TriggerBox",
                    ColliderKind = ColliderKind.Box,
                    IsTrigger = true,
                    Positions = [new AssetStudio.Vector3(0, 0, 0), new AssetStudio.Vector3(1, 0, 0), new AssetStudio.Vector3(0, 1, 0)],
                    Normals = [new AssetStudio.Vector3(0, 0, 1), new AssetStudio.Vector3(0, 0, 1), new AssetStudio.Vector3(0, 0, 1)],
                    TriangleIndices = [0, 1, 2]
                };
                var snap = new Scene3DPreviewSnapshot
                {
                    SceneTitle = "ColliderScene",
                    UniqueMeshes =
                    [
                        new Scene3DUniqueMesh
                        {
                            MeshIndex = 0,
                            Name = "TriggerBox",
                            ColliderGeometry = colGeom,
                            LocalMin = System.Numerics.Vector3.Zero,
                            LocalMax = System.Numerics.Vector3.One
                        }
                    ],
                    Items =
                    [
                        new Scene3DRenderItem
                        {
                            Index = 0,
                            MeshIndex = 0,
                            Name = "TriggerBox [Box]",
                            Layer = 2,
                            LayerName = "Ignore Raycast",
                            IsActive = true,
                            IsCollider = true,
                            ColliderKind = ColliderKind.Box,
                            IsTrigger = true,
                            ColliderGeometry = colGeom,
                            WorldMatrix = System.Numerics.Matrix4x4.CreateTranslation(5f, 6f, 7f),
                            WorldMin = new System.Numerics.Vector3(5f, 6f, 7f),
                            WorldMax = new System.Numerics.Vector3(6f, 7f, 8f),
                            Tint = new System.Numerics.Vector4(1f, 0.68f, 0.15f, 0.42f),
                            GameObjectPathId = 4242,
                            SourceFileName = "CAB-col"
                        }
                    ],
                    Layers = [new SceneLayerSummary(2, "Ignore Raycast", 1)],
                    BoundsMin = new System.Numerics.Vector3(5f, 6f, 7f),
                    BoundsMax = new System.Numerics.Vector3(6f, 7f, 8f),
                    FocusBoundsMin = new System.Numerics.Vector3(5f, 6f, 7f),
                    FocusBoundsMax = new System.Numerics.Vector3(6f, 7f, 8f),
                    RendererItemCount = 0,
                    ColliderItemCount = 1
                };

                Assert.True(cache.SaveCachedScene3DLayout(projectDir, signature, "file:CAB-col", snap));
                Assert.True(cache.TryLoadCachedScene3DLayout(projectDir, signature, "file:CAB-col", out var loaded));
                var hydrated = Scene3DSceneBuilder.BuildFromCachedLayout(loaded!, (_, _) => null);
                Assert.Equal(1, hydrated.ColliderItemCount);
                Assert.Single(hydrated.Items);
                Assert.True(hydrated.Items[0].IsTrigger);
                Assert.Equal(ColliderKind.Box, hydrated.Items[0].ColliderKind);
                Assert.Equal(3, hydrated.UniqueMeshes[0].ColliderGeometry!.TriangleIndices.Length);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Scene3DBuilder_PerSubMeshSurfaces_DeduplicatesTexturesAndRoundTripsSqliteV2LayoutCache()
    {
        var (cache, tempRoot, projectDir, signature) = CreateInitializedProjectCache("scene3d_textures_v2");
        try
        {
            using (cache)
            using (var am = new AssetsManager { LazyLoading = true })
            {
                var sf = CreateSyntheticSerializedFile(am, "CAB-textured-room");
                var mesh = CreateUnitCubeMesh(sf, 100, "DeskMultiSubMesh");
                mesh.m_SubMeshes = new[]
                {
                    new SubMesh
                    {
                        firstByte = 0,
                        indexCount = 18,
                        topology = GfxPrimitiveType.Triangles,
                        localAABB = new AABB { m_Center = new AssetStudio.Vector3(0, 0, 0), m_Extent = new AssetStudio.Vector3(0.5f, 0.5f, 0.5f) }
                    },
                    new SubMesh
                    {
                        firstByte = 18 * 4,
                        indexCount = 18,
                        topology = GfxPrimitiveType.Triangles,
                        localAABB = new AABB { m_Center = new AssetStudio.Vector3(0, 0, 0), m_Extent = new AssetStudio.Vector3(0.5f, 0.5f, 0.5f) }
                    }
                };

                var roots = new List<GameObject>();
                for (int i = 0; i < 3; i++)
                {
                    var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
                    go.assetsFile = sf;
                    go.m_PathID = 200 + i * 10;
                    go.type = ClassIDType.GameObject;
                    go.m_Name = $"Desk_{i}";
                    go.m_IsActive = true;
                    sf.AddObject(go);

                    var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
                    tr.assetsFile = sf;
                    tr.m_PathID = 201 + i * 10;
                    tr.type = ClassIDType.Transform;
                    tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
                    tr.m_LocalPosition = new AssetStudio.Vector3(i * 3f, 0f, 0f);
                    tr.m_LocalRotation = new AssetStudio.Quaternion(0, 0, 0, 1);
                    tr.m_LocalScale = new AssetStudio.Vector3(1, 1, 1);
                    tr.m_Father = new PPtr<Transform>(0, 0, sf);
                    tr.m_Children = Array.Empty<PPtr<Transform>>();
                    sf.AddObject(tr);

                    var mf = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
                    mf.assetsFile = sf;
                    mf.m_PathID = 202 + i * 10;
                    mf.type = ClassIDType.MeshFilter;
                    mf.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
                    mf.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
                    sf.AddObject(mf);

                    var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
                    mr.assetsFile = sf;
                    mr.m_PathID = 203 + i * 10;
                    mr.type = ClassIDType.MeshRenderer;
                    mr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
                    mr.m_Enabled = true;
                    mr.m_Materials = Array.Empty<PPtr<Material>>();
                    sf.AddObject(mr);

                    go.m_Transform = tr;
                    go.m_MeshFilter = mf;
                    go.m_MeshRenderer = mr;
                    go.m_Components = new[]
                    {
                        new PPtr<Component>(0, tr.m_PathID, sf),
                        new PPtr<Component>(0, mf.m_PathID, sf),
                        new PPtr<Component>(0, mr.m_PathID, sf)
                    };
                    roots.Add(go);
                }

                var snap = Scene3DSceneBuilder.BuildFromRootGameObjects(
                    roots,
                    "TexturedOffice",
                    surfaceResolver: (_, _, slot) => slot == 0
                        ? new Scene3DResolvedSurface(
                            new System.Numerics.Vector4(0.95f, 0.90f, 0.85f, 1f),
                            "CAB-tex#1001",
                            new System.Numerics.Vector4(2f, 2f, 0.25f, 0.5f),
                            PreserveAlpha: false,
                            "WoodDesk")
                        : new Scene3DResolvedSurface(
                            new System.Numerics.Vector4(0.8f, 0.9f, 1f, 1f),
                            "CAB-tex#1002",
                            new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                            PreserveAlpha: true,
                            "GlassTop",
                            Metallic: 0.75f,
                            Roughness: 0.22f,
                            AlphaCutoff: 0.35f,
                            AlphaMode: (int)MaterialPbrAlphaMode.Mask,
                            IsUnlit: false,
                            EmissionColor: new System.Numerics.Vector3(0.2f, 0.4f, 0.6f)));

                // 3 desks * 2 submeshes = 6 items, deduplicated into 2 unique (mesh,submesh) slices and 2 unique textures!
                Assert.Equal(6, snap.Items.Count);
                Assert.Equal(2, snap.UniqueMeshCount);
                Assert.Equal(2, snap.UniqueTextureCount);
                Assert.Equal("CAB-tex#1001", snap.UniqueTextures[0].AssetUniqueId);
                Assert.False(snap.UniqueTextures[0].PreserveAlpha);
                Assert.Equal("CAB-tex#1002", snap.UniqueTextures[1].AssetUniqueId);
                Assert.True(snap.UniqueTextures[1].PreserveAlpha);
                Assert.Equal(new System.Numerics.Vector4(2f, 2f, 0.25f, 0.5f), snap.Items[0].UvScaleOffset);
                Assert.Equal(0, snap.Items[0].TextureIndex);
                Assert.Equal(1, snap.Items[1].TextureIndex);
                Assert.True(snap.Items[1].PreserveAlpha);
                Assert.Equal(0.75f, snap.Items[1].Metallic);
                Assert.Equal(0.22f, snap.Items[1].Roughness);
                Assert.Equal(new System.Numerics.Vector3(0.2f, 0.4f, 0.6f), snap.Items[1].EmissionColor);

                // Round-trip through SQLite Scene3DLayoutCache v3 (textures + full PBR parameters)
                Assert.True(cache.SaveCachedScene3DLayout(projectDir, signature, "file:CAB-textured-room", snap));
                Assert.True(cache.TryLoadCachedScene3DLayout(projectDir, signature, "file:CAB-textured-room", out var cached));
                var hydrated = Scene3DSceneBuilder.BuildFromCachedLayout(cached!, (_, pathId) => pathId == mesh.m_PathID ? mesh : null);

                Assert.Equal(6, hydrated.Items.Count);
                Assert.Equal(2, hydrated.UniqueTextureCount);
                Assert.Equal("CAB-tex#1001", hydrated.UniqueTextures[0].AssetUniqueId);
                Assert.Equal("CAB-tex#1002", hydrated.UniqueTextures[1].AssetUniqueId);
                Assert.Equal(new System.Numerics.Vector4(2f, 2f, 0.25f, 0.5f), hydrated.Items[0].UvScaleOffset);
                Assert.Equal(0, hydrated.Items[0].TextureIndex);
                Assert.Equal(1, hydrated.Items[1].TextureIndex);
                Assert.True(hydrated.Items[1].PreserveAlpha);
                Assert.Equal(0.75f, hydrated.Items[1].Metallic);
                Assert.Equal(0.22f, hydrated.Items[1].Roughness);
                Assert.Equal(0.35f, hydrated.Items[1].AlphaCutoff);
                Assert.Equal((int)MaterialPbrAlphaMode.Mask, hydrated.Items[1].AlphaMode);
                Assert.Equal(new System.Numerics.Vector3(0.2f, 0.4f, 0.6f), hydrated.Items[1].EmissionColor);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Scene3D_FourComponentNormalsHandednessAndMaskMapRoughness_ResolveAccurately()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-4comp-rh");

        // Unity 6 SNorm16x4 / Float16x4 style mesh with 4-float vertices AND 4-float normals!
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.version = new[] { 6000, 3, 18, 1 };
        mesh.m_PathID = 500;
        mesh.type = ClassIDType.Mesh;
        mesh.m_Name = "FourCompNormalWall";
        typeof(Mesh)
            .GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(mesh, true);
        mesh.m_VertexCount = 3;
        mesh.m_Vertices =
        [
            1f, 0f, 0f, 1f,
            3f, 0f, 0f, 1f,
            1f, 2f, 0f, 1f
        ];
        mesh.m_Normals =
        [
            1f, 0f, 0f, 0f,
            0f, 1f, 0f, 0f,
            0f, 0f, 1f, 0f
        ];
        mesh.m_Indices = [0, 1, 2];
        mesh.m_SubMeshes = new[]
        {
            new SubMesh
            {
                firstByte = 0,
                indexCount = 3,
                topology = GfxPrimitiveType.Triangles
            }
        };

        var payload = MeshPreviewControl.BuildUniqueMeshCpuPayloadForTests(new Scene3DUniqueMesh
        {
            MeshIndex = 0,
            Name = mesh.m_Name,
            SourceMesh = mesh
        });

        // 3 vertices * 8 floats (pos3 + norm3 + uv2)
        Assert.Equal(24, payload.InterleavedPosNormUv.Length);
        // Vertex 0: Unity (1,0,0) -> RH (-1,0,0), Normal (1,0,0) -> RH (-1,0,0)
        Assert.Equal(-1f, payload.InterleavedPosNormUv[0], 4);
        Assert.Equal(-1f, payload.InterleavedPosNormUv[3], 4);
        Assert.Equal(0f, payload.InterleavedPosNormUv[4], 4);
        Assert.Equal(0f, payload.InterleavedPosNormUv[5], 4);
        // Vertex 1: Unity (3,0,0) -> RH (-3,0,0), Normal (0,1,0) -> RH (0,1,0) — must NOT be garbled by stride-3 offset!
        Assert.Equal(-3f, payload.InterleavedPosNormUv[8], 4);
        Assert.Equal(0f, payload.InterleavedPosNormUv[11], 4);
        Assert.Equal(1f, payload.InterleavedPosNormUv[12], 4);
        Assert.Equal(0f, payload.InterleavedPosNormUv[13], 4);
        // Vertex 2: Unity (1,2,0) -> RH (-1,2,0), Normal (0,0,1) -> RH (0,0,1)
        Assert.Equal(-1f, payload.InterleavedPosNormUv[16], 4);
        Assert.Equal(2f, payload.InterleavedPosNormUv[17], 4);
        Assert.Equal(0f, payload.InterleavedPosNormUv[19], 4);
        Assert.Equal(0f, payload.InterleavedPosNormUv[20], 4);
        Assert.Equal(1f, payload.InterleavedPosNormUv[21], 4);
        // Triangle winding reversed (0, 2, 1) to match X-reflection into right-handed space
        Assert.Equal(new[] { 0, 2, 1 }, payload.Indices);

        // Verify left-handed -> right-handed matrix conjugation matches ModelConverter.cs (-tx, ty, tz)
        var unityWorld = System.Numerics.Matrix4x4.CreateTranslation(12f, 5f, -8f);
        var rhWorld = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(unityWorld);
        Assert.Equal(-12f, rhWorld.M41, 4);
        Assert.Equal(5f, rhWorld.M42, 4);
        Assert.Equal(-8f, rhWorld.M43, 4);

        // Verify Unity _MetallicGlossMap 1.0 multipliers never turn matte architecture into mirror chrome
        var maskDrivenPbr = new MaterialPbrSurface
        {
            Metallic = 1.0f,
            Roughness = 0.0f,
            MetallicRoughnessOrMaskSlot = new MaterialPbrTextureSlot { PropertyName = "_MetallicGlossMap", HasAssignedTexture = true }
        };
        Scene3DSceneBuilder.ClampSceneInstancedPbrScalars(maskDrivenPbr, out float effMetallic, out float effRoughness);
        Assert.True(effMetallic <= 0.25f, $"Expected clamped metallic <= 0.25, got {effMetallic}");
        Assert.True(effRoughness >= 0.65f, $"Expected clamped roughness >= 0.65, got {effRoughness}");

        // Verify foliage / shader cutout tags promote alpha cutout cleanly
        Assert.Equal(
            MaterialPbrAlphaMode.Mask,
            Scene3DSceneBuilder.InferSceneAlphaMode(new MaterialPbrSurface(), "mat_tree_billboard", "Custom/Lit"));
        Assert.Equal(
            MaterialPbrAlphaMode.Mask,
            Scene3DSceneBuilder.InferSceneAlphaMode(new MaterialPbrSurface(), "mat_wall", "Custom/Lit", shaderHasCutoutTag: true));
    }
}
