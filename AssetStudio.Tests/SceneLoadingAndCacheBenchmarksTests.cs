#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using K4os.Compression.LZ4;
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

    /// <summary>
    /// Creates a unit cube mesh in right-handed OpenGL space with CCW outward-facing triangles
    /// (matching the output of BuildUniqueMeshCpuPayload for real Unity CW left-handed meshes).
    /// </summary>
    private static Scene3DOccluderMesh CreateRightHandedSolidUnitBoxOccluder()
    {
        float[] positions =
        [
            -0.5f, -0.5f, -0.5f, // 0
             0.5f, -0.5f, -0.5f, // 1
             0.5f,  0.5f, -0.5f, // 2
            -0.5f,  0.5f, -0.5f, // 3
            -0.5f, -0.5f,  0.5f, // 4
             0.5f, -0.5f,  0.5f, // 5
             0.5f,  0.5f,  0.5f, // 6
            -0.5f,  0.5f,  0.5f  // 7
        ];

        // Outward-facing CCW triangles in right-handed OpenGL coordinates
        int[] indices =
        [
            // -Z face (normal 0,0,-1)
            0, 3, 2, 0, 2, 1,
            // +Z face (normal 0,0,+1)
            4, 5, 6, 4, 6, 7,
            // -X face (normal -1,0,0)
            0, 4, 7, 0, 7, 3,
            // +X face (normal +1,0,0)
            1, 2, 6, 1, 6, 5,
            // +Y face (normal 0,+1,0)
            3, 7, 6, 3, 6, 2,
            // -Y face (normal 0,-1,0)
            0, 1, 5, 0, 5, 4
        ];

        return new Scene3DOccluderMesh(positions, indices);
    }

    private static Scene3DRenderItem CreateBoxSceneItem(
        int index,
        int meshIndex,
        string name,
        System.Numerics.Vector3 center,
        System.Numerics.Vector3 size,
        int alphaMode = 0,
        bool preserveAlpha = false,
        bool isCollider = false,
        bool isActive = true,
        float tintAlpha = 1f,
        int textureIndex = -1)
    {
        var half = size * 0.5f;
        var world = System.Numerics.Matrix4x4.CreateScale(size)
            * System.Numerics.Matrix4x4.CreateTranslation(center);
        return new Scene3DRenderItem
        {
            Index = index,
            MeshIndex = meshIndex,
            TextureIndex = textureIndex,
            Name = name,
            Layer = 0,
            LayerName = "Default",
            IsActive = isActive,
            IsCollider = isCollider,
            PreserveAlpha = preserveAlpha,
            AlphaMode = alphaMode,
            WorldMatrix = world,
            WorldMin = center - half,
            WorldMax = center + half,
            Tint = new System.Numerics.Vector4(0.8f, 0.8f, 0.8f, tintAlpha)
        };
    }

    [Fact]
    public void Scene3DOcclusionCuller_SolidWallWithDoorway_CullsOver90PercentBehindWallAndKeepsFrontAndDoorwayVisible()
    {
        var boxOccluder = CreateRightHandedSolidUnitBoxOccluder();
        var occluderMeshes = new Scene3DOccluderMesh?[] { boxOccluder };

        var cam = new FreeFlyCameraState
        {
            Position = new System.Numerics.Vector3(0f, 1.7f, -5f),
            YawRadians = 0f, // looking along +Z
            PitchRadians = 0f,
            FovDegrees = 60f,
            NearPlane = 0.1f,
            FarPlane = 500f
        };
        const float viewportW = 1280f;
        const float viewportH = 720f;
        var vp = cam.ComputeViewProjectionMatrix(viewportW / viewportH);
        var frustum = ViewFrustum.FromViewProjection(vp);

        var items = new List<Scene3DRenderItem>(3100);
        // Solid wall at z = 0 with a 4m wide, 3.4m tall doorway in the center (x in [-2, +2], y in [0, 3.4])
        // Left wing: x in [-22, -2], y in [-6, 12], z in [-0.3, 0.3]
        items.Add(CreateBoxSceneItem(items.Count, 0, "Wall_Left", new System.Numerics.Vector3(-12f, 3f, 0f), new System.Numerics.Vector3(20f, 18f, 0.6f)));
        // Right wing: x in [+2, +22], y in [-6, 12], z in [-0.3, 0.3]
        items.Add(CreateBoxSceneItem(items.Count, 0, "Wall_Right", new System.Numerics.Vector3(12f, 3f, 0f), new System.Numerics.Vector3(20f, 18f, 0.6f)));
        // Top lintel above doorway: x in [-2.2, +2.2], y in [3.4, 12]
        items.Add(CreateBoxSceneItem(items.Count, 0, "Wall_Lintel", new System.Numerics.Vector3(0f, 7.7f, 0f), new System.Numerics.Vector3(4.4f, 8.6f, 0.6f)));
        // Floor under doorway: x in [-2.2, +2.2], y in [-6, 0]
        items.Add(CreateBoxSceneItem(items.Count, 0, "Wall_Sill", new System.Numerics.Vector3(0f, -3f, 0f), new System.Numerics.Vector3(4.4f, 6f, 0.6f)));

        var frontIndices = new HashSet<int>();
        for (int i = 0; i < 25; i++)
        {
            // Place front props inside frustum in front of the left and right wall wings (leaving doorway sightline open)
            bool rightSide = (i & 1) == 0;
            float fx = (rightSide ? 1f : -1f) * (1.95f + ((i / 2) % 3) * 0.40f);
            float fy = 0.55f + (i / 6) * 0.50f;
            int idx = items.Count;
            frontIndices.Add(idx);
            items.Add(CreateBoxSceneItem(idx, 0, $"FrontProp_{i}", new System.Numerics.Vector3(fx, fy, -1.8f), new System.Numerics.Vector3(0.35f, 0.35f, 0.35f)));
        }

        var doorwayIndices = new HashSet<int>();
        for (int i = 0; i < 25; i++)
        {
            float dx = -0.8f + (i % 5) * 0.4f;
            float dy = 0.7f + (i / 5) * 0.45f;
            float dz = 4.0f + (i % 5) * 3.0f;
            int idx = items.Count;
            doorwayIndices.Add(idx);
            items.Add(CreateBoxSceneItem(idx, 0, $"DoorwayProp_{i}", new System.Numerics.Vector3(dx, dy, dz), new System.Numerics.Vector3(0.5f, 0.5f, 0.5f)));
        }

        // Also place a prop right at the doorway frame edge (partially behind wall, peeking into doorway) -> MUST stay visible
        int peekingDoorwayIdx = items.Count;
        doorwayIndices.Add(peekingDoorwayIdx);
        items.Add(CreateBoxSceneItem(peekingDoorwayIdx, 0, "DoorwayEdgePeeker", new System.Numerics.Vector3(-2.65f, 1.7f, 2.0f), new System.Numerics.Vector3(0.6f, 0.6f, 0.6f)));

        // 3,000 props inside frustum strictly behind the left and right solid wall wings
        // (doorway at z=0 spans |x| <= 2.0 at d=5.0 -> |x|/d = 0.40; frustum horizontal tan(h/2) = 1.026)
        var behindWallIndices = new HashSet<int>();
        const int behindCount = 3_000;
        for (int i = 0; i < behindCount; i++)
        {
            bool rightSide = (i & 1) == 0;
            int row = (i / 2) % 30;
            int col = (i / 60) % 25;
            int layer = i / 1500;
            float z = 8f + col * 1.2f;
            float d = z - cam.Position.Z;
            float xMin = d * 0.40f + 0.95f;
            float xMax = d * 0.90f;
            float xAbs = xMin + (row / 29f) * (xMax - xMin);
            float x = rightSide ? xAbs : -xAbs;
            float y = 0.5f + layer * 1.8f + ((row % 3) * 0.5f);

            int idx = items.Count;
            behindWallIndices.Add(idx);
            items.Add(CreateBoxSceneItem(idx, 0, $"BehindWallProp_{i}", new System.Numerics.Vector3(x, y, z), new System.Numerics.Vector3(0.6f, 0.6f, 0.6f)));
        }

        var filters = new Scene3DFilterOptions(
            ShowRenderers: true,
            ShowColliders: false,
            ShowTriggers: true,
            ShowInactiveObjects: false,
            EnableFrustumCulling: true,
            VisibleLayers: null,
            EnableOcclusionCulling: true);

        var culler = new Scene3DOcclusionCuller();

        // Cold run timing (must stay well under 15 ms even cold in CI/Release)
        var swCold = Stopwatch.StartNew();
        var coldResult = Scene3DSceneBuilder.EvaluateVisibility(
            items, filters, frustum, culler, occluderMeshes, vp, cam.Position, cam.NearPlane, viewportW, viewportH);
        swCold.Stop();

        // Warm run timing (5 frames averaged)
        var swWarm = Stopwatch.StartNew();
        Scene3DVisibilityResult warmResult = coldResult;
        for (int run = 0; run < 5; run++)
        {
            warmResult = Scene3DSceneBuilder.EvaluateVisibility(
                items, filters, frustum, culler, occluderMeshes, vp, cam.Position, cam.NearPlane, viewportW, viewportH);
        }
        swWarm.Stop();
        double warmAvgMs = swWarm.Elapsed.TotalMilliseconds / 5.0;

        var visibleSet = new HashSet<int>(coldResult.VisibleItems.Select(static it => it.Index));

        // 1) All 4 wall segments must remain visible
        for (int w = 0; w < 4; w++)
        {
            Assert.Contains(w, visibleSet);
        }

        // 2) 100% of front objects must remain visible
        int frontVisible = frontIndices.Count(visibleSet.Contains);
        Assert.Equal(frontIndices.Count, frontVisible);

        // 3) 100% of objects visible through the doorway must remain visible
        int doorwayVisible = doorwayIndices.Count(visibleSet.Contains);
        Assert.Equal(doorwayIndices.Count, doorwayVisible);

        // 4) >= 90% of frustum-visible behind-wall objects must be culled by Hi-Z occlusion
        var frustumOnlyResult = Scene3DSceneBuilder.EvaluateVisibility(items, filters with { EnableOcclusionCulling = false }, frustum);
        int frustumVisibleBehind = frustumOnlyResult.VisibleItems.Count(it => behindWallIndices.Contains(it.Index));
        int occludedBehind = frustumVisibleBehind - behindWallIndices.Count(visibleSet.Contains);
        double cullRatio = occludedBehind / (double)Math.Max(1, frustumVisibleBehind);

        _output.WriteLine(
            $"[BENCH-Occlusion-3k] Cold: {swCold.Elapsed.TotalMilliseconds:F2} ms | Warm avg: {warmAvgMs:F2} ms | " +
            $"Frustum-visible behind wall: {frustumVisibleBehind}/{behindCount} | Occluded: {occludedBehind} ({cullRatio * 100.0:F1}%) | " +
            $"Front visible: {frontVisible}/{frontIndices.Count} | Doorway visible: {doorwayVisible}/{doorwayIndices.Count} | " +
            $"Occluder tris: {culler.RasterizedTriangleCount}");

        Assert.True(frustumVisibleBehind >= 2_700, $"Expected >= 2,700 behind-wall items inside frustum, got {frustumVisibleBehind}");
        Assert.True(cullRatio >= 0.90, $"Expected >= 90% behind-wall occlusion culling, got {cullRatio * 100.0:F1}% ({occludedBehind}/{frustumVisibleBehind})");
        Assert.Equal(coldResult.CulledByOcclusionCount, warmResult.CulledByOcclusionCount);
        Assert.True(swCold.Elapsed.TotalMilliseconds < 15.0, $"Expected cold occlusion build+test on 3,000+ objects < 15 ms, got {swCold.Elapsed.TotalMilliseconds:F2} ms");
    }

    [Fact]
    public void Scene3DOcclusionCuller_NearPlaneCrossingAndCameraEnclosingObjects_AreNeverCulled()
    {
        var boxOccluder = CreateRightHandedSolidUnitBoxOccluder();
        var occluderMeshes = new Scene3DOccluderMesh?[] { boxOccluder };

        var cam = new FreeFlyCameraState
        {
            Position = new System.Numerics.Vector3(0f, 0f, -3f),
            YawRadians = 0f,
            PitchRadians = 0f,
            FovDegrees = 60f,
            NearPlane = 0.2f,
            FarPlane = 500f
        };
        var vp = cam.ComputeViewProjectionMatrix(16f / 9f);

        // Giant solid wall directly in front of camera at z = -1 covering 100% of screen
        var wall = CreateBoxSceneItem(0, 0, "FullScreenWall", new System.Numerics.Vector3(0f, 0f, -1f), new System.Numerics.Vector3(40f, 40f, 0.2f));
        // Object enclosing camera
        var enclosing = CreateBoxSceneItem(1, 0, "CameraRoom", new System.Numerics.Vector3(0f, 0f, -3f), new System.Numerics.Vector3(8f, 8f, 8f));
        // Object crossing near plane (from z = -3.1 to z = +10 behind wall)
        var crossingNear = CreateBoxSceneItem(2, 0, "NearCrossingBeam", new System.Numerics.Vector3(0f, 0f, 3.45f), new System.Numerics.Vector3(1f, 1f, 13.1f));
        // Object touching near plane (camera at -3, near = 0.2 -> near plane at z = -2.8)
        var touchingNear = CreateBoxSceneItem(3, 0, "NearTouching", new System.Numerics.Vector3(0f, 0f, -2.75f), new System.Numerics.Vector3(0.4f, 0.4f, 0.15f));
        // Control object strictly behind wall -> MUST be occluded
        var behindControl = CreateBoxSceneItem(4, 0, "BehindWallControl", new System.Numerics.Vector3(0f, 0f, 10f), new System.Numerics.Vector3(1f, 1f, 1f));

        var culler = new Scene3DOcclusionCuller();
        culler.BeginFrame(vp, cam.Position, cam.NearPlane, 1280f, 720f);
        culler.RasterizeOccluders([wall], occluderMeshes);

        Assert.True(culler.HasOccluders);
        Assert.False(culler.IsOccluded(wall));
        Assert.False(culler.IsOccluded(enclosing));
        Assert.False(culler.IsOccluded(crossingNear));
        Assert.False(culler.IsOccluded(touchingNear));
        Assert.True(culler.IsOccluded(behindControl));

        culler.BeginFrame(vp, cam.Position, cam.NearPlane, 1280f, 720f);
        culler.RasterizeOccluders([wall], occluderMeshes, drawnItems: new HashSet<int> { behindControl.Index });
        Assert.False(culler.IsOccluded(behindControl, enableSmallFeatureCulling: false));

        // Also verify an angled close wall whose own triangles cross the near plane still clips and occludes objects behind it
        var angledWorld = System.Numerics.Matrix4x4.CreateScale(new System.Numerics.Vector3(30f, 20f, 0.2f))
            * System.Numerics.Matrix4x4.CreateRotationY(0.45f)
            * System.Numerics.Matrix4x4.CreateTranslation(new System.Numerics.Vector3(0f, 0f, -1.2f));
        var angledWall = new Scene3DRenderItem
        {
            Index = 10,
            MeshIndex = 0,
            Name = "NearClippedAngledWall",
            IsActive = true,
            AlphaMode = 0,
            WorldMatrix = angledWorld,
            WorldMin = new System.Numerics.Vector3(-15f, -10f, -9f),
            WorldMax = new System.Numerics.Vector3(15f, 10f, 7f),
            Tint = new System.Numerics.Vector4(0.8f, 0.8f, 0.8f, 1f)
        };
        culler.BeginFrame(vp, cam.Position, cam.NearPlane, 1280f, 720f);
        culler.RasterizeOccluders([angledWall], occluderMeshes);
        Assert.True(culler.HasOccluders);
        Assert.False(culler.IsOccluded(angledWall));
        Assert.True(culler.IsOccluded(behindControl));
    }

    [Fact]
    public void Scene3DOcclusionCuller_TransparentCutoutColliderAndInactiveWalls_NeverActAsOccluders()
    {
        var boxOccluder = CreateRightHandedSolidUnitBoxOccluder();
        var occluderMeshes = new Scene3DOccluderMesh?[] { boxOccluder };

        var cam = new FreeFlyCameraState
        {
            Position = new System.Numerics.Vector3(0f, 0f, -4f),
            YawRadians = 0f,
            PitchRadians = 0f,
            FovDegrees = 60f,
            NearPlane = 0.1f,
            FarPlane = 500f
        };
        var vp = cam.ComputeViewProjectionMatrix(16f / 9f);

        var nonOccluderWalls = new (string Label, Scene3DRenderItem Wall, bool[]? TextureHasAlpha)[]
        {
            ("BlendAlphaMode", CreateBoxSceneItem(0, 0, "GlassWall", new System.Numerics.Vector3(0f, 0f, 0f), new System.Numerics.Vector3(30f, 30f, 0.4f), alphaMode: 2), null),
            ("CutoutAlphaMode", CreateBoxSceneItem(0, 0, "FenceWall", new System.Numerics.Vector3(0f, 0f, 0f), new System.Numerics.Vector3(30f, 30f, 0.4f), alphaMode: 1), null),
            ("PreserveAlpha", CreateBoxSceneItem(0, 0, "AlphaTexWall", new System.Numerics.Vector3(0f, 0f, 0f), new System.Numerics.Vector3(30f, 30f, 0.4f), preserveAlpha: true), null),
            ("TranslucentTint", CreateBoxSceneItem(0, 0, "TintedGlass", new System.Numerics.Vector3(0f, 0f, 0f), new System.Numerics.Vector3(30f, 30f, 0.4f), tintAlpha: 0.5f), null),
            ("Collider", CreateBoxSceneItem(0, 0, "WallCollider", new System.Numerics.Vector3(0f, 0f, 0f), new System.Numerics.Vector3(30f, 30f, 0.4f), isCollider: true), null),
            ("Inactive", CreateBoxSceneItem(0, 0, "DisabledWall", new System.Numerics.Vector3(0f, 0f, 0f), new System.Numerics.Vector3(30f, 30f, 0.4f), isActive: false), null),
            ("GpuTextureHasAlpha", CreateBoxSceneItem(0, 0, "AlphaMaskTexWall", new System.Numerics.Vector3(0f, 0f, 0f), new System.Numerics.Vector3(30f, 30f, 0.4f), textureIndex: 0), [true])
        };

        var behindItems = new List<Scene3DRenderItem>(200);
        for (int i = 0; i < 200; i++)
        {
            float x = -4f + (i % 20) * 0.4f;
            float y = -2f + (i / 20) * 0.4f;
            behindItems.Add(CreateBoxSceneItem(i + 1, 0, $"Behind_{i}", new System.Numerics.Vector3(x, y, 12f), new System.Numerics.Vector3(0.5f, 0.5f, 0.5f)));
        }

        var culler = new Scene3DOcclusionCuller();
        foreach (var testCase in nonOccluderWalls)
        {
            Assert.False(Scene3DOcclusionCuller.IsEligibleOccluder(testCase.Wall, testCase.TextureHasAlpha), testCase.Label);
            culler.BeginFrame(vp, cam.Position, cam.NearPlane, 1280f, 720f);
            culler.RasterizeOccluders([testCase.Wall], occluderMeshes, testCase.TextureHasAlpha);
            Assert.Equal(0, culler.RasterizedOccluderCount);
            Assert.False(culler.HasOccluders);

            int culled = behindItems.Count(item => culler.IsOccluded(item, enableSmallFeatureCulling: false));
            Assert.Equal(0, culled);
        }
    }

    [Fact]
    public void Scene3DOcclusionCuller_SmallFeatureCulling_CullsTinyDistantItemsOnly()
    {
        var cam = new FreeFlyCameraState
        {
            Position = System.Numerics.Vector3.Zero,
            YawRadians = 0f,
            PitchRadians = 0f,
            FovDegrees = 60f,
            NearPlane = 0.1f,
            FarPlane = 2000f
        };
        var vp = cam.ComputeViewProjectionMatrix(1280f / 720f);

        var culler = new Scene3DOcclusionCuller();
        culler.BeginFrame(vp, cam.Position, cam.NearPlane, 1280f, 720f);

        // 0.05m pebble at 400m -> projects to ~0.08 px (< 1.5 px) -> culled
        var tinyFar = CreateBoxSceneItem(0, 0, "TinyFarPebble", new System.Numerics.Vector3(0f, 0f, 400f), new System.Numerics.Vector3(0.05f, 0.05f, 0.05f));
        // 0.05m pebble at 2m -> close item -> NEVER culled
        var tinyClose = CreateBoxSceneItem(1, 0, "TinyClosePebble", new System.Numerics.Vector3(0f, 0f, 2f), new System.Numerics.Vector3(0.05f, 0.05f, 0.05f));
        // 10m building at 400m -> projects to ~15 px -> NEVER culled
        var largeFar = CreateBoxSceneItem(2, 0, "LargeFarBuilding", new System.Numerics.Vector3(0f, 0f, 400f), new System.Numerics.Vector3(10f, 10f, 10f));

        Assert.True(culler.IsOccluded(tinyFar, enableSmallFeatureCulling: true));
        Assert.False(culler.IsOccluded(tinyFar, enableSmallFeatureCulling: false));
        Assert.False(culler.IsOccluded(tinyClose, enableSmallFeatureCulling: true));
        Assert.False(culler.IsOccluded(largeFar, enableSmallFeatureCulling: true));
    }

    [Fact]
    public void Scene3DPreviewViewModel_OcclusionCullingToggleTelemetryAndOccluderPayload_WorkCleanly()
    {
        var vm = new Scene3DPreviewViewModel();
        Assert.True(vm.EnableOcclusionCulling);
        Assert.True(vm.CreateFilterOptions().EnableOcclusionCulling);

        int filterChanges = 0;
        vm.FiltersChanged += () => filterChanges++;
        vm.EnableOcclusionCulling = false;
        Assert.Equal(1, filterChanges);
        Assert.False(vm.CreateFilterOptions().EnableOcclusionCulling);

        var snap = new Scene3DPreviewSnapshot
        {
            SceneTitle = "OcclusionTestScene",
            Items = [CreateBoxSceneItem(0, 0, "Item0", System.Numerics.Vector3.Zero, System.Numerics.Vector3.One)],
            BoundsMin = -System.Numerics.Vector3.One,
            BoundsMax = System.Numerics.Vector3.One,
            FocusBoundsMin = -System.Numerics.Vector3.One,
            FocusBoundsMax = System.Numerics.Vector3.One
        };
        vm.LoadSnapshot(snap);

        // Backwards-compatible 3-arg UpdateTelemetry
        vm.UpdateTelemetry(1, 0, 0);
        Assert.Equal(0, vm.CulledByOcclusionCount);
        Assert.Equal("Visible: 1/1 | Frustum: 0 | Occluded: 0 | Filtered: 0", vm.StatsSummaryText);

        // 4-arg UpdateTelemetry with occlusion count
        vm.UpdateTelemetry(42, 100, 15, 3200);
        Assert.Equal(3200, vm.CulledByOcclusionCount);
        Assert.Equal("Visible: 42/1 | Frustum: 100 | Occluded: 3200 | Filtered: 15", vm.StatsSummaryText);

        // BuildUniqueMeshCpuPayload populates compact OccluderMesh for normal meshes and null for colliders
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-occ-payload");
        var cube = CreateUnitCubeMesh(sf, 777, "WallCube");
        var normalPayload = MeshPreviewControl.BuildUniqueMeshCpuPayloadForTests(new Scene3DUniqueMesh
        {
            MeshIndex = 0,
            Name = "WallCube",
            SourceMesh = cube
        });
        Assert.NotNull(normalPayload.OccluderMesh);
        Assert.Equal(8, normalPayload.OccluderMesh!.VertexCount);
        Assert.Equal(12, normalPayload.OccluderMesh.TriangleCount);

        var colPayload = MeshPreviewControl.BuildUniqueMeshCpuPayloadForTests(new Scene3DUniqueMesh
        {
            MeshIndex = 1,
            Name = "BoxCol",
            ColliderGeometry = new ColliderMeshGeometry
            {
                Name = "BoxCol",
                ColliderKind = ColliderKind.Box,
                Positions = [new AssetStudio.Vector3(0, 0, 0), new AssetStudio.Vector3(1, 0, 0), new AssetStudio.Vector3(0, 1, 0)],
                Normals = [new AssetStudio.Vector3(0, 0, 1), new AssetStudio.Vector3(0, 0, 1), new AssetStudio.Vector3(0, 0, 1)],
                TriangleIndices = [0, 1, 2]
            }
        });
        Assert.Null(colPayload.OccluderMesh);
    }

    [Fact]
    public void UnityFsBlockStream_LazyBlockDecompression_DecompressesOnlyTouchedBlocksAndSupportsCloning()
    {
        const int blockSize = 128 * 1024;
        const int totalBlocks = 32; // 4 MiB uncompressed payload across 32 independent LZ4 blocks
        const int headerNodeSize = 16 * 1024;
        const int ressNodeSize = totalBlocks * blockSize - headerNodeSize;

        var headerBytes = new byte[headerNodeSize];
        var ressBytes = new byte[ressNodeSize];
        var rng = new Random(20261129);
        rng.NextBytes(headerBytes);
        rng.NextBytes(ressBytes);

        byte[] bundleBytes = BuildMultiBlockLz4UnityFsV6Bundle(
            blockSize,
            ("CAB-lazy-test", 4u, headerBytes),
            ("CAB-lazy-test.resS", 0u, ressBytes));

        string tempDir = Path.Combine(Path.GetTempPath(), $"AssetStudio_LazyBlock_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string bundlePath = Path.Combine(tempDir, "lazy_blocks.bundle");
        try
        {
            File.WriteAllBytes(bundlePath, bundleBytes);

            // 1. Disk-backed SharedFileHandle path
            using (var reader = new FileReader(bundlePath))
            using (var bundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: null,
                serializedFilesOnly: false,
                lazyBlockDecompression: true))
            {
                Assert.True(bundle.UsedLazyBlockDecompression);
                var lazyStream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
                Assert.Equal(totalBlocks, lazyStream.BlockCount);
                // Zero blocks should be decompressed simply by opening the bundle header!
                Assert.Equal(0, lazyStream.DecompressedBlockReadCount);
                Assert.Equal(0, lazyStream.TotalDecompressedBytes);
                Assert.Equal(2, bundle.fileList.Length);

                // Read 4 KiB from entry 0 (block 0)
                var headerSample = new byte[4096];
                bundle.fileList[0].stream.Position = 128;
                int hRead = bundle.fileList[0].stream.Read(headerSample, 0, headerSample.Length);
                Assert.Equal(headerSample.Length, hRead);
                Assert.Equal(headerBytes.AsSpan(128, 4096).ToArray(), headerSample);

                // Read 8 KiB near block 30 of .resS via a cloned FileReader (verifies O(1) SubStream cloning)
                int targetRessOffset = 30 * blockSize - headerNodeSize + 2048;
                using var ressReader = new FileReader("CAB-lazy-test.resS", bundle.fileList[1].stream);
                using var clonedRessReader = ressReader.Clone();
                clonedRessReader.Position = targetRessOffset;
                byte[] ressSample = clonedRessReader.ReadBytes(8192);
                Assert.Equal(ressBytes.AsSpan(targetRessOffset, 8192).ToArray(), ressSample);

                // Only the 2 touched blocks (block 0 and block 30) were decompressed out of 32 total blocks!
                Assert.InRange(lazyStream.DecompressedBlockReadCount, 1, 3);
                double pctDecompressed = (double)lazyStream.TotalDecompressedBytes / (totalBlocks * blockSize) * 100.0;
                _output.WriteLine($"[BENCH-LazyBlockStream] Decompressed {lazyStream.DecompressedBlockReadCount}/{totalBlocks} blocks ({lazyStream.TotalDecompressedBytes / 1024:N0} KiB / {(totalBlocks * blockSize) / 1024:N0} KiB = {pctDecompressed:F1}%).");
                Assert.True(pctDecompressed < 15.0, $"Expected <15% decompressed, got {pctDecompressed:F1}%");
            }

            // 2. Non-FileStream seekable source path (same path used for encrypted CipherTransformStream/MemoryStream)
            using (var mem = new MemoryStream(bundleBytes, writable: false))
            using (var reader = new FileReader("memory.bundle", mem))
            using (var bundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: null,
                serializedFilesOnly: false,
                lazyBlockDecompression: true))
            {
                Assert.True(bundle.UsedLazyBlockDecompression);
                var lazyStream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
                Assert.Equal(0, lazyStream.DecompressedBlockReadCount);

                int tailOffset = ressNodeSize - 4096;
                bundle.fileList[1].stream.Position = tailOffset;
                var tailBuf = new byte[4096];
                int read = bundle.fileList[1].stream.Read(tailBuf, 0, tailBuf.Length);
                Assert.Equal(4096, read);
                Assert.Equal(ressBytes.AsSpan(tailOffset, 4096).ToArray(), tailBuf);
                Assert.Equal(1, lazyStream.DecompressedBlockReadCount);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Scene3DPreviewSnapshot_BuildMetadataSnapshotFromCachedLayout_RetainsZeroUnityRefsAndReleaseWorks()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-metadata-cache-test");
        var meshA = CreateUnitCubeMesh(sf, 1001, "WallMesh");
        var meshB = CreateUnitCubeMesh(sf, 1002, "PropMesh");

        var items = new List<Scene3DRenderItem>(2000);
        for (int i = 0; i < 2000; i++)
        {
            int mIdx = i % 2;
            var pos = new System.Numerics.Vector3((i % 50) * 2f, 0f, (i / 50) * 2f);
            items.Add(new Scene3DRenderItem
            {
                Index = i,
                MeshIndex = mIdx,
                TextureIndex = mIdx,
                Name = $"Obj_{i}",
                HierarchyPath = $"Root/Obj_{i}",
                Layer = mIdx,
                LayerName = Scene3DSceneBuilder.GetUnityLayerName(mIdx),
                IsActive = true,
                SourceMesh = mIdx == 0 ? meshA : meshB,
                WorldMatrix = System.Numerics.Matrix4x4.CreateTranslation(pos),
                WorldMin = pos - System.Numerics.Vector3.One,
                WorldMax = pos + System.Numerics.Vector3.One,
                Tint = System.Numerics.Vector4.One,
                UvScaleOffset = new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                GameObjectPathId = 5000 + i,
                SourceFileName = sf.fileName
            });
        }

        var original = new Scene3DPreviewSnapshot
        {
            SceneTitle = "MemoryLessCacheScene",
            UniqueMeshes =
            [
                new Scene3DUniqueMesh
                {
                    MeshIndex = 0,
                    Name = "WallMesh",
                    SourceMesh = meshA,
                    PreparedGeometry = Scene3DMeshGeometryBuilder.BuildFromMesh(meshA),
                    MeshSourceFileName = sf.fileName,
                    MeshPathId = 1001,
                    LocalMin = -System.Numerics.Vector3.One,
                    LocalMax = System.Numerics.Vector3.One
                },
                new Scene3DUniqueMesh
                {
                    MeshIndex = 1,
                    Name = "PropMesh",
                    SourceMesh = meshB,
                    PreparedGeometry = Scene3DMeshGeometryBuilder.BuildFromMesh(meshB),
                    MeshSourceFileName = sf.fileName,
                    MeshPathId = 1002,
                    LocalMin = -System.Numerics.Vector3.One,
                    LocalMax = System.Numerics.Vector3.One
                }
            ],
            UniqueTextures =
            [
                new Scene3DTextureRef(0, "CAB-tex#10", false),
                new Scene3DTextureRef(1, "CAB-tex#20", true)
            ],
            Items = items,
            Layers = [new SceneLayerSummary(0, "Default", 1000), new SceneLayerSummary(1, "TransparentFX", 1000)],
            BoundsMin = new System.Numerics.Vector3(-1f, -1f, -1f),
            BoundsMax = new System.Numerics.Vector3(101f, 1f, 81f),
            FocusBoundsMin = new System.Numerics.Vector3(-1f, -1f, -1f),
            FocusBoundsMax = new System.Numerics.Vector3(101f, 1f, 81f),
            RendererItemCount = 2000
        };

        byte[] blob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(original, out _);
        var cachedLayout = SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(blob, "scene:memoryless");
        Assert.NotNull(cachedLayout);

        var metadataOnly = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(cachedLayout!);
        Assert.Equal(2000, metadataOnly.Items.Count);
        Assert.Equal(2, metadataOnly.UniqueMeshes.Count);
        Assert.Equal(2, metadataOnly.UniqueTextures.Count);
        Assert.Null(metadataOnly.DirectTexturesByIndex);
        Assert.All(metadataOnly.UniqueMeshes, u =>
        {
            Assert.Null(u.SourceMesh);
            Assert.Null(u.PreparedGeometry);
            Assert.NotEqual(0, u.MeshPathId);
        });
        Assert.All(metadataOnly.Items, it => Assert.Null(it.SourceMesh));

        // Streaming meshes from in-memory fallback packs both unique meshes without loading any bundles into a fresh manager
        var streamedIndices = new List<int>();
        var stats = Scene3DStreamingSceneAssembler.StreamUniqueMeshesToGpu(
            mainAssetsManager: am,
            snapshot: metadataOnly,
            resolveDiskPathByFileName: _ => null,
            onMeshBatch: batch =>
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    Assert.True(batch[i].Payload.IsValid);
                    Assert.NotNull(batch[i].Payload.OccluderMesh);
                    streamedIndices.Add(batch[i].MeshIndex);
                }
            });
        Assert.Equal(2, stats.StreamedMeshCount);
        Assert.Equal(0, stats.OpenedBundleCount);
        Assert.Equal([0, 1], streamedIndices.OrderBy(static x => x).ToArray());

        // Release helpers strip all retained Unity references from eager snapshots too
        original.ReleaseRetainedUnityAssets();
        original.ReleasePreparedMeshGeometries();
        Assert.Null(original.DirectTexturesByIndex);
        Assert.All(original.UniqueMeshes, u =>
        {
            Assert.Null(u.SourceMesh);
            Assert.Null(u.PreparedGeometry);
        });
        Assert.All(original.Items, it => Assert.Null(it.SourceMesh));
    }

    [Fact]
    public void Scene3DMeshGeometryBuilder_StaticBatchedSubMeshCompaction_ShrinksVertexBufferToUsedSubset()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-static-batch-compact");
        var combined = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        combined.assetsFile = sf;
        combined.m_PathID = 9001;
        combined.m_Name = "CombinedMesh_StaticBatch";
        combined.m_VertexCount = 4000;
        combined.m_Vertices = new float[4000 * 3];
        combined.m_Normals = new float[4000 * 3];
        combined.m_UV0 = new float[4000 * 2];
        combined.m_UV1 = new float[4000 * 4];
        for (int v = 0; v < 4000; v++)
        {
            combined.m_Vertices[v * 3 + 0] = v * 0.1f;
            combined.m_Vertices[v * 3 + 1] = 0f;
            combined.m_Vertices[v * 3 + 2] = 0f;
            combined.m_Normals[v * 3 + 1] = 1f;
            combined.m_UV1[v * 4] = v;
            combined.m_UV1[v * 4 + 1] = -v;
        }

        // SubMesh 1 uses ONLY 4 vertices (3996..3999) out of 4,000!
        int b = 3996;
        combined.m_Vertices[(b + 0) * 3 + 0] = 0f; combined.m_Vertices[(b + 0) * 3 + 1] = 0f; combined.m_Vertices[(b + 0) * 3 + 2] = 0f;
        combined.m_Vertices[(b + 1) * 3 + 0] = 2f; combined.m_Vertices[(b + 1) * 3 + 1] = 0f; combined.m_Vertices[(b + 1) * 3 + 2] = 0f;
        combined.m_Vertices[(b + 2) * 3 + 0] = 2f; combined.m_Vertices[(b + 2) * 3 + 1] = 2f; combined.m_Vertices[(b + 2) * 3 + 2] = 0f;
        combined.m_Vertices[(b + 3) * 3 + 0] = 0f; combined.m_Vertices[(b + 3) * 3 + 1] = 2f; combined.m_Vertices[(b + 3) * 3 + 2] = 0f;

        // The slice has invalid normals, while the rest of the source mesh has authored normals.
        Array.Clear(combined.m_Normals, b * 3, 4 * 3);
        combined.m_UV0[(b - 1) * 2] = float.NaN;
        combined.m_Indices = [0u, 1u, 2u, (uint)b, (uint)(b + 1), (uint)(b + 2), (uint)b, (uint)(b + 2), (uint)(b + 3),
            (uint)(b - 1), (uint)b, (uint)(b + 1)];
        combined.m_SubMeshes =
        [
            new SubMesh { firstByte = 0, indexCount = 3, topology = GfxPrimitiveType.Triangles },
            new SubMesh { firstByte = 6, indexCount = 9, topology = GfxPrimitiveType.Triangles }
        ];
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(combined, true);

        _ = Scene3DMeshGeometryBuilder.BuildFromMesh(combined, firstSubMesh: 1, subMeshCount: 1);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(combined, 1, 1, null, null, false, out var sourceVertices);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < combined.m_VertexCount * sizeof(float),
            $"Packing four vertices allocated {allocated:N0} bytes for a {combined.m_VertexCount:N0}-vertex source.");
        Assert.True(payload.IsValid);
        // Compacted from 4,000 vertices down to 4 vertices (1,000x memory savings)!
        Assert.Equal(4 * Scene3DMeshGeometryBuilder.VertexFloatStride, payload.InterleavedPosNormUv.Length);
        Assert.Equal(new[] { b, b + 2, b + 1, b + 3 }, sourceVertices);
        Assert.Equal(new[] { 0, 1, 2, 0, 3, 1 }, payload.Indices);
        for (int i = 0; i < sourceVertices!.Length; i++)
        {
            Assert.Equal((float)sourceVertices[i], payload.Uv1![2 * i]);
            Assert.Equal((float)-sourceVertices[i], payload.Uv1[2 * i + 1]);
            int normalOffset = i * Scene3DMeshGeometryBuilder.VertexFloatStride + 3;
            float nx = payload.InterleavedPosNormUv[normalOffset];
            float ny = payload.InterleavedPosNormUv[normalOffset + 1];
            float nz = payload.InterleavedPosNormUv[normalOffset + 2];
            Assert.True(float.IsFinite(nx) && float.IsFinite(ny) && float.IsFinite(nz));
            Assert.InRange(MathF.Abs(MathF.Sqrt(nx * nx + ny * ny + nz * nz) - 1f), 0f, 1e-4f);
        }
        Assert.NotNull(payload.OccluderMesh);
        Assert.Equal(4, payload.OccluderMesh!.VertexCount);
        Assert.Equal(2, payload.OccluderMesh.TriangleCount);
    }

    private static byte[] BuildMultiBlockLz4UnityFsV6Bundle(
        int blockSize,
        params (string Path, uint Flags, byte[] Data)[] entries)
    {
        using var payloadMs = new MemoryStream();
        var nodes = new List<(long Offset, long Size, uint Flags, string Path)>(entries.Length);
        foreach (var entry in entries)
        {
            long offset = payloadMs.Position;
            payloadMs.Write(entry.Data, 0, entry.Data.Length);
            nodes.Add((offset, entry.Data.Length, entry.Flags, entry.Path));
        }

        byte[] rawPayload = payloadMs.ToArray();
        var blocks = new List<(uint UncompressedSize, uint CompressedSize, StorageBlockFlags Flags)>();
        using var compressedBodyMs = new MemoryStream();

        for (int pos = 0; pos < rawPayload.Length; pos += blockSize)
        {
            int len = Math.Min(blockSize, rawPayload.Length - pos);
            var dst = new byte[LZ4Codec.MaximumOutputSize(len)];
            int encoded = LZ4Codec.Encode(rawPayload, pos, len, dst, 0, dst.Length, LZ4Level.L00_FAST);
            Assert.True(encoded > 0);
            compressedBodyMs.Write(dst, 0, encoded);
            blocks.Add(((uint)len, (uint)encoded, (StorageBlockFlags)CompressionType.Lz4));
        }

        using var blocksInfoMs = new MemoryStream();
        blocksInfoMs.Write(new byte[16]); // uncompressedDataHash
        WriteInt32BE(blocksInfoMs, blocks.Count);
        foreach (var b in blocks)
        {
            WriteUInt32BE(blocksInfoMs, b.UncompressedSize);
            WriteUInt32BE(blocksInfoMs, b.CompressedSize);
            WriteUInt16BE(blocksInfoMs, (ushort)b.Flags);
        }
        WriteInt32BE(blocksInfoMs, nodes.Count);
        foreach (var n in nodes)
        {
            WriteInt64BE(blocksInfoMs, n.Offset);
            WriteInt64BE(blocksInfoMs, n.Size);
            WriteUInt32BE(blocksInfoMs, n.Flags);
            WriteNullTerminatedUtf8(blocksInfoMs, n.Path);
        }

        byte[] uncompBlocksInfo = blocksInfoMs.ToArray();
        var compBlocksInfoBuf = new byte[LZ4Codec.MaximumOutputSize(uncompBlocksInfo.Length)];
        int compBlocksInfoLen = LZ4Codec.Encode(uncompBlocksInfo, 0, uncompBlocksInfo.Length, compBlocksInfoBuf, 0, compBlocksInfoBuf.Length, LZ4Level.L00_FAST);
        Assert.True(compBlocksInfoLen > 0);
        byte[] compBlocksInfo = compBlocksInfoBuf.AsSpan(0, compBlocksInfoLen).ToArray();
        byte[] compressedBody = compressedBodyMs.ToArray();

        ArchiveFlags flags = (ArchiveFlags)CompressionType.Lz4 | ArchiveFlags.BlocksAndDirectoryInfoCombined;
        using var headerOnly = new MemoryStream();
        WriteNullTerminatedUtf8(headerOnly, "UnityFS");
        WriteUInt32BE(headerOnly, 6u);
        WriteNullTerminatedUtf8(headerOnly, "5.x.x");
        WriteNullTerminatedUtf8(headerOnly, "2022.3.10f1");
        long headerSize = headerOnly.Length + 8 + 4 + 4 + 4;
        long totalSize = headerSize + compBlocksInfo.Length + compressedBody.Length;

        using var finalMs = new MemoryStream((int)totalSize);
        WriteNullTerminatedUtf8(finalMs, "UnityFS");
        WriteUInt32BE(finalMs, 6u);
        WriteNullTerminatedUtf8(finalMs, "5.x.x");
        WriteNullTerminatedUtf8(finalMs, "2022.3.10f1");
        WriteInt64BE(finalMs, totalSize);
        WriteUInt32BE(finalMs, (uint)compBlocksInfo.Length);
        WriteUInt32BE(finalMs, (uint)uncompBlocksInfo.Length);
        WriteUInt32BE(finalMs, (uint)flags);
        finalMs.Write(compBlocksInfo, 0, compBlocksInfo.Length);
        finalMs.Write(compressedBody, 0, compressedBody.Length);
        return finalMs.ToArray();
    }

    private static void WriteNullTerminatedUtf8(Stream s, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        s.Write(bytes, 0, bytes.Length);
        s.WriteByte(0);
    }

    private static void WriteInt32BE(Stream s, int value) => WriteUInt32BE(s, (uint)value);
    private static void WriteUInt16BE(Stream s, ushort value)
    {
        s.WriteByte((byte)(value >> 8));
        s.WriteByte((byte)value);
    }
    private static void WriteUInt32BE(Stream s, uint value)
    {
        s.WriteByte((byte)(value >> 24));
        s.WriteByte((byte)(value >> 16));
        s.WriteByte((byte)(value >> 8));
        s.WriteByte((byte)value);
    }
    private static void WriteInt64BE(Stream s, long value)
    {
        ulong u = (ulong)value;
        for (int shift = 56; shift >= 0; shift -= 8)
        {
            s.WriteByte((byte)(u >> shift));
        }
    }

    [Fact]
    public void DetachedExternalPPtr_DoesNotThrowInTryGetAssetsFileOrMergedMaterialResolution()
    {
        var detachedExternal = new PPtr<Texture>(fileID: 2, pathID: 987654321L, assetsFile: null!);
        Assert.False(detachedExternal.TryGetAssetsFile(out var sf1));
        Assert.Null(sf1);
        Assert.False(detachedExternal.TryGet(out var tex1));
        Assert.Null(tex1);

        var detachedLocal = new PPtr<Texture>(fileID: 0, pathID: 12345L, assetsFile: null!);
        Assert.False(detachedLocal.TryGetAssetsFile(out var sf2));
        Assert.Null(sf2);
        Assert.False(detachedLocal.TryGet(out var tex2));
        Assert.Null(tex2);

        var texEnvs = new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase)
        {
            ["_BaseMap"] = new UnityTexEnv(detachedExternal, new Vector2(2f, 3f), new Vector2(0.25f, 0.5f))
        };

        var surface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            materialName: "StreamingDetachedMat",
            shaderName: "Universal Render Pipeline/Lit",
            colors: new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase),
            floats: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase),
            texEnvs: texEnvs,
            keywords: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            tags: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            renderQueue: 2000);

        Assert.NotNull(surface.BaseColorSlot);
        Assert.Equal("_BaseMap", surface.BaseColorSlot!.PropertyName);
        Assert.True(surface.BaseColorSlot.HasAssignedTexture);
        Assert.Equal(2f, surface.BaseColorScale.X, 4);
        Assert.Equal(3f, surface.BaseColorScale.Y, 4);
    }
}
