#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio.Avalonia.Services;
using K4os.Compression.LZ4;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;

public sealed class SceneConstructionPerformanceTests
{
    private readonly ITestOutputHelper _output;

    public SceneConstructionPerformanceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // =========================================================================
    // Foco 1: Direct Mesh -> Scene3DMeshGeometryPayload Fast Path
    // =========================================================================

    [Fact]
    public void DirectMeshFastPath_Unity2018Plus_MatchesLegacyBitForBit_AndKeepsMeshUnprocessed()
    {
        var sf = CreateSyntheticSerializedFile("CAB-mesh_fastpath_2022", [2022, 3, 56, 1]);
        var meshFast = BuildSyntheticUnprocessedMesh2022(sf, pathId: 1001, vertexCount: 3000, useDeferredBuffers: false, bigEndian: false);
        var meshLegacy = BuildSyntheticUnprocessedMesh2022(sf, pathId: 1002, vertexCount: 3000, useDeferredBuffers: false, bigEndian: false);

        Assert.True(meshFast.CanUseDirectSceneFastPath());
        Assert.False(meshFast.IsDataProcessed);

        // Force legacy path on meshLegacy
        meshLegacy.EnsureProcessed();
        Assert.True(meshLegacy.IsDataProcessed);
        Assert.False(meshLegacy.CanUseDirectSceneFastPath());

        // 1) Full mesh parity
        var fastFull = Scene3DMeshGeometryBuilder.BuildFromMesh(meshFast, firstSubMesh: 0, subMeshCount: 0);
        var legacyFull = Scene3DMeshGeometryBuilder.BuildFromMesh(meshLegacy, firstSubMesh: 0, subMeshCount: 0);

        AssertPayloadBitForBitEqual(legacyFull, fastFull);
        Assert.False(meshFast.IsDataProcessed);
        Assert.Null(meshFast.m_Vertices);
        Assert.Null(meshFast.m_Normals);
        Assert.Null(meshFast.m_Tangents);
        Assert.Null(meshFast.m_Colors);
        Assert.Null(meshFast.m_UV2);
        Assert.Null(meshFast.m_Skin);
        Assert.Empty(meshFast.m_Indices);

        // 2) Multi-submesh static batch parity using reusable MeshDirectSceneReadContext
        using (var readCtx = new MeshDirectSceneReadContext())
        {
            for (int sub = 0; sub < 3; sub++)
            {
                var fastSlice = Scene3DMeshGeometryBuilder.BuildFromMesh(meshFast, firstSubMesh: sub, subMeshCount: 1, readCtx);
                var legacySlice = Scene3DMeshGeometryBuilder.BuildFromMesh(meshLegacy, firstSubMesh: sub, subMeshCount: 1);
                AssertPayloadBitForBitEqual(legacySlice, fastSlice);
            }
        }

        // Mesh must still be untouched after direct extraction, and later EnsureProcessed() must succeed identically!
        Assert.False(meshFast.IsDataProcessed);
        meshFast.EnsureProcessed();
        Assert.True(meshFast.IsDataProcessed);
        Assert.Equal(meshLegacy.m_VertexCount, meshFast.m_VertexCount);
        Assert.Equal(meshLegacy.m_Vertices, meshFast.m_Vertices);
        Assert.Equal(meshLegacy.m_Tangents, meshFast.m_Tangents);
        Assert.Equal(meshLegacy.m_Indices, meshFast.m_Indices);
        Assert.NotNull(meshFast.m_Skin);
        Assert.Equal(meshLegacy.m_Skin!.Length, meshFast.m_Skin!.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectMeshFastPath_DeferredInlineBuffers_MatchesLegacyBitForBit(bool bigEndian)
    {
        var sf = CreateSyntheticSerializedFile("CAB-mesh_deferred", [2022, 3, 56, 1]);
        var meshFast = BuildSyntheticUnprocessedMesh2022(sf, pathId: 2001, vertexCount: 2400, useDeferredBuffers: true, bigEndian: bigEndian);
        var meshLegacy = BuildSyntheticUnprocessedMesh2022(sf, pathId: 2002, vertexCount: 2400, useDeferredBuffers: true, bigEndian: bigEndian);

        Assert.True(meshFast.CanUseDirectSceneFastPath());
        meshLegacy.EnsureProcessed();

        // Single-slice deferred read (no context -> reads only slice byte range)
        var fastSingle = Scene3DMeshGeometryBuilder.BuildFromMesh(meshFast, firstSubMesh: 1, subMeshCount: 1);
        var legacySingle = Scene3DMeshGeometryBuilder.BuildFromMesh(meshLegacy, firstSubMesh: 1, subMeshCount: 1);
        AssertPayloadBitForBitEqual(legacySingle, fastSingle);
        Assert.False(meshFast.IsDataProcessed);

        // Multi-slice deferred read with reusable context
        using var readCtx = new MeshDirectSceneReadContext();
        for (int sub = 0; sub < 3; sub++)
        {
            var fastSlice = Scene3DMeshGeometryBuilder.BuildFromMesh(meshFast, firstSubMesh: sub, subMeshCount: 1, readCtx);
            var legacySlice = Scene3DMeshGeometryBuilder.BuildFromMesh(meshLegacy, firstSubMesh: sub, subMeshCount: 1);
            AssertPayloadBitForBitEqual(legacySlice, fastSlice);
        }

        Assert.False(meshFast.IsDataProcessed);
        meshFast.EnsureProcessed();
        Assert.Equal(meshLegacy.m_Vertices, meshFast.m_Vertices);
        Assert.Equal(meshLegacy.m_Indices, meshFast.m_Indices);
    }

    [Fact]
    public void DirectMeshFastPath_Unity5ChannelLayout_MatchesLegacyBitForBit()
    {
        var sf = CreateSyntheticSerializedFile("CAB-mesh_unity5", [5, 6, 7, 1]);
        var meshFast = BuildSyntheticUnprocessedMeshUnity5(sf, pathId: 3001, vertexCount: 600);
        var meshLegacy = BuildSyntheticUnprocessedMeshUnity5(sf, pathId: 3002, vertexCount: 600);

        Assert.True(meshFast.CanUseDirectSceneFastPath());
        meshLegacy.EnsureProcessed();

        var fastPayload = Scene3DMeshGeometryBuilder.BuildFromMesh(meshFast, firstSubMesh: 0, subMeshCount: 0);
        var legacyPayload = Scene3DMeshGeometryBuilder.BuildFromMesh(meshLegacy, firstSubMesh: 0, subMeshCount: 0);

        AssertPayloadBitForBitEqual(legacyPayload, fastPayload);
        Assert.False(meshFast.IsDataProcessed);
    }

    [Fact]
    public void DirectMeshFastPath_LargeSkinnedStaticBatchSlice_AllocatesFarLessThanLegacy()
    {
        var sf = CreateSyntheticSerializedFile("CAB-mesh_alloc_bench", [2022, 3, 56, 1]);
        const int totalVerts = 24000;

        // Warmup JIT
        var warmFast = BuildSyntheticUnprocessedMesh2022(sf, pathId: 4000, vertexCount: 300, useDeferredBuffers: false, bigEndian: false);
        _ = Scene3DMeshGeometryBuilder.BuildFromMesh(warmFast, firstSubMesh: 1, subMeshCount: 1);

        var meshFast = BuildSyntheticUnprocessedMesh2022(sf, pathId: 4001, vertexCount: totalVerts, useDeferredBuffers: false, bigEndian: false);
        var meshLegacy = BuildSyntheticUnprocessedMesh2022(sf, pathId: 4002, vertexCount: totalVerts, useDeferredBuffers: false, bigEndian: false);

        long fastBefore = GC.GetAllocatedBytesForCurrentThread();
        var fastSlice = Scene3DMeshGeometryBuilder.BuildFromMesh(meshFast, firstSubMesh: 1, subMeshCount: 1);
        long fastAlloc = GC.GetAllocatedBytesForCurrentThread() - fastBefore;

        long legacyBefore = GC.GetAllocatedBytesForCurrentThread();
        meshLegacy.EnsureProcessed();
        var legacySlice = Scene3DMeshGeometryBuilder.BuildFromMesh(meshLegacy, firstSubMesh: 1, subMeshCount: 1);
        long legacyAlloc = GC.GetAllocatedBytesForCurrentThread() - legacyBefore;

        AssertPayloadBitForBitEqual(legacySlice, fastSlice);
        _output.WriteLine($"DirectMeshFastPath slice alloc={fastAlloc:N0} B vs Legacy EnsureProcessed+Build alloc={legacyAlloc:N0} B (ratio={(double)legacyAlloc / Math.Max(1, fastAlloc):F1}x)");
        Assert.True(fastAlloc * 5 < legacyAlloc, $"Expected direct fast path ({fastAlloc:N0} B) to allocate <20% of legacy ({legacyAlloc:N0} B).");
    }

    // =========================================================================
    // Foco 2: Offset-Ordered Bundle Reading & LZ4 Cache Locality
    // =========================================================================

    [Fact]
    public void OffsetOrderedBundleReading_SortsMonotonically_AndReducesLz4BlockDecompressions()
    {
        const int blockCount = 24;
        const int blockSize = 16 * 1024;
        byte[] payload = new byte[blockCount * blockSize];
        var rng = new Random(1337);
        for (int b = 0; b < blockCount; b++)
        {
            // Repeating structured pattern so LZ4 compresses well while remaining distinct per block.
            int baseOff = b * blockSize;
            for (int i = 0; i < blockSize; i++)
            {
                payload[baseOff + i] = (byte)((b * 37 + (i & 0x3F) + rng.Next(0, 3)) & 0xFF);
            }
        }

        byte[] bundleBytes = BuildLz4UnityFsBundle([("CAB-ordered_test", payload, 4u)], blockSize);
        string tempDir = Path.Combine(Path.GetTempPath(), "as_offset_order_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "ordered.bundle");
            File.WriteAllBytes(bundlePath, bundleBytes);

            // Build 48 reads (2 reads per block) in worst-case ping-pong order: 0, 23, 1, 22, ..., then 0, 23, ...
            var unorderedOffsets = new List<long>(blockCount * 2);
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < blockCount / 2; i++)
                {
                    unorderedOffsets.Add((long)i * blockSize + pass * 1024);
                    unorderedOffsets.Add((long)(blockCount - 1 - i) * blockSize + pass * 1024);
                }
            }

            long unorderedBlockReads;
            using (var reader = new FileReader(bundlePath))
            using (var bundle = new BundleFile(reader, decompressionCache: null, allowParallelDecompression: false, lowMemoryThresholdOverride: 0, serializedFilesOnly: false, lazyBlockDecompression: true))
            {
                Assert.True(bundle.UsedLazyBlockDecompression);
                var blockStream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
                var nodeStream = bundle.fileList[0].stream;
                var scratch = new byte[256];
                foreach (long off in unorderedOffsets)
                {
                    nodeStream.Position = off;
                    nodeStream.ReadExactly(scratch);
                }
                unorderedBlockReads = blockStream.DecompressedBlockReadCount;
            }

            var orderedOffsets = new List<long>(unorderedOffsets);
            orderedOffsets.Sort();

            long orderedBlockReads;
            using (var reader = new FileReader(bundlePath))
            using (var bundle = new BundleFile(reader, decompressionCache: null, allowParallelDecompression: false, lowMemoryThresholdOverride: 0, serializedFilesOnly: false, lazyBlockDecompression: true))
            {
                var blockStream = Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
                var nodeStream = bundle.fileList[0].stream;
                var scratch = new byte[256];
                foreach (long off in orderedOffsets)
                {
                    nodeStream.Position = off;
                    nodeStream.ReadExactly(scratch);
                }
                orderedBlockReads = blockStream.DecompressedBlockReadCount;
            }

            _output.WriteLine($"LZ4 DecompressedBlockReadCount: ordered={orderedBlockReads} vs ping-pong unordered={unorderedBlockReads}");
            Assert.Equal(blockCount, orderedBlockReads);
            Assert.True(orderedBlockReads < unorderedBlockReads, $"Expected offset-ordered reads ({orderedBlockReads}) < unordered reads ({unorderedBlockReads}).");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EphemeralBundleScope_TryGetObjectSortKey_OrdersMultiFileAndByteStartMonotonically()
    {
        var manager = new AssetsManager();
        var sf0 = CreateSyntheticSerializedFile("CAB-file_a", [2022, 3, 56, 1], manager);
        var sf1 = CreateSyntheticSerializedFile("CAB-file_b", [2022, 3, 56, 1], manager);

        // Populate m_Objects out of PathID order with known byteStart offsets
        sf0.m_Objects.Add(new ObjectInfo { m_PathID = 50, byteStart = 4096, byteSize = 128, classID = (int)ClassIDType.Mesh });
        sf0.m_Objects.Add(new ObjectInfo { m_PathID = 10, byteStart = 128, byteSize = 128, classID = (int)ClassIDType.Mesh });
        sf0.m_Objects.Add(new ObjectInfo { m_PathID = 30, byteStart = 1024, byteSize = 128, classID = (int)ClassIDType.Mesh });
        sf1.m_Objects.Add(new ObjectInfo { m_PathID = 99, byteStart = 256, byteSize = 128, classID = (int)ClassIDType.Mesh });
        sf1.m_Objects.Add(new ObjectInfo { m_PathID = 11, byteStart = 2048, byteSize = 128, classID = (int)ClassIDType.Mesh });

        // Build ObjectInfoDic so TryGetObjectMetadata resolves in O(1)
        sf0.ObjectInfoDic = new Dictionary<long, ObjectInfo> { [50] = sf0.m_Objects[0], [10] = sf0.m_Objects[1], [30] = sf0.m_Objects[2] };
        sf1.ObjectInfoDic = new Dictionary<long, ObjectInfo> { [99] = sf1.m_Objects[0], [11] = sf1.m_Objects[1] };

        using var scope = new Scene3DEphemeralBundleScope(
            "synthetic.bundle",
            manager,
            new List<SerializedFile> { sf0, sf1 },
            new List<UnityFsBlockStream>());

        var requests = new List<(string File, long PathId)>
        {
            ("CAB-file_b", 11),
            ("CAB-file_a", 50),
            ("CAB-file_b", 99),
            ("CAB-file_a", 10),
            ("CAB-file_a", 30),
        };

        requests.Sort((a, b) =>
        {
            Assert.True(scope.TryGetObjectSortKey(a.File, a.PathId, out int foA, out long offA));
            Assert.True(scope.TryGetObjectSortKey(b.File, b.PathId, out int foB, out long offB));
            int cmp = foA.CompareTo(foB);
            return cmp != 0 ? cmp : offA.CompareTo(offB);
        });

        Assert.Equal(
            new[]
            {
                ("CAB-file_a", 10L),
                ("CAB-file_a", 30L),
                ("CAB-file_a", 50L),
                ("CAB-file_b", 99L),
                ("CAB-file_b", 11L),
            },
            requests);
    }

    // =========================================================================
    // Foco 3: Flat Transform Solver & Zero-Intermediate-Alloc HierarchyPath
    // =========================================================================

    [Fact]
    public void FlatTransformSolver_MatchesLegacyMatricesPathsActiveAndCycles_WithLowerAllocations()
    {
        var sf = CreateSyntheticSerializedFile("CAB-transform_solver", [2022, 3, 56, 1]);
        var rng = new Random(4242);

        // Build a 3,500-node hierarchy (depth up to 10, mixed rotations/scales/inactive subtrees/empty names)
        const int totalNodes = 3500;
        var gameObjects = new List<GameObject>(totalNodes);
        var transforms = new List<Transform>(totalNodes);

        for (int i = 0; i < totalNodes; i++)
        {
            long goPathId = 10_000 + i * 2L;
            long trPathId = 10_000 + i * 2L + 1;
            var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
            go.assetsFile = sf;
            go.m_PathID = goPathId;
            go.type = ClassIDType.GameObject;
            go.m_Name = (i % 97 == 0) ? "   " : $"Node_{i}";
            go.m_IsActive = (i % 19) != 0;

            var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
            tr.assetsFile = sf;
            tr.m_PathID = trPathId;
            tr.type = ClassIDType.Transform;
            tr.m_GameObject = CreatePPtr<GameObject>(sf, goPathId);
            tr.m_LocalPosition = new AssetStudio.Vector3(
                (float)(rng.NextDouble() * 20.0 - 10.0),
                (float)(rng.NextDouble() * 20.0 - 10.0),
                (float)(rng.NextDouble() * 20.0 - 10.0));
            tr.m_LocalScale = new AssetStudio.Vector3(
                (float)(0.25 + rng.NextDouble() * 2.5),
                (float)(0.25 + rng.NextDouble() * 2.5),
                (float)(0.25 + rng.NextDouble() * 2.5));

            if (i % 4 == 0)
            {
                // Identity rotation fast path
                tr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);
            }
            else if (i % 31 == 0)
            {
                // Zero-length degenerate quaternion
                tr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 0f);
            }
            else
            {
                // Arbitrary non-unit quaternion (tests normalization)
                tr.m_LocalRotation = new AssetStudio.Quaternion(
                    (float)(rng.NextDouble() * 4.0 - 2.0),
                    (float)(rng.NextDouble() * 4.0 - 2.0),
                    (float)(rng.NextDouble() * 4.0 - 2.0),
                    (float)(rng.NextDouble() * 4.0 - 2.0));
            }

            if (i > 0)
            {
                // Create deep chains (depth ~8-10) for leaves
                int parentIdx = i < 20 ? (i - 1) / 2 : (i % 5 == 0 ? rng.Next(0, i) : Math.Max(0, i - 1 - (i % 7)));
                tr.m_Father = CreatePPtr<Transform>(sf, transforms[parentIdx].m_PathID);
            }
            else
            {
                tr.m_Father = CreatePPtr<Transform>(sf, 0);
            }

            go.m_Transform = tr;
            sf.AddObject(go);
            sf.AddObject(tr);
            gameObjects.Add(go);
            transforms.Add(tr);
        }

        // Verify direct local TRS matrix exact match against System.Numerics S * R * T
        for (int i = 0; i < totalNodes; i++)
        {
            var tr = transforms[i];
            var q = new System.Numerics.Quaternion(tr.m_LocalRotation.X, tr.m_LocalRotation.Y, tr.m_LocalRotation.Z, tr.m_LocalRotation.W);
            q = q.LengthSquared() < 1e-8f ? System.Numerics.Quaternion.Identity : System.Numerics.Quaternion.Normalize(q);
            Matrix4x4 expectedLocal = Matrix4x4.CreateScale(tr.m_LocalScale.X, tr.m_LocalScale.Y, tr.m_LocalScale.Z)
                * Matrix4x4.CreateFromQuaternion(q)
                * Matrix4x4.CreateTranslation(tr.m_LocalPosition.X, tr.m_LocalPosition.Y, tr.m_LocalPosition.Z);
            Matrix4x4 actualLocal = Scene3DFlatTransformSolver.BuildLocalMatrixDirect(tr);
            AssertMatrixClose(expectedLocal, actualLocal, 1e-4f);
        }

        // Query the leaf third of the scene (simulating 1,000+ renderers under deep container hierarchy)
        int leafStart = totalNodes * 2 / 3;

        // Legacy solve
        long legacyAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var legacyWorldCache = new Dictionary<Transform, Matrix4x4>(totalNodes / 2, ReferenceEqualityComparer.Instance);
        var legacyPathCache = new Dictionary<Transform, string>(totalNodes / 3, ReferenceEqualityComparer.Instance);
        var legacyActiveCache = new Dictionary<Transform, bool>(totalNodes / 2, ReferenceEqualityComparer.Instance);
        var legacyVisiting = new HashSet<Transform>(ReferenceEqualityComparer.Instance);
        var legacyWorlds = new Matrix4x4[totalNodes - leafStart];
        var legacyPaths = new string[totalNodes - leafStart];
        var legacyActives = new bool[totalNodes - leafStart];
        for (int i = leafStart; i < totalNodes; i++)
        {
            int k = i - leafStart;
            legacyWorlds[k] = Scene3DSceneBuilder.ResolveWorldMatrix(transforms[i], legacyWorldCache, legacyVisiting);
            legacyPaths[k] = Scene3DSceneBuilder.ResolveHierarchyPath(transforms[i], legacyPathCache, legacyVisiting);
            legacyActives[k] = Scene3DSceneBuilder.ResolveEffectiveActive(gameObjects[i], transforms[i], legacyActiveCache);
        }
        long legacyAlloc = GC.GetAllocatedBytesForCurrentThread() - legacyAllocBefore;

        // Flat solver
        long flatAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var flatSolver = new Scene3DFlatTransformSolver(totalNodes / 2);
        var flatWorlds = new Matrix4x4[totalNodes - leafStart];
        var flatPaths = new string[totalNodes - leafStart];
        var flatActives = new bool[totalNodes - leafStart];
        for (int i = leafStart; i < totalNodes; i++)
        {
            int k = i - leafStart;
            flatWorlds[k] = flatSolver.ResolveWorldMatrixLH(transforms[i]);
            flatPaths[k] = flatSolver.ResolveHierarchyPath(transforms[i]);
            flatActives[k] = flatSolver.ResolveEffectiveActive(gameObjects[i], transforms[i]);
        }
        long flatAlloc = GC.GetAllocatedBytesForCurrentThread() - flatAllocBefore;

        for (int k = 0; k < legacyWorlds.Length; k++)
        {
            AssertMatrixClose(legacyWorlds[k], flatWorlds[k], 1e-2f);
            Assert.Equal(legacyPaths[k], flatPaths[k]);
            Assert.Equal(legacyActives[k], flatActives[k]);
        }

        _output.WriteLine($"Transform solver alloc (leaf query over {totalNodes} nodes): flat={flatAlloc:N0} B vs legacy={legacyAlloc:N0} B (ratio={(double)legacyAlloc / Math.Max(1, flatAlloc):F2}x)");
        Assert.True(flatAlloc < legacyAlloc, $"Expected flat solver ({flatAlloc:N0} B) to allocate less than legacy ({legacyAlloc:N0} B).");

        // Cycle safety test: A -> B -> A
        var goA = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        goA.assetsFile = sf; goA.m_PathID = 90001; goA.m_Name = "CycleA"; goA.m_IsActive = true;
        var trA = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        trA.assetsFile = sf; trA.m_PathID = 90002; trA.m_GameObject = CreatePPtr<GameObject>(sf, 90001);
        trA.m_LocalPosition = new AssetStudio.Vector3(1f, 2f, 3f);
        trA.m_LocalScale = new AssetStudio.Vector3(1f, 1f, 1f);
        trA.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);

        var goB = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        goB.assetsFile = sf; goB.m_PathID = 90003; goB.m_Name = "CycleB"; goB.m_IsActive = true;
        var trB = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        trB.assetsFile = sf; trB.m_PathID = 90004; trB.m_GameObject = CreatePPtr<GameObject>(sf, 90003);
        trB.m_LocalPosition = new AssetStudio.Vector3(4f, 5f, 6f);
        trB.m_LocalScale = new AssetStudio.Vector3(1f, 1f, 1f);
        trB.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);

        trA.m_Father = CreatePPtr<Transform>(sf, 90004);
        trB.m_Father = CreatePPtr<Transform>(sf, 90002);
        sf.AddObject(goA); sf.AddObject(trA); sf.AddObject(goB); sf.AddObject(trB);

        var cycleSolver = new Scene3DFlatTransformSolver(8);
        var cycleLegacyWorld = Scene3DSceneBuilder.ResolveWorldMatrix(trA, new Dictionary<Transform, Matrix4x4>(ReferenceEqualityComparer.Instance), new HashSet<Transform>(ReferenceEqualityComparer.Instance));
        var cycleFlatWorld = cycleSolver.ResolveWorldMatrixLH(trA);
        AssertMatrixClose(cycleLegacyWorld, cycleFlatWorld, 1e-5f);
        Assert.Equal("CycleB/CycleA", cycleSolver.ResolveHierarchyPath(trA));
        Assert.True(cycleSolver.ResolveEffectiveActive(goA, trA));
    }

    // =========================================================================
    // Synthetic Helpers (Zero external/local paths)
    // =========================================================================

    private static SerializedFile CreateSyntheticSerializedFile(string fileName, int[] version, AssetsManager? manager = null)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager ?? new AssetsManager();
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.version = version;
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        return sf;
    }

    private static PPtr<T> CreatePPtr<T>(SerializedFile sf, long pathId) where T : AssetStudio.Object
    {
        var pptr = (PPtr<T>)RuntimeHelpers.GetUninitializedObject(typeof(PPtr<T>));
        pptr.m_FileID = 0;
        pptr.m_PathID = pathId;
        typeof(PPtr<T>).GetField("assetsFile", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(pptr, sf);
        return pptr;
    }

    private static Mesh BuildSyntheticUnprocessedMesh2022(
        SerializedFile sf,
        long pathId,
        int vertexCount,
        bool useDeferredBuffers,
        bool bigEndian)
    {
        // Stream 0 (stride 40): Pos(Float32x3 @0), Norm(SNorm16x4 @12), Tangent(Float32x4 @20), Color(UNorm8x4 @36)
        // Stream 1 (stride 16): UV0(Float16x2 @0), UV1(Float32x2 @4), UV2(Float16x2 @12)
        // Stream 2 (stride 20): BlendWeight(Float32x4 @0), BlendIndices(UInt8x4 @16)
        const int s0Stride = 40;
        const int s1Stride = 16;
        const int s2Stride = 20;
        int s0Size = vertexCount * s0Stride;
        int s1Size = vertexCount * s1Stride;
        int s2Size = vertexCount * s2Stride;
        byte[] vBytes = new byte[s0Size + s1Size + s2Size];
        Span<byte> vSpan = vBytes;

        for (int v = 0; v < vertexCount; v++)
        {
            float angle = v * 0.031f;
            float px = MathF.Sin(angle) * (1f + (v % 11) * 0.1f);
            float py = MathF.Cos(angle) * 2f;
            float pz = (v % 37) * 0.05f - 1f;

            float nx = MathF.Cos(angle);
            float ny = MathF.Sin(angle) * 0.5f;
            float nz = 0.7f;
            float nLen = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            nx /= nLen; ny /= nLen; nz /= nLen;

            int o0 = v * s0Stride;
            WriteFloat(vSpan.Slice(o0 + 0, 4), px, bigEndian);
            WriteFloat(vSpan.Slice(o0 + 4, 4), py, bigEndian);
            WriteFloat(vSpan.Slice(o0 + 8, 4), pz, bigEndian);
            WriteInt16(vSpan.Slice(o0 + 12, 2), (short)Math.Clamp(MathF.Round(nx * 32767f), -32767f, 32767f), bigEndian);
            WriteInt16(vSpan.Slice(o0 + 14, 2), (short)Math.Clamp(MathF.Round(ny * 32767f), -32767f, 32767f), bigEndian);
            WriteInt16(vSpan.Slice(o0 + 16, 2), (short)Math.Clamp(MathF.Round(nz * 32767f), -32767f, 32767f), bigEndian);
            WriteInt16(vSpan.Slice(o0 + 18, 2), 32767, bigEndian);
            WriteFloat(vSpan.Slice(o0 + 20, 4), 1f, bigEndian);
            WriteFloat(vSpan.Slice(o0 + 24, 4), 0f, bigEndian);
            WriteFloat(vSpan.Slice(o0 + 28, 4), 0f, bigEndian);
            WriteFloat(vSpan.Slice(o0 + 32, 4), 1f, bigEndian);
            vSpan[o0 + 36] = 255; vSpan[o0 + 37] = 128; vSpan[o0 + 38] = 64; vSpan[o0 + 39] = 255;

            int o1 = s0Size + v * s1Stride;
            Half u0 = v == 7 ? Half.NaN : (Half)((v % 100) / 100f);
            Half v0 = (Half)(((v / 100) % 100) / 100f);
            WriteHalf(vSpan.Slice(o1 + 0, 2), u0, bigEndian);
            WriteHalf(vSpan.Slice(o1 + 2, 2), v0, bigEndian);
            WriteFloat(vSpan.Slice(o1 + 4, 4), (v % 50) / 50f, bigEndian);
            WriteFloat(vSpan.Slice(o1 + 8, 4), ((v / 50) % 50) / 50f, bigEndian);
            WriteHalf(vSpan.Slice(o1 + 12, 2), (Half)0.25f, bigEndian);
            WriteHalf(vSpan.Slice(o1 + 14, 2), (Half)0.75f, bigEndian);

            int o2 = s0Size + s1Size + v * s2Stride;
            WriteFloat(vSpan.Slice(o2 + 0, 4), 0.7f, bigEndian);
            WriteFloat(vSpan.Slice(o2 + 4, 4), 0.3f, bigEndian);
            WriteFloat(vSpan.Slice(o2 + 8, 4), 0f, bigEndian);
            WriteFloat(vSpan.Slice(o2 + 12, 4), 0f, bigEndian);
            vSpan[o2 + 16] = 0; vSpan[o2 + 17] = 1; vSpan[o2 + 18] = 2; vSpan[o2 + 19] = 3;
        }

        // 3 submeshes (disjoint vertex ranges using baseVertex on submeshes 1 & 2 to exercise static batch compaction!)
        int sliceVerts = vertexCount / 3;
        int trisPerSub = Math.Min(120, (sliceVerts - 3) / 3);
        int idxPerSub = trisPerSub * 3;
        uint[] rawIndices = new uint[idxPerSub * 3];
        for (int s = 0; s < 3; s++)
        {
            for (int t = 0; t < trisPerSub; t++)
            {
                int o = s * idxPerSub + t * 3;
                rawIndices[o + 0] = (uint)(t * 3 + 0);
                rawIndices[o + 1] = (uint)(t * 3 + 1);
                rawIndices[o + 2] = (uint)(t * 3 + 2);
            }
        }
        // Make one triangle in submesh 0 touch vertex 7 (which has NaN UV0!)
        rawIndices[6] = 6; rawIndices[7] = 7; rawIndices[8] = 8;

        bool use16Bit = !useDeferredBuffers; // Test both 16-bit and 32-bit indices!
        uint elemBytes = use16Bit ? 2u : 4u;

        var subMeshes = new[]
        {
            new SubMesh { firstByte = 0u, indexCount = (uint)idxPerSub, topology = GfxPrimitiveType.Triangles, baseVertex = 0u, firstVertex = 0u, vertexCount = (uint)sliceVerts },
            new SubMesh { firstByte = (uint)idxPerSub * elemBytes, indexCount = (uint)idxPerSub, topology = GfxPrimitiveType.Triangles, baseVertex = (uint)sliceVerts, firstVertex = (uint)sliceVerts, vertexCount = (uint)sliceVerts },
            new SubMesh { firstByte = (uint)(idxPerSub * 2) * elemBytes, indexCount = (uint)idxPerSub, topology = GfxPrimitiveType.Triangles, baseVertex = (uint)(sliceVerts * 2), firstVertex = (uint)(sliceVerts * 2), vertexCount = (uint)sliceVerts }
        };

        var channels = new ChannelInfo[14];
        for (int c = 0; c < channels.Length; c++) channels[c] = new ChannelInfo();
        channels[0] = new ChannelInfo { stream = 0, offset = 0, format = (byte)MeshHelper.VertexFormat.Float, dimension = 3 };
        channels[1] = new ChannelInfo { stream = 0, offset = 12, format = (byte)MeshHelper.VertexFormat.SNorm16, dimension = 4 };
        channels[2] = new ChannelInfo { stream = 0, offset = 20, format = (byte)MeshHelper.VertexFormat.Float, dimension = 4 };
        channels[3] = new ChannelInfo { stream = 0, offset = 36, format = (byte)MeshHelper.VertexFormat.UNorm8, dimension = 4 };
        channels[4] = new ChannelInfo { stream = 1, offset = 0, format = (byte)MeshHelper.VertexFormat.Float16, dimension = 2 };
        channels[5] = new ChannelInfo { stream = 1, offset = 4, format = (byte)MeshHelper.VertexFormat.Float, dimension = 2 };
        channels[6] = new ChannelInfo { stream = 1, offset = 12, format = (byte)MeshHelper.VertexFormat.Float16, dimension = 2 };
        channels[12] = new ChannelInfo { stream = 2, offset = 0, format = (byte)MeshHelper.VertexFormat.Float, dimension = 4 };
        channels[13] = new ChannelInfo { stream = 2, offset = 16, format = (byte)MeshHelper.VertexFormat.UInt8, dimension = 4 };

        var streams = new[]
        {
            new StreamInfo { channelMask = (1u << 0) | (1u << 1) | (1u << 2) | (1u << 3), offset = 0u, stride = s0Stride },
            new StreamInfo { channelMask = (1u << 4) | (1u << 5) | (1u << 6), offset = (uint)s0Size, stride = s1Stride },
            new StreamInfo { channelMask = (1u << 12) | (1u << 13), offset = (uint)(s0Size + s1Size), stride = s2Stride }
        };

        var vd = (VertexData)RuntimeHelpers.GetUninitializedObject(typeof(VertexData));
        vd.m_VertexCount = (uint)vertexCount;
        vd.m_Channels = channels;
        vd.m_Streams = streams;

        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.version = sf.version;
        mesh.m_PathID = pathId;
        mesh.type = ClassIDType.Mesh;
        mesh.m_Name = $"SyntheticMesh_{pathId}";
        mesh.m_SubMeshes = subMeshes;
        mesh.m_VertexData = vd;
        mesh.m_Indices = new List<uint>();

        var endian = bigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        SetPrivateField(mesh, "m_ProcessLock", new object());
        SetPrivateField(mesh, "m_Use16BitIndices", use16Bit);
        SetPrivateField(mesh, "m_DeferredReaderEndian", endian);

        if (useDeferredBuffers)
        {
            byte[] idxBytes = new byte[rawIndices.Length * (int)elemBytes];
            for (int i = 0; i < rawIndices.Length; i++)
            {
                if (use16Bit)
                {
                    WriteUInt16(idxBytes.AsSpan(i * 2, 2), (ushort)rawIndices[i], bigEndian);
                }
                else
                {
                    WriteUInt32(idxBytes.AsSpan(i * 4, 4), rawIndices[i], bigEndian);
                }
            }

            var combined = new byte[64 + idxBytes.Length + 32 + vBytes.Length];
            Buffer.BlockCopy(idxBytes, 0, combined, 64, idxBytes.Length);
            int vOff = 64 + idxBytes.Length + 32;
            Buffer.BlockCopy(vBytes, 0, combined, vOff, vBytes.Length);

            var memReader = new FileReader(sf.fileName, new MemoryStream(combined, writable: false)) { Endian = endian };
            sf.reader = memReader;
            SetPrivateField(mesh, "reader", new ObjectReader(memReader, sf, new ObjectInfo { byteStart = 0, byteSize = (uint)combined.Length, m_PathID = pathId }));
            SetPrivateField(mesh, "m_IndexBuffer", Array.Empty<uint>());
            SetPrivateField(mesh, "m_DeferredIndexBufferOffset", 64L);
            SetPrivateField(mesh, "m_DeferredIndexBufferByteSize", idxBytes.Length);
            vd.m_DataSize = Array.Empty<byte>();
            vd.m_DeferredDataOffset = vOff;
            vd.m_DeferredDataByteSize = vBytes.Length;
        }
        else
        {
            var dummyReader = new FileReader(sf.fileName, new MemoryStream(new byte[16], writable: false)) { Endian = endian };
            SetPrivateField(mesh, "reader", new ObjectReader(dummyReader, sf, new ObjectInfo { byteStart = 0, byteSize = 16, m_PathID = pathId }));
            SetPrivateField(mesh, "m_IndexBuffer", rawIndices);
            SetPrivateField(mesh, "m_DeferredIndexBufferOffset", -1L);
            SetPrivateField(mesh, "m_DeferredIndexBufferByteSize", 0);
            vd.m_DataSize = vBytes;
        }

        return mesh;
    }

    private static Mesh BuildSyntheticUnprocessedMeshUnity5(SerializedFile sf, long pathId, int vertexCount)
    {
        // Unity 5.6 layout: chn 0=Pos, 1=Norm, 2=Color, 3=UV0, 4=UV1
        const int stride = 44; // Pos(12) + Norm(12) + Color(4) + UV0(8) + UV1(8)
        byte[] vBytes = new byte[vertexCount * stride];
        Span<byte> vSpan = vBytes;
        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * stride;
            WriteFloat(vSpan.Slice(o + 0, 4), v * 0.01f, false);
            WriteFloat(vSpan.Slice(o + 4, 4), MathF.Sin(v * 0.1f), false);
            WriteFloat(vSpan.Slice(o + 8, 4), MathF.Cos(v * 0.1f), false);
            WriteFloat(vSpan.Slice(o + 12, 4), 0f, false);
            WriteFloat(vSpan.Slice(o + 16, 4), 1f, false);
            WriteFloat(vSpan.Slice(o + 20, 4), 0f, false);
            vSpan[o + 24] = 255; vSpan[o + 25] = 200; vSpan[o + 26] = 150; vSpan[o + 27] = 255;
            WriteFloat(vSpan.Slice(o + 28, 4), (v % 32) / 32f, false);
            WriteFloat(vSpan.Slice(o + 32, 4), (v / 32) / 32f, false);
            WriteFloat(vSpan.Slice(o + 36, 4), (v % 16) / 16f, false);
            WriteFloat(vSpan.Slice(o + 40, 4), (v / 16) / 16f, false);
        }

        int triCount = (vertexCount - 3) / 3;
        uint[] indices = new uint[triCount * 3];
        for (int t = 0; t < triCount; t++)
        {
            indices[t * 3 + 0] = (uint)(t * 3 + 0);
            indices[t * 3 + 1] = (uint)(t * 3 + 1);
            indices[t * 3 + 2] = (uint)(t * 3 + 2);
        }

        var channels = new[]
        {
            new ChannelInfo { stream = 0, offset = 0, format = (byte)MeshHelper.VertexChannelFormat.Float, dimension = 3 },
            new ChannelInfo { stream = 0, offset = 12, format = (byte)MeshHelper.VertexChannelFormat.Float, dimension = 3 },
            new ChannelInfo { stream = 0, offset = 24, format = (byte)MeshHelper.VertexChannelFormat.Color, dimension = 1 },
            new ChannelInfo { stream = 0, offset = 28, format = (byte)MeshHelper.VertexChannelFormat.Float, dimension = 2 },
            new ChannelInfo { stream = 0, offset = 36, format = (byte)MeshHelper.VertexChannelFormat.Float, dimension = 2 }
        };
        var streams = new[]
        {
            new StreamInfo { channelMask = 0b11111u, offset = 0u, stride = stride }
        };

        var vd = (VertexData)RuntimeHelpers.GetUninitializedObject(typeof(VertexData));
        vd.m_VertexCount = (uint)vertexCount;
        vd.m_Channels = channels;
        vd.m_Streams = streams;
        vd.m_DataSize = vBytes;

        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.version = sf.version;
        mesh.m_PathID = pathId;
        mesh.type = ClassIDType.Mesh;
        mesh.m_Name = $"Unity5Mesh_{pathId}";
        mesh.m_SubMeshes = new[] { new SubMesh { firstByte = 0u, indexCount = (uint)indices.Length, topology = GfxPrimitiveType.Triangles } };
        mesh.m_VertexData = vd;
        mesh.m_Indices = new List<uint>();

        var dummyReader = new FileReader(sf.fileName, new MemoryStream(new byte[16], writable: false)) { Endian = EndianType.LittleEndian };
        SetPrivateField(mesh, "reader", new ObjectReader(dummyReader, sf, new ObjectInfo { byteStart = 0, byteSize = 16, m_PathID = pathId }));
        SetPrivateField(mesh, "m_ProcessLock", new object());
        SetPrivateField(mesh, "m_Use16BitIndices", true);
        SetPrivateField(mesh, "m_DeferredReaderEndian", EndianType.LittleEndian);
        SetPrivateField(mesh, "m_IndexBuffer", indices);
        return mesh;
    }

    private static byte[] BuildLz4UnityFsBundle(IReadOnlyList<(string Path, byte[] Data, uint Flags)> nodes, int blockSize)
    {
        using var dataConcat = new MemoryStream();
        var nodeEntries = new List<(long Offset, long Size, uint Flags, string Path)>(nodes.Count);
        foreach (var node in nodes)
        {
            long offset = dataConcat.Position;
            dataConcat.Write(node.Data, 0, node.Data.Length);
            nodeEntries.Add((offset, node.Data.Length, node.Flags, node.Path));
        }

        byte[] uncompressedData = dataConcat.ToArray();
        var blocks = new List<(uint UncompressedSize, uint CompressedSize, ushort Flags, byte[] CompressedBytes)>();
        for (int pos = 0; pos < uncompressedData.Length; pos += blockSize)
        {
            int len = Math.Min(blockSize, uncompressedData.Length - pos);
            byte[] compressed = new byte[LZ4Codec.MaximumOutputSize(len)];
            int compLen = LZ4Codec.Encode(uncompressedData.AsSpan(pos, len), compressed);
            byte[] trimmed = new byte[compLen];
            Buffer.BlockCopy(compressed, 0, trimmed, 0, compLen);
            blocks.Add(((uint)len, (uint)compLen, (ushort)CompressionType.Lz4HC, trimmed));
        }

        byte[] blocksInfoUncompressed;
        using (var infoMs = new MemoryStream())
        {
            infoMs.Write(new byte[16]); // uncompressedDataHash
            WriteInt32BE(infoMs, blocks.Count);
            foreach (var b in blocks)
            {
                WriteUInt32BE(infoMs, b.UncompressedSize);
                WriteUInt32BE(infoMs, b.CompressedSize);
                WriteUInt16BE(infoMs, b.Flags);
            }
            WriteInt32BE(infoMs, nodeEntries.Count);
            foreach (var n in nodeEntries)
            {
                WriteInt64BE(infoMs, n.Offset);
                WriteInt64BE(infoMs, n.Size);
                WriteUInt32BE(infoMs, n.Flags);
                WriteCString(infoMs, n.Path);
            }
            blocksInfoUncompressed = infoMs.ToArray();
        }

        byte[] blocksInfoCompressedBuf = new byte[LZ4Codec.MaximumOutputSize(blocksInfoUncompressed.Length)];
        int blocksInfoCompLen = LZ4Codec.Encode(blocksInfoUncompressed, blocksInfoCompressedBuf);
        byte[] blocksInfoCompressed = new byte[blocksInfoCompLen];
        Buffer.BlockCopy(blocksInfoCompressedBuf, 0, blocksInfoCompressed, 0, blocksInfoCompLen);

        long totalCompressedBlockBytes = 0;
        foreach (var b in blocks) totalCompressedBlockBytes += b.CompressedBytes.Length;

        using var outMs = new MemoryStream();
        WriteCString(outMs, "UnityFS");
        WriteUInt32BE(outMs, 6u);
        WriteCString(outMs, "5.x.x");
        WriteCString(outMs, "2022.3.56f1");
        long sizeFieldPos = outMs.Position;
        WriteInt64BE(outMs, 0); // patched below
        WriteUInt32BE(outMs, (uint)blocksInfoCompressed.Length);
        WriteUInt32BE(outMs, (uint)blocksInfoUncompressed.Length);
        const uint headerFlags = (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined | (uint)CompressionType.Lz4HC;
        WriteUInt32BE(outMs, headerFlags);
        outMs.Write(blocksInfoCompressed, 0, blocksInfoCompressed.Length);
        foreach (var b in blocks) outMs.Write(b.CompressedBytes, 0, b.CompressedBytes.Length);

        long totalSize = outMs.Position;
        outMs.Position = sizeFieldPos;
        WriteInt64BE(outMs, totalSize);
        return outMs.ToArray();
    }

    private static void AssertPayloadBitForBitEqual(Scene3DMeshGeometryPayload expected, Scene3DMeshGeometryPayload actual)
    {
        Assert.Equal(expected.IsValid, actual.IsValid);
        Assert.Equal(expected.Indices.Length, actual.Indices.Length);
        Assert.Equal(expected.Indices, actual.Indices);
        Assert.Equal(expected.InterleavedPosNormUv.Length, actual.InterleavedPosNormUv.Length);
        for (int i = 0; i < expected.InterleavedPosNormUv.Length; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(expected.InterleavedPosNormUv[i]), BitConverter.SingleToInt32Bits(actual.InterleavedPosNormUv[i]));
        }

        if (expected.Uv1 == null)
        {
            Assert.Null(actual.Uv1);
        }
        else
        {
            Assert.NotNull(actual.Uv1);
            Assert.Equal(expected.Uv1.Length, actual.Uv1!.Length);
            for (int i = 0; i < expected.Uv1.Length; i++)
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(expected.Uv1[i]), BitConverter.SingleToInt32Bits(actual.Uv1[i]));
            }
        }
    }

    private static void AssertMatrixClose(Matrix4x4 expected, Matrix4x4 actual, float eps)
    {
        Assert.InRange(MathF.Abs(expected.M11 - actual.M11), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M12 - actual.M12), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M13 - actual.M13), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M14 - actual.M14), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M21 - actual.M21), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M22 - actual.M22), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M23 - actual.M23), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M24 - actual.M24), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M31 - actual.M31), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M32 - actual.M32), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M33 - actual.M33), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M34 - actual.M34), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M41 - actual.M41), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M42 - actual.M42), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M43 - actual.M43), 0f, eps);
        Assert.InRange(MathF.Abs(expected.M44 - actual.M44), 0f, eps);
    }

    private static void SetPrivateField(object target, string fieldName, object? value)
    {
        Type? t = target.GetType();
        while (t != null)
        {
            var f = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (f != null)
            {
                f.SetValue(target, value);
                return;
            }
            t = t.BaseType;
        }
        throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}.");
    }

    private static void WriteFloat(Span<byte> dest, float val, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteSingleBigEndian(dest, val);
        else BinaryPrimitives.WriteSingleLittleEndian(dest, val);
    }

    private static void WriteHalf(Span<byte> dest, Half val, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteHalfBigEndian(dest, val);
        else BinaryPrimitives.WriteHalfLittleEndian(dest, val);
    }

    private static void WriteInt16(Span<byte> dest, short val, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteInt16BigEndian(dest, val);
        else BinaryPrimitives.WriteInt16LittleEndian(dest, val);
    }

    private static void WriteUInt16(Span<byte> dest, ushort val, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(dest, val);
        else BinaryPrimitives.WriteUInt16LittleEndian(dest, val);
    }

    private static void WriteUInt32(Span<byte> dest, uint val, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(dest, val);
        else BinaryPrimitives.WriteUInt32LittleEndian(dest, val);
    }

    private static void WriteUInt16BE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
    private static void WriteInt32BE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
    private static void WriteUInt32BE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
    private static void WriteInt64BE(Stream s, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); s.Write(b); }
    private static void WriteCString(Stream s, string str) { byte[] b = Encoding.UTF8.GetBytes(str); s.Write(b); s.WriteByte(0); }
}
